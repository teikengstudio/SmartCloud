using SmartCloud.Client;
using SmartCloud.Protocol;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private abstract record HistoryOperation(SmartCloudSession Session, string Action);
    private sealed record RenameOperation(SmartCloudSession Session, CloudFolder Folder, CloudEntry Entry, string TargetName)
        : HistoryOperation(Session, "重命名");
    private sealed record MoveOperation(SmartCloudSession Session, CloudFolder Source, CloudFolder Destination, CloudEntry[] Entries,
        CloudFolder[] SourcePath, CloudFolder[] DestinationPath)
        : HistoryOperation(Session, "移动");
    private sealed record CopiedFile(string LocalPath, CloudContent.VerifiedUpload Upload);
    private sealed record CopyOperation(SmartCloudSession Session, CloudFolder Folder, CopiedFile[] Files)
        : HistoryOperation(Session, "复制");

    private sealed class OperationHistory
    {
        public readonly Stack<HistoryOperation> Undo = new();
        public readonly Stack<HistoryOperation> Redo = new();
    }

    private readonly Dictionary<Guid, OperationHistory> _operationHistory = new();
    private SmartCloudConnection? _historyConnection;
    private Guid? _lastHistoryAccount;

    private Guid? HistoryAccount => CurrentFolder?.AccountId ?? ActiveRow?.AccountId ?? ActiveRow?.Folder?.AccountId ?? _lastHistoryAccount;
    private string? UndoLabel => PeekOperation(redo: false) is { } operation ? $"撤销{operation.Action}" : null;
    private string? RedoLabel => PeekOperation(redo: true) is { } operation ? $"恢复{operation.Action}" : null;
    private bool CanUndoOperation => !_transferInProgress && _dialog is null && UndoLabel is not null;
    private bool CanRedoOperation => !_transferInProgress && _dialog is null && RedoLabel is not null;
    private Task UndoOperationAsync() => ApplyOperationHistoryAsync(redo: false);
    private Task RedoOperationAsync() => ApplyOperationHistoryAsync(redo: true);

    private HistoryOperation? PeekOperation(bool redo)
    {
        if (_closed || _connection is not { } connection || connection != _historyConnection ||
            HistoryAccount is not { } account || !_operationHistory.TryGetValue(account, out var history) ||
            !connection.Catalog.Accounts.Any(row => row.Id == account))
            return null;

        if (!(redo ? history.Redo : history.Undo).TryPeek(out var operation)) return null;
        if (redo && operation is CopyOperation copy &&
            (!_workspace.AllowPlainFtp || copy.Files.Any(file => !File.Exists(file.LocalPath)))) return null;
        return operation;
    }

    private void RecordOperation(SmartCloudConnection connection, Guid account, HistoryOperation operation)
    {
        if (_closed || connection != _connection) return;
        if (_historyConnection != connection)
        {
            _operationHistory.Clear();
            _historyConnection = connection;
        }
        if (!_operationHistory.TryGetValue(account, out var history))
            _operationHistory.Add(account, history = new());
        history.Undo.Push(operation);
        history.Redo.Clear();
        _lastHistoryAccount = account;
        UpdateContextualRibbonCommands();
    }

    private async Task ApplyOperationHistoryAsync(bool redo)
    {
        if (_transferInProgress || _dialog is not null || PeekOperation(redo) is not { } operation ||
            _connection is not { } connection || HistoryAccount is not { } account)
            return;

        var history = _operationHistory[account];
        var from = redo ? history.Redo : history.Undo;
        var to = redo ? history.Undo : history.Redo;
        string label = redo ? $"恢复{operation.Action}" : $"撤销{operation.Action}";
        _transferInProgress = true;
        UpdateContextualRibbonCommands();
        try
        {
            switch (operation)
            {
                case RenameOperation rename when await RunNameMutationAsync(connection, rename.Folder, rename.Entry,
                    rename.TargetName, label, rename.Session) is { } named:
                    from.Pop();
                    to.Push(rename with { Entry = named.Entry, TargetName = rename.Entry.Name });
                    break;
                case MoveOperation move when await RunMoveMutationAsync(connection, move.Source, move.Destination,
                    move.Entries, move.DestinationPath, label, move.Session) is { } moved:
                    from.Pop();
                    to.Push(move with
                    {
                        Source = move.Destination,
                        Destination = move.Source,
                        Entries = moved.Entries,
                        SourcePath = move.DestinationPath,
                        DestinationPath = move.SourcePath,
                    });
                    break;
                case CopyOperation copy when redo:
                    var files = await RunCopyUploadsAsync(connection, copy.Folder, copy.Files.Select(file => file.Upload.Entry.Name).ToArray(),
                        (index, _, _) => Task.FromResult(copy.Files[index].LocalPath), label, _lifetime.Token, expected: copy);
                    if (files is null) goto default;
                    from.Pop();
                    to.Push(files);
                    break;
                case CopyOperation copy when await UndoCopyAsync(connection, copy, label) is { } canRedo:
                    from.Pop();
                    if (canRedo) to.Push(copy);
                    else to.Clear(); // Do not cross a copy that cannot be recreated safely.
                    break;
                default:
                    // A failed batch may have changed some items. Never replay it or cross it in history.
                    from.Clear();
                    to.Clear();
                    break;
            }
        }
        finally
        {
            _transferInProgress = false;
            UpdateContextualRibbonCommands();
        }
    }

    private async Task<bool> CopyIntoCloudAsync(SmartCloudConnection connection, CloudFolder folder,
        string[] names, Func<int, DesktopTask?, CancellationToken, Task<string>> source, CancellationToken token,
        Func<CancellationToken, Task>? prepare = null)
    {
        var operation = await RunCopyUploadsAsync(connection, folder, names, source, "Copy to folder", token, prepare);
        if (operation is null) return false;
        RecordOperation(connection, folder.AccountId, operation);
        return true;
    }

    private async Task<CopyOperation?> RunCopyUploadsAsync(SmartCloudConnection connection, CloudFolder folder,
        string[] names, Func<int, DesktopTask?, CancellationToken, Task<string>> source, string label, CancellationToken token,
        Func<CancellationToken, Task>? prepare = null, CopyOperation? expected = null)
    {
        CopyOperation? verified = null;
        bool success = await RunTaskAsync(connection, label, async (task, ct) =>
        {
            var session = await MutationSessionAsync(connection, folder.AccountId, expected?.Session, ct).ConfigureAwait(false);
            var targets = await connection.Content.RefreshAsync(folder, ct).ConfigureAwait(false);
            var requested = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            if (requested.Count != names.Length || targets.Any(item => requested.Contains(item.Name)))
                throw new IOException("The copy destination contains a conflicting name.");
            if (prepare is not null) await prepare(ct).ConfigureAwait(false);
            if (expected is not null)
            {
                foreach (var file in expected.Files)
                    if (!await connection.Content.MatchesLocalUploadAsync(file.LocalPath, file.Upload, ct).ConfigureAwait(false))
                        throw new IOException("The local copy needed for redo has changed or is missing.");
            }

            var files = new CopiedFile[names.Length];
            try
            {
                for (int i = 0; i < files.Length; i++)
                {
                    if (!_workspace.AllowPlainFtp) throw new InvalidOperationException();
                    string path = await source(i, task, ct).ConfigureAwait(false);
                    if (Path.GetFileName(path) != names[i] || !_workspace.AllowPlainFtp) throw new InvalidOperationException();
                    var receipt = await UploadFromPathAsync(connection, folder, path, task, ct, trackCopy: true,
                        expected: expected?.Files[i].Upload).ConfigureAwait(false);
                    files[i] = new(path, receipt ?? throw new IOException("The copy has no verified registration."));
                }
                verified = new(session, folder, files);
            }
            finally
            {
                await RefreshAfterMutationAsync(connection, folder, ct).ConfigureAwait(false);
            }
        }, token);
        return success ? verified : null;
    }

    private async Task<bool?> UndoCopyAsync(SmartCloudConnection connection, CopyOperation copy, string label)
    {
        bool canRedo = true;
        bool success = await RunAsync(connection, label, async ct =>
        {
            await MutationSessionAsync(connection, copy.Folder.AccountId, copy.Session, ct).ConfigureAwait(false);
            foreach (var file in copy.Files)
            {
                await connection.Content.VerifyCopiedFileAsync(file.Upload, delete: false, ct).ConfigureAwait(false);
                canRedo &= await connection.Content.MatchesLocalUploadAsync(file.LocalPath, file.Upload, ct).ConfigureAwait(false);
            }

            IReadOnlyList<CloudEntry>? remaining = null;
            try
            {
                foreach (var file in copy.Files)
                    await connection.Content.VerifyCopiedFileAsync(file.Upload, delete: true, ct).ConfigureAwait(false);
            }
            finally
            {
                remaining = await RefreshAfterMutationAsync(connection, copy.Folder, ct).ConfigureAwait(false);
            }
            if (remaining is null || remaining.Any(row => copy.Files.Any(file => SameIdentity(row, file.Upload.Entry))))
                throw new IOException("Removal of the copies could not be confirmed.");
        }, _lifetime.Token);
        return success ? canRedo : null;
    }

    private static async Task<SmartCloudSession> MutationSessionAsync(SmartCloudConnection connection, Guid account,
        SmartCloudSession? expected, CancellationToken ct)
    {
        var session = await connection.Catalog.GetSessionAsync(account, ct).ConfigureAwait(false);
        if (expected is not null && !ReferenceEquals(expected, session))
            throw new IOException("The account session changed. The operation history no longer applies.");
        return session;
    }

    private static bool SameIdentity(CloudEntry first, CloudEntry second) => first.IsFolder == second.IsFolder && first.Id == second.Id;
}
