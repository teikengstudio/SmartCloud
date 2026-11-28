// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Xaml.Controls;
using SmartCloud.Client;
using SmartCloud.Protocol;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private Task CreateFolderAsync() => PromptForNameAsync(null);

    private Task RenameEntryAsync(CloudEntry entry) => PromptForNameAsync(entry);

    private async Task PromptForNameAsync(CloudEntry? entry)
    {
        if (_dialog is not null || !TryTransfer(out var connection, out var folder) || _navigation is not { } navigation)
            return;
        if (entry is not null && connection.Content.Cached(folder)?.Contains(entry) != true)
        {
            ShowNotice("SmartCloudEntryChanged");
            return;
        }

        _transferInProgress = true;
        UpdateContextualRibbonCommands();
        try
        {
            var input = new TextBox { Header = L("SmartCloudName"), Text = entry?.Name ?? string.Empty };
            if (entry is not null)
                input.Loaded += static (sender, _) => ((TextBox)sender).SelectAll();
            var title = entry is null ? "SmartCloudNewFolder" : "Rename";
            if (await ShowDialogAsync(title, input, entry is null ? "SmartCloudNewFolder" : "Save") != ContentDialogResult.Primary ||
                navigation != _navigation || connection != _connection || input.Text == entry?.Name)
                return;

            var result = await RunNameMutationAsync(connection, folder, entry, input.Text, entry is null ? "Create folder" : "Rename item");
            if (entry is not null && result is { } verified)
                RecordOperation(connection, folder.AccountId, new RenameOperation(verified.Session, folder, verified.Entry, entry.Name));
        }
        finally
        {
            _transferInProgress = false;
            UpdateContextualRibbonCommands();
        }
    }

    private async Task<(CloudEntry Entry, SmartCloudSession Session)?> RunNameMutationAsync(SmartCloudConnection connection,
        CloudFolder folder, CloudEntry? entry, string name, string operation, SmartCloudSession? expectedSession = null)
    {
        if (_navigation is not { } navigation)
            return null;
        string? notice = null;
        CloudEntry? confirmed = null;
        SmartCloudSession? session = null;
        bool success = await RunTaskAsync(connection, operation, async (_, ct) =>
        {
            session = await MutationSessionAsync(connection, folder.AccountId, expectedSession, ct).ConfigureAwait(false);
            var before = await connection.Content.RefreshAsync(folder, ct).ConfigureAwait(false);
            if (entry is not null && (!before.Contains(entry) || before.Count(row => SameEntry(row, entry)) != 1 ||
                before.Count(row => StringComparer.OrdinalIgnoreCase.Equals(row.Name, entry.Name)) != 1))
                throw Failed("SmartCloudEntryChanged");
            if (before.Any(row => !SameEntry(row, entry) && StringComparer.OrdinalIgnoreCase.Equals(row.Name, name)))
                throw Failed("SmartCloudNameConflict");

            IReadOnlyList<CloudEntry>? after = null;
            try
            {
                var mutation = entry switch
                {
                    null => connection.Catalog.CreateFolderAsync(folder.AccountId, folder.DiskId, folder.FolderId, name, ct),
                    { IsFolder: true } => connection.Catalog.RenameFolderAsync(folder.AccountId, entry.Id, name, ct),
                    _ => connection.Catalog.RenameFileAsync(folder.AccountId, entry.Id, name, ct),
                };
                await mutation.ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                notice = "SmartCloudInvalidName";
                throw;
            }
            catch (SmartCloudProtocolException)
            {
                notice = "SmartCloudServerRejected";
                throw;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                notice = "SmartCloudMutationUnconfirmed";
                throw;
            }
            finally
            {
                after = await RefreshAfterMutationAsync(connection, folder, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (after is null)
                throw Failed("SmartCloudMutationUnconfirmed");
            foreach (var row in after)
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(row.Name, name))
                    continue;
                if (confirmed is not null)
                    throw Failed("SmartCloudMutationUnconfirmed");
                confirmed = row;
            }
            if (confirmed is null || confirmed.Name != name || (entry is null
                    ? !confirmed.IsFolder || before.Any(row => SameEntry(row, confirmed))
                    : !SameEntry(confirmed, entry)))
                throw Failed("SmartCloudMutationUnconfirmed");
        }, navigation.Token, subject: entry?.Name ?? name);

        if (!success && notice is not null && !_closed && connection == _connection && navigation == _navigation)
            ShowNotice(notice);
        return success && confirmed is not null && session is not null ? (confirmed, session) : null;

        InvalidOperationException Failed(string key)
        {
            notice = key;
            return new InvalidOperationException(key);
        }

        static bool SameEntry(CloudEntry row, CloudEntry? other) =>
            other is not null && row.Id == other.Id && row.IsFolder == other.IsFolder;
    }

    private Task CopyCloudPathAsync(SmartCloudRow? row)
    {
        if (_closed)
            return Task.CompletedTask;
        if (CanonicalPath(row) is not { } path)
        {
            ShowNotice("此位置没有可复制的数字路径。");
            return Task.CompletedTask;
        }
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(path);
            Clipboard.SetContent(package);
            _cut = null;
            Clipboard.Flush();
        }
        catch (Exception ex)
        {
            _connection?.Record("Clipboard", ex);
            ShowNotice("SmartCloudOperationFailed");
        }
        return Task.CompletedTask;
    }

    private string? CanonicalPath(SmartCloudRow? row)
    {
        if (_connection is not { } connection || row is { Entry: null, Folder: null })
            return null;
        var address = row?.Folder ?? (_trail.Length > 1 ? _trail[1].Folder : null);
        if (address is not { FolderId: 0 } root ||
            connection.Catalog.Accounts.FirstOrDefault(a => a.Id == root.AccountId) is not { } account)
            return null;
        var drives = connection.Drives(root.AccountId);
        if (drives.FirstOrDefault(d => d.DiskId == root.DiskId) is not { } drive)
            return null;

        string? alias;
        if (drive.IsPersonal)
        {
            if (!CloudPathSyntax.IsStaffLogin(account.LoginName) || drives.First(d => d.IsPersonal).DiskId != drive.DiskId)
                return null;
            alias = account.LoginName;
        }
        else
        {
            try { alias = SharedAliases(connection).FindAlias(drive.DiskId); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                connection.Record("Read shared drive aliases", ex);
                return null;
            }
        }
        if (alias is null || row?.Folder is not null) return alias;
        var names = _trail.Skip(2).Select(crumb => crumb.Label);
        if (row?.Entry is { } entry)
        {
            if (CurrentFolder is not { } folder || connection.Content.Cached(folder)?.Contains(entry) != true)
                return null;
            names = names.Append(entry.Name);
        }
        return CloudPathSyntax.Format(alias, names);
    }

    private async Task UploadPickedFilesAsync()
    {
        if (_dialog is not null || !TryTransfer(out var connection, out var folder) || _navigation is not { } navigation)
            return;
        if (!_workspace.AllowPlainFtp)
        {
            ShowNotice("SmartCloudFtpDisabled");
            return;
        }
        if (WindowHandle == IntPtr.Zero)
        {
            ShowNotice("SmartCloudOperationFailed");
            return;
        }

        var token = navigation.Token;
        _transferInProgress = true;
        UpdateContextualRibbonCommands();
        try
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
            picker.FileTypeFilter.Add("*");
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0 || token.IsCancellationRequested || connection != _connection)
                return;

            var package = new DataPackage();
            package.SetStorageItems(files, true);
            await ImportAsync(connection, folder, package.GetView(), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            connection.Record("Upload files", ex);
            if (!_closed && navigation == _navigation)
                ShowNotice("SmartCloudOperationFailed");
        }
        finally
        {
            _transferInProgress = false;
            UpdateContextualRibbonCommands();
        }
    }
}
