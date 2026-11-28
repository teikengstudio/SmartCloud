// Copyright (c) Files Community
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SmartCloud.Client;

namespace SmartCloud.Desktop;

internal sealed record LessonFile(CloudFolder Folder, SmartCloudCrumb[] Trail, CloudEntry Entry);

internal static class LessonFiles
{
    private const int Shown = 5;
    private const int MaxDepth = 64;
    private const int MaxFolders = 512;
    private const int MaxEntries = 50_000;
    private const int MaxHistoryBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan ScanBudget = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions HistoryJson = new() { MaxDepth = 10, IgnoreReadOnlyProperties = true };
    private static readonly ConditionalWeakTable<SmartCloudConnection, ConcurrentDictionary<Guid, AccountFiles>> States = new();

    private sealed class AccountFiles
    {
        internal readonly SemaphoreSlim ScanGate = new(1, 1);
        internal readonly Lock HistoryGate = new();
        internal volatile Snapshot? Scan;
        internal LessonFile[]? History;
    }

    private sealed record Snapshot(CloudFolder Root, Dictionary<CloudFolder, IReadOnlyList<CloudEntry>> Folders,
        IReadOnlyList<LessonFile> Latest);

    // Call outside the connection's global gate, with its lifetime token. The first complete
    // scan seeds Latest without notifying; later scans return the five newest additions/changes.
    internal static async Task<IReadOnlyList<LessonFile>> ScanAsync(SmartCloudConnection connection, CloudAccount account,
        CloudFolder root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (root.AccountId != account.Id || !IsPersonalRoot(connection, root) || AccountFor(connection, account.Id) is not { } enrolled)
            return [];

        var accounts = FilesFor(connection);
        var state = accounts.GetOrAdd(account.Id, static _ => new());
        if (!await state.ScanGate.WaitAsync(0, ct).ConfigureAwait(false)) return [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ScanBudget);
        var token = deadline.Token;
        try
        {
            var previous = state.Scan is { } baseline && baseline.Root == root ? baseline : null;
            Dictionary<CloudFolder, IReadOnlyList<CloudEntry>> folders = [];
            HashSet<long> visited = [root.FolderId];
            Queue<(CloudFolder Folder, SmartCloudCrumb[] Trail)> pending = new();
            string title = string.IsNullOrWhiteSpace(enrolled.Nickname) ? enrolled.LoginName : enrolled.Nickname;
            if (!string.IsNullOrWhiteSpace(enrolled.Subject)) title += $"（{enrolled.Subject}）";
            pending.Enqueue((root, [new(DesktopText.Get("ThisPC"), null), new(title, root)]));
            PriorityQueue<LessonFile, (long Time, long File, long Folder)> latest = new(Shown);
            PriorityQueue<LessonFile, (long Time, long File, long Folder)> changed = new(Shown);
            int remaining = MaxEntries;

            // ponytail: one bounded walk, so a partial or timed-out scan never becomes the baseline.
            // If drive sizes outgrow the budget, resume pending folders across intervals.
            while (pending.TryDequeue(out var next))
            {
                token.ThrowIfCancellationRequested();
                var (folder, trail) = next;
                var entries = await connection.Content.RefreshAsync(folder, remaining, token).ConfigureAwait(false);
                folders.Add(folder, entries);
                remaining -= entries.Count;
                var old = previous?.Folders.GetValueOrDefault(folder);
                bool compare = previous is not null && !ReferenceEquals(old, entries);
                var oldFiles = compare ? old?.Where(static entry => !entry.IsFolder).ToDictionary(static entry => entry.Id) : null;
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.IsFolder)
                    {
                        if (!visited.Add(entry.Id)) continue;
                        if (visited.Count > MaxFolders || trail.Length >= MaxDepth + 2)
                            throw new InvalidDataException("The personal drive exceeds the lesson scan limits.");
                        CloudFolder child = folder with { FolderId = entry.Id };
                        pending.Enqueue((child, [.. trail, new(entry.Name, child)]));
                    }
                    else if (!string.IsNullOrWhiteSpace(entry.Name))
                    {
                        var metadata = entry.Metadata;
                        var rank = (Math.Max(Ticks(metadata.Modified), Ticks(metadata.Created)), entry.Id, folder.FolderId);
                        Offer(latest, folder, trail, entry, rank);
                        if (compare && oldFiles?.GetValueOrDefault(entry.Id) != entry)
                            Offer(changed, folder, trail, entry, rank);
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            if (AccountFor(connection, account.Id) is null || !IsPersonalRoot(connection, root) ||
                !accounts.TryGetValue(account.Id, out var current) || current != state)
                return [];
            state.Scan = new(root, folders, Drain(latest));
            return Drain(changed);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The personal drive scan did not finish within its time limit.", ex);
        }
        finally { state.ScanGate.Release(); }
    }

    internal static IReadOnlyList<LessonFile> Latest(Guid accountId)
    {
        var connection = SmartCloudWorkspace.Shared.Connection;
        return connection is not null && AccountFor(connection, accountId) is not null &&
            FilesFor(connection).TryGetValue(accountId, out var state) && state.Scan is { } scan && IsPersonalRoot(connection, scan.Root)
            ? scan.Latest : [];
    }

    internal static IReadOnlyList<LessonFile> Recent(Guid accountId)
    {
        var connection = SmartCloudWorkspace.Shared.Connection;
        if (connection is null || AccountFor(connection, accountId) is not { } account) return [];
        var state = FilesFor(connection).GetOrAdd(accountId, static _ => new());
        lock (state.HistoryGate) return state.History ??= ReadHistory(connection, account);
    }

    internal static void NoteOpened(SmartCloudConnection connection, CloudFolder folder, SmartCloudCrumb[] trail,
        CloudEntry entry, string localPath)
    {
        if (AccountFor(connection, folder.AccountId) is not { } account) return;
        var opened = new LessonFile(folder, trail, entry);
        if (!ValidHistoryItem(opened, account.Id)) return;
        try
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(localPath), entry.Name)) return;
            CloudContent.ValidateLocalDirectory(Path.GetDirectoryName(localPath) ?? "", create: false);
            if (!RegularFileExists(localPath)) return;
        }
        catch (Exception ex) when (StorageError(ex)) { return; }

        var state = FilesFor(connection).GetOrAdd(account.Id, static _ => new());
        lock (state.HistoryGate)
        {
            if (AccountFor(connection, account.Id) is null) return;
            var before = state.History ?? ReadHistory(connection, account);
            opened = opened with { Trail = (SmartCloudCrumb[])trail.Clone() };
            var after = before.Where(file => file.Folder != folder || file.Entry.Id != entry.Id).Prepend(opened).Take(Shown).ToArray();
            state.History = after;
            if (!account.IsSaved) return;
            try { SaveHistory(account.Id, after); }
            catch (Exception ex) when (StorageError(ex)) { connection.Record("Save lesson open history", ex); }
        }
    }

    internal static void Forget(Guid accountId)
    {
        if (SmartCloudWorkspace.Shared.Connection is { } connection && States.TryGetValue(connection, out var files))
            files.TryRemove(accountId, out _);
    }

    internal static string PreviewDirectory(CloudAccount account)
    {
        if (SmartCloudWorkspace.Shared.Connection is not { } connection || AccountFor(connection, account.Id) is not { } enrolled)
            throw new InvalidOperationException("The account is no longer enrolled.");
        return CloudContent.GetPreviewDirectory(enrolled);
    }

    private static ConcurrentDictionary<Guid, AccountFiles> FilesFor(SmartCloudConnection connection) =>
        States.GetValue(connection, static _ => new());

    private static CloudAccount? AccountFor(SmartCloudConnection connection, Guid id)
    {
        if (id == Guid.Empty) return null;
        try { return connection.Catalog.Accounts.FirstOrDefault(account => account.Id == id); }
        catch (ObjectDisposedException) { return null; }
    }

    private static bool IsPersonalRoot(SmartCloudConnection connection, CloudFolder folder) =>
        folder.FolderId == 0 && folder.DiskId > 0 &&
        connection.Drives(folder.AccountId).Any(drive => drive.IsPersonal && drive.DiskId == folder.DiskId);

    private static long Ticks(DateTime? value) => value?.ToUniversalTime().Ticks ?? 0;

    private static void Offer(PriorityQueue<LessonFile, (long Time, long File, long Folder)> heap, CloudFolder folder,
        SmartCloudCrumb[] trail, CloudEntry entry, (long Time, long File, long Folder) rank)
    {
        if (heap.Count < Shown) heap.Enqueue(new(folder, trail, entry), rank);
        else if (heap.TryPeek(out _, out var oldest) && rank.CompareTo(oldest) > 0)
            heap.DequeueEnqueue(new(folder, trail, entry), rank);
    }

    private static IReadOnlyList<LessonFile> Drain(PriorityQueue<LessonFile, (long Time, long File, long Folder)> heap)
    {
        if (heap.Count == 0) return [];
        var newest = new LessonFile[heap.Count];
        for (int i = newest.Length - 1; i >= 0; i--) newest[i] = heap.Dequeue();
        return newest;
    }

    private static LessonFile[] ReadHistory(SmartCloudConnection connection, CloudAccount account)
    {
        if (!account.IsSaved) return [];
        try
        {
            string path = HistoryPath(account.Id);
            string directory = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(directory)) return [];
            CloudContent.ValidateLocalDirectory(directory, create: false);
            if (!RegularFileExists(path)) return [];
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > MaxHistoryBytes) throw new InvalidDataException("Lesson history exceeds its size limit.");
            var items = JsonSerializer.Deserialize<LessonFile[]>(file, HistoryJson);
            return items is null ? [] : items.Where(item => ValidHistoryItem(item, account.Id))
                .DistinctBy(item => (item.Folder, item.Entry.Id)).Take(Shown).ToArray();
        }
        catch (Exception ex) when (StorageError(ex))
        {
            connection.Record("Read lesson open history", ex);
            return [];
        }
    }

    private static void SaveHistory(Guid id, LessonFile[] files)
    {
        string path = HistoryPath(id);
        string directory = Path.GetDirectoryName(path)!;
        CloudContent.ValidateLocalDirectory(directory, create: true);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        bool ownsTemp = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                JsonSerializer.Serialize(stream, files, HistoryJson);
                stream.Flush(flushToDisk: true);
            }
            CloudContent.ValidateLocalDirectory(directory, create: false);
            _ = RegularFileExists(path);
            File.Move(temporary, path, overwrite: true);
            ownsTemp = false;
        }
        finally
        {
            if (ownsTemp)
            {
                try
                {
                    CloudContent.ValidateLocalDirectory(directory, create: false);
                    File.Delete(temporary);
                }
                catch (Exception ex) when (StorageError(ex)) { }
            }
        }
    }

    private static string HistoryPath(Guid id)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length == 0) throw new IOException("Local application data is unavailable.");
        return Path.Combine(local, "YuWang", "lesson-history-v1", $"{id:N}.json");
    }

    private static bool RegularFileExists(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("The lesson file is not a regular local file.");
        return true;
    }

    // Persist only cloud identities and display data, never a path that could be launched after reload.
    private static bool ValidHistoryItem(LessonFile? item, Guid id)
    {
        if (item is not { Folder: var folder, Entry: { IsFolder: false, Id: > 0 } entry, Trail: { Length: >= 2 and <= MaxDepth + 2 } trail } ||
            folder.AccountId != id || folder.DiskId <= 0 || folder.FolderId < 0 ||
            entry.Name is not { Length: > 0 and <= 255 } || entry.Size < 0 ||
            entry.Revision is { Length: > 512 } || entry.Modified is { Length: > 128 } ||
            trail[0] is not { Folder: null, Label.Length: <= 512 })
            return false;
        HashSet<long> visited = [];
        for (int i = 1; i < trail.Length; i++)
        {
            if (trail[i] is not { Folder: { } step, Label.Length: <= 512 } ||
                step.AccountId != id || step.DiskId != folder.DiskId ||
                (i == 1 ? step.FolderId != 0 : step.FolderId <= 0) || !visited.Add(step.FolderId))
                return false;
        }
        return trail[^1].Folder == folder;
    }

    private static bool StorageError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or
        JsonException or ArgumentException;
}
