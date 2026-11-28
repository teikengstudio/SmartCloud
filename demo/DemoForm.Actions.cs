using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SmartCloud.Protocol;

namespace SmartCloud.Demo;

internal sealed partial class DemoForm
{
    private async Task CreateFolderAsync(CancellationToken ct)
    {
        long diskId = Disk(), folderId = Folder();
        string name = Required(Prompt("Create folder", ("Folder name", false, ""))[0].Trim(), "Enter a folder name.");
        Confirm("Create folder", $"Create “{name}” on disk {diskId}, under folder {folderId}?");
        MutationDone(await Session.CreateFolderAsync(diskId, folderId, name, ct));
    }

    private async Task RenameAsync(CancellationToken ct)
    {
        Entry entry = Selection();
        string kind = entry.IsFolder ? "folder" : "file";
        string name = Required(Prompt($"Rename {kind}", ("New name", false, entry.Name))[0].Trim(), "Enter a new name.");
        Confirm($"Rename {kind}", $"Rename {kind} {entry.Id} (“{entry.Name}”) to “{name}”?");
        MutationDone(entry.IsFolder ? await Session.RenameFolderAsync(entry.Id, name, ct) : await Session.RenameFileAsync(entry.Id, name, ct));
    }

    private async Task DeleteAsync(CancellationToken ct)
    {
        Entry entry = Selection();
        string secret = entry.IsFolder ? Required(Prompt("Delete folder", ("Password", true, ""))[0], "Enter your password.") : "";
        string kind = entry.IsFolder ? "folder" : "file";
        Confirm($"Delete {kind}", $"Delete {kind} {entry.Id} (“{entry.Name}”)? This may not be reversible.");
        MutationDone(entry.IsFolder ? await Session.DeleteFolderAsync(entry.Id, secret, ct) : await Session.DeleteFileAsync(entry.Id, ct));
    }

    private async Task MoveAsync(bool isFolder, CancellationToken ct)
    {
        string kind = isFolder ? "folder" : "file";
        string[] values = Prompt($"Move {kind}", ($"Source {kind} ID", false, ""), ("Destination disk ID", false, ""),
            ("Destination folder ID (0 = root)", false, ""), ("Password", true, ""));
        long sourceId = Id(values[0], "Enter a positive source ID."), diskId = Id(values[1], "Enter a positive destination disk ID."),
            folderId = Id(values[2], "Enter a non-negative destination folder ID.", root: true);
        string secret = Required(values[3], "Enter your password.");
        if (isFolder && sourceId == folderId) throw new InputError("A folder cannot be moved into itself.");
        Confirm($"Move {kind}", $"Move {kind} {sourceId} to disk {diskId}, folder {folderId}?");
        MutationDone(isFolder ? await Session.MoveFolderAsync(sourceId, folderId, diskId, secret, ct) : await Session.MoveFileAsync(sourceId, folderId, diskId, secret, ct));
    }

    private async Task UploadAsync(CancellationToken ct)
    {
        if (!plainFtp.Checked) throw new InputError("Explicitly allow experimental plain FTP only on a trusted network.");
        long diskId = Disk(), folderId = Folder();
        using var dialog = new OpenFileDialog { Title = "Choose a file to upload", CheckFileExists = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) throw new OperationCanceledException();
        Confirm("Experimental FTP upload", $"Send “{Path.GetFileName(dialog.FileName)}” via unencrypted FTP and register it on disk {diskId}, folder {folderId}?");
        MutationDone(await Session.UploadFileAsync(diskId, folderId, dialog.FileName, allowPlainFtp: true, cancellationToken: ct));
    }

    private void MutationDone(JsonElement result)
    {
        RejectFailure(result);
        note = "Server accepted the change. Browse or search to refresh.";
    }

    private async Task DownloadAsync(CancellationToken ct)
    {
        Entry file = Selection(false);
        using var dialog = new SaveFileDialog { Title = "Save download to a new file", FileName = DownloadName(file), OverwritePrompt = false };
        if (dialog.ShowDialog(this) != DialogResult.OK) throw new OperationCanceledException();
        await SaveDownloadAsync(file.Id, dialog.FileName, ct);
        note = "Saved. Use Open last download to launch it explicitly.";
    }

    private async Task BatchDownloadAsync(CancellationToken ct)
    {
        Entry[] files = items.SelectedItems.Cast<ListViewItem>().Select(item => item.Tag).OfType<Entry>().ToArray();
        if (files.Length == 0 || files.Any(file => file.IsFolder)) throw new InputError("Select one or more files and no folders.");
        using var dialog = new FolderBrowserDialog { Description = "Choose where to create a new SmartCloud batch folder", UseDescriptionForTitle = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) throw new OperationCanceledException();
        string target = Path.Combine(dialog.SelectedPath, $"SmartCloud-{Guid.NewGuid():N}");
        Directory.CreateDirectory(target);
        int failed = 0, succeeded = 0;
        foreach (Entry file in files.DistinctBy(file => file.Id))
        {
            ct.ThrowIfCancellationRequested();
            var timer = Stopwatch.StartNew();
            try
            {
                await SaveDownloadAsync(file.Id, Path.Combine(target, DownloadName(file)), ct);
                RecordUi("Batch download item", timer.ElapsedMilliseconds, "ok");
                succeeded++;
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                RecordUi("Batch download item", timer.ElapsedMilliseconds, "cancelled", ex);
                throw;
            }
            catch (Exception ex)
            {
                RecordUi("Batch download item", timer.ElapsedMilliseconds, "error", ex);
                failed++;
            }
        }
        note = $"Saved {succeeded}; failed {failed}. Files are in the new SmartCloud batch folder. See Diagnostics for failures.";
        if (failed != 0) throw new BatchError();
    }

    private async Task SaveDownloadAsync(long fileId, string target, CancellationToken ct)
    {
        if (File.Exists(target)) throw new InputError("A file already exists there. Choose a new filename.");
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".smartcloud-{Guid.NewGuid():N}.part");
        bool ownsTemporary = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                ownsTemporary = true;
                await Session.DownloadFileAsync(fileId, stream, ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, target);
            ownsTemporary = false;
            lastDownload = target;
        }
        finally
        {
            if (ownsTemporary)
            {
                var timer = Stopwatch.StartNew();
                try { File.Delete(temporary); }
                catch (Exception ex)
                {
                    RecordUi("Remove partial download", timer.ElapsedMilliseconds, "error", ex);
                    note = "Could not remove a partial file from the chosen destination. See Diagnostics.";
                }
            }
        }
    }

    private static string DownloadName(Entry file)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string safe = new(file.Name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).Take(160).ToArray());
        return $"file-{file.Id.ToString(CultureInfo.InvariantCulture)}-{safe.Trim(' ', '.')}";
    }

    private Task OpenDownloadAsync(CancellationToken ct)
    {
        string path = lastDownload ?? throw new InputError("Download a file first.");
        Confirm("Open last download", $"Open “{Path.GetFileName(path)}” in its Windows app? Open files only from a trusted source and location.");
        CoursewareLauncher.OpenDownloadedFile(path);
        return Task.CompletedTask;
    }

    private void Confirm(string title, string text)
    {
        if (MessageBox.Show(this, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            throw new OperationCanceledException();
    }

    private string[] Prompt(string title, params (string Label, bool Secret, string Initial)[] fields)
    {
        using var dialog = new Form { Text = title, Width = 440, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var layout = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(8) };
        var inputs = new TextBox[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            var (label, secret, initial) = fields[i];
            layout.Controls.Add(Caption(label));
            var textBox = new TextBox { AccessibleName = label, Text = initial, UseSystemPasswordChar = secret, Width = 375 };
            inputs[i] = textBox;
            layout.Controls.Add(textBox);
        }
        Button ok = ButtonFor("Continue"), cancel = ButtonFor("Cancel");
        ok.DialogResult = DialogResult.OK;
        cancel.DialogResult = DialogResult.Cancel;
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        layout.Controls.Add(Row(ok, cancel));
        dialog.Controls.Add(layout);
        try
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) throw new OperationCanceledException();
            return inputs.Select(input => input.Text).ToArray();
        }
        finally
        {
            for (int i = 0; i < fields.Length; i++)
            {
                if (!fields[i].Secret) continue;
                inputs[i].Clear();
                inputs[i].ClearUndo();
            }
        }
    }

    private sealed class BatchError : Exception { }
}
