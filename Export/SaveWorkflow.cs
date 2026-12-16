using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SimpleVideoSnipper;

internal sealed class SaveWorkflow(RecordingStorage storage, PreferencesStore store,
    SavePreferences initialPreferences, NotifyIcon tray, GlobalCaptureShortcut shortcut) : IDisposable
{
    private enum SaveRetryAction { Cancel, Retry, SaveAs }

    private readonly Queue<(PendingClip Clip, bool Ask)> queue = new();
    private readonly HashSet<string> queuedPaths = new(StringComparer.OrdinalIgnoreCase);
    private SavePreferences preferences = initialPreferences;
    private SavedRecordingNotice? notice;
    private bool processing;
    private bool choosing;

    public bool Busy => processing || choosing;
    public string SaveFolder => preferences.Folder;
    public bool StartAreaOnSelection => preferences.StartAreaOnSelection;
    public AudioSelection CaptureAudio => preferences.CaptureAudio;

    public void Start(string? warning)
    {
        if (warning is not null)
            Notify("Saving preferences", warning);
        var count = Pending().Length;
        if (count > 0)
            Notify("Unsaved recordings", $"You have {count} unsaved recording{(count == 1 ? "" : "s")}. Open Unsaved recordings from the tray to continue.");
    }

    public void ShowSettings()
    {
        if (Busy)
            return;
        choosing = true;
        try
        {
            var startupEnabled = WindowsStartup.IsEnabled();
            using var dialog = new SaveSettingsDialog(preferences, storage.CurrentFolder, startupEnabled);
            while (dialog.ShowDialog() == DialogResult.OK)
            {
                try
                {
                    var next = storage.WithFolder(dialog.Preferences);
                    if (storage.IsInPendingFolder(next.Folder, next))
                        throw new IOException("Choose a save folder outside the temporary recording files.");
                    void SaveSettings()
                    {
                        if (startupEnabled.HasValue && dialog.StartWithWindows != startupEnabled.Value)
                            WindowsStartup.Change(dialog.StartWithWindows, () => store.Save(next));
                        else
                            store.Save(next);
                    }
                    if (!shortcut.TryApply(next.SnipShortcut, SaveSettings))
                    {
                        dialog.ShowShortcutError($"{next.SnipShortcut} is unavailable. Choose another shortcut.");
                        continue;
                    }
                    storage.Apply(next);
                    preferences = next;
                    break;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
                {
                    MessageBox.Show(exception.Message, "Could not save settings", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }
        finally
        {
            choosing = false;
        }
    }

    public void ShowPending()
    {
        if (Busy)
            return;
        choosing = true;
        try
        {
            PickPending();
        }
        finally
        {
            choosing = false;
        }
    }

    private void PickPending()
    {
        var clips = Pending();
        if (clips.Length == 0)
        {
            MessageBox.Show("There are no unsaved recordings.", "Unsaved recordings");
            return;
        }

        using var picker = new Form
        {
            Text = "Unsaved recordings", FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen, AutoScaleMode = AutoScaleMode.Dpi,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimizeBox = false, MaximizeBox = false,
        };
        var list = new ListBox { Width = 400, Height = 180, AccessibleName = "Unsaved recordings" };
        list.Items.AddRange(clips);
        list.SelectedIndex = 0;
        var open = new Button { Text = "Continue", AutoSize = true, DialogResult = DialogResult.OK };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        var discard = new Button { Text = "Discard", AutoSize = true };
        discard.Click += (_, _) =>
        {
            if (list.SelectedItem is not PendingClip clip || !ConfirmDiscard(clip, picker))
                return;
            list.Items.Remove(clip);
            if (list.Items.Count > 0)
                list.SelectedIndex = 0;
            else
                picker.DialogResult = DialogResult.Cancel;
        };
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        buttons.Controls.AddRange([open, discard, close]);
        var layout = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12),
        };
        layout.Controls.AddRange([list, buttons]);
        picker.Controls.Add(layout);
        picker.AcceptButton = open;
        picker.CancelButton = close;
        if (picker.ShowDialog() == DialogResult.OK && list.SelectedItem is PendingClip chosen)
            Enqueue(chosen, ask: true);
    }

    private static bool ConfirmDiscard(PendingClip clip, IWin32Window? owner = null)
    {
        const string caption = "Discard recording";
        var message = $"Discard {clip.Title}?{Environment.NewLine}{Environment.NewLine}This deletes the temporary recording.";
        if (MessageBox.Show(owner, message, caption, MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return false;
        if (RecordingExporter.TryDelete(clip.Path))
            return true;
        MessageBox.Show(owner, "The temporary file could not be removed. Try again later.", caption,
            MessageBoxButtons.OK, MessageBoxIcon.Error);
        return false;
    }

    private PendingClip[] Pending()
    {
        var clips = new List<PendingClip>();
        foreach (var folder in storage.PendingFolders())
        {
            if (!Directory.Exists(folder))
                continue;
            try
            {
                clips.AddRange(Directory.EnumerateFiles(folder).Select(PendingClip.FromFile).OfType<PendingClip>());
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Notify("Unsaved recordings", "A temporary recordings folder is unavailable.");
            }
        }
        return clips.OrderByDescending(clip => clip.Title, StringComparer.CurrentCulture).ToArray();
    }

    public void Enqueue(PendingClip clip, bool ask = false)
    {
        if (queuedPaths.Add(clip.Path))
            queue.Enqueue((clip, ask));
    }

    public async void ProcessReady()
    {
        if (Busy || queue.Count == 0)
            return;

        processing = true;
        try
        {
            while (queue.TryDequeue(out var item))
            {
                try
                {
                    if (File.Exists(item.Clip.Path))
                        await SaveOneAsync(item.Clip, item.Ask);
                }
                catch (Exception exception)
                {
                    MessageBox.Show(exception.Message, "Could not process recording", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally
                {
                    queuedPaths.Remove(item.Clip.Path);
                }
            }
        }
        finally
        {
            processing = false;
        }
    }

    private async Task SaveOneAsync(PendingClip clip, bool ask)
    {
        var settings = preferences;
        ClipEdits? edits = null;
        while (true)
        {
            var save = new TaskDialogButton("Save");
            var edit = new TaskDialogButton("Edit");
            var later = new TaskDialogButton("Keep for later");
            var discard = new TaskDialogButton("Discard");
            var action = TaskDialog.ShowDialog(new TaskDialogPage
            {
                Caption = "Simple Video Snipper", Heading = "Recording ready", Text = clip.Title,
                Buttons = { save, edit, later, discard }, AllowCancel = true, DefaultButton = save,
            });
            if (action == save)
                break;
            if (action == discard)
            {
                if (ConfirmDiscard(clip))
                    return;
                continue;
            }
            if (action != edit)
            {
                NotifyKept();
                return;
            }

            try
            {
                tray.Text = "Simple Video Snipper — Opening editor";
                using var media = await ClipEditMedia.OpenAsync(clip);
                using var editor = new ClipEditor(clip.Title, media,
                    (owner, preview) => SaveGifAsync(owner, clip, settings, preview));
                var editResult = editor.ShowDialog();
                await editor.StopPreviewAsync();
                if (editResult != DialogResult.OK)
                    continue;
                edits = editor.Edits;
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                MessageBox.Show(exception.Message, "Could not open editor", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                tray.Text = "Simple Video Snipper";
            }
        }

        ExportRequest? request = ask || settings.Mode == SaveMode.Ask
            ? ChooseFile(clip, settings)
            : ExportRequest.Quick(clip, settings);
        while (request is { } destination)
        {
            ExportResult result;
            try
            {
                if (storage.IsInPendingFolder(destination.Path))
                    throw new IOException("Choose a save location outside the temporary recording files.");
                tray.Text = "Simple Video Snipper — Saving recording";
                result = await Task.Run(() => RecordingExporter.SaveAsync(clip, destination with { Edits = edits }));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                request = ChooseRetry(clip, settings, destination, exception.Message);
                continue;
            }
            finally
            {
                tray.Text = "Simple Video Snipper";
            }

            ShowSavedNotice(result, settings.AutoCopy);
            return;
        }
        NotifyKept();
    }

    private static ExportRequest? ChooseFile(PendingClip clip, SavePreferences settings, ExportRequest? previous = null)
    {
        var format = previous?.Format ?? settings.Format;
        var folder = previous is { } request ? Path.GetDirectoryName(request.Path) : settings.Folder;
        PrepareDefaultSaveFolder(folder);
        while (true)
        {
            using var picker = new SaveFileDialog
            {
                Title = "Save recording as", Filter = ExportFormats.Filter, FilterIndex = format == ExportFormat.WebM ? 2 : 1,
                InitialDirectory = folder is not null && Directory.Exists(folder) ? folder : "",
                FileName = previous is { } failed ? Path.GetFileNameWithoutExtension(failed.Path) : clip.Title,
                AddExtension = true, CheckPathExists = true, OverwritePrompt = false, RestoreDirectory = true,
            };
            if (picker.ShowDialog() != DialogResult.OK)
                return null;
            var selected = ExportFormats.FromPath(picker.FileName) ?? (picker.FilterIndex == 2 ? ExportFormat.WebM : ExportFormat.Mp4);
            var path = Path.ChangeExtension(picker.FileName, selected.Extension());
            var replace = File.Exists(path);
            if (!replace || MessageBox.Show($"Replace {Path.GetFileName(path)}?", "Save recording",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                return new ExportRequest(path, selected, replace);
            previous = new ExportRequest(path, selected);
            folder = Path.GetDirectoryName(path);
            format = selected;
        }
    }

    private static ExportRequest? ChooseRetry(PendingClip clip, SavePreferences settings, ExportRequest failed, string error)
        => ShowSaveRetry(null, "Could not save the recording",
            error + Environment.NewLine + Environment.NewLine + "The temporary recording is still available.", "Keep for later") switch
        {
            SaveRetryAction.Retry => failed,
            SaveRetryAction.SaveAs => ChooseFile(clip, settings, failed),
            _ => null,
        };

    public async Task SaveQuickGifAsync(PendingClip clip)
    {
        var folder = SaveFolder;
        processing = true;
        try
        {
            tray.Text = "Simple Video Snipper — Creating GIF";
            if (storage.IsInPendingFolder(folder))
                throw new IOException("Choose a save folder outside the temporary recording files.");
            var result = await Task.Run(() => RecordingExporter.SaveQuickGifAsync(clip, folder));
            ShowSavedNotice(result, autoCopy: true, quickGif: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            MessageBox.Show(exception.Message + Environment.NewLine + Environment.NewLine +
                "The recording is still available under Unsaved recordings in the tray.",
                "Could not create GIF", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            tray.Text = "Simple Video Snipper";
            processing = false;
        }
    }

    private async Task SaveGifAsync(IWin32Window owner, PendingClip clip, SavePreferences settings, string preview)
    {
        var request = ChooseGifFile(owner, clip.Title, settings.Folder);
        while (request is { } destination)
        {
            ExportResult result;
            try
            {
                if (storage.IsInPendingFolder(destination.Path))
                    throw new IOException("Choose a save location outside the temporary recording files.");
                tray.Text = "Simple Video Snipper — Saving GIF";
                result = await RecordingExporter.SaveGifCopyAsync(preview, destination.Path, destination.Replace);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                request = ShowSaveRetry(owner, "Could not save the GIF",
                    exception.Message + Environment.NewLine + Environment.NewLine + "The GIF preview is still available.", "Back to preview") switch
                {
                    SaveRetryAction.Retry => destination,
                    SaveRetryAction.SaveAs => ChooseGifFile(owner, clip.Title, settings.Folder, destination.Path),
                    _ => null,
                };
                continue;
            }
            finally
            {
                tray.Text = "Simple Video Snipper";
            }

            ShowSavedNotice(result, autoCopy: false, owner);
            return;
        }
    }

    private static (string Path, bool Replace)? ChooseGifFile(IWin32Window owner, string title, string folder, string? previous = null)
    {
        PrepareDefaultSaveFolder(folder);
        while (true)
        {
            var initialFolder = previous is null ? folder : Path.GetDirectoryName(previous);
            using var picker = new SaveFileDialog
            {
                Title = "Save GIF as", Filter = "Animated GIF (*.gif)|*.gif", DefaultExt = "gif",
                InitialDirectory = Directory.Exists(initialFolder) ? initialFolder : "",
                FileName = previous is null ? title : Path.GetFileNameWithoutExtension(previous),
                AddExtension = true, CheckPathExists = true, OverwritePrompt = false, RestoreDirectory = true,
            };
            if (picker.ShowDialog(owner) != DialogResult.OK)
                return null;
            var path = Path.ChangeExtension(picker.FileName, ".gif");
            var replace = File.Exists(path);
            if (!replace || MessageBox.Show(owner, $"Replace {Path.GetFileName(path)}?", "Save GIF",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                return (path, replace);
            previous = path;
        }
    }

    private static void PrepareDefaultSaveFolder(string? folder)
    {
        if (folder != SavePreferences.DefaultFolder || Directory.Exists(folder))
            return;
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The picker can still offer another directory.
        }
    }

    private static SaveRetryAction ShowSaveRetry(IWin32Window? owner, string heading, string text, string cancelText)
    {
        var retry = new TaskDialogButton("Retry");
        var saveAs = new TaskDialogButton("Save As…");
        var page = new TaskDialogPage
        {
            Caption = "Simple Video Snipper", Heading = heading, Text = text,
            Icon = TaskDialogIcon.Error, Buttons = { retry, saveAs, new TaskDialogButton(cancelText) }, AllowCancel = true,
        };
        var choice = owner is null ? TaskDialog.ShowDialog(page) : TaskDialog.ShowDialog(owner, page);
        if (choice == retry)
            return SaveRetryAction.Retry;
        return choice == saveAs ? SaveRetryAction.SaveAs : SaveRetryAction.Cancel;
    }

    private void ShowSavedNotice(ExportResult result, bool autoCopy, IWin32Window? owner = null, bool quickGif = false)
    {
        notice?.Dispose();
        notice = new SavedRecordingNotice(result, autoCopy);
        if (quickGif && notice.Copied && result.CleanupWarning is null)
        {
            notice.Dispose();
            notice = null;
            Notify("GIF copied", "Press Ctrl+V to paste your animated GIF.");
            return;
        }
        NativeCaptureMethods.ExcludeWindow(notice);
        if (owner is null)
            notice.Show();
        else
            notice.Show(owner);
    }

    public void OpenSaveFolder()
    {
        try
        {
            Directory.CreateDirectory(SaveFolder);
            Process.Start(new ProcessStartInfo(SaveFolder) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            MessageBox.Show(exception.Message, "Could not open the save folder", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void Notify(string title, string message) => tray.ShowBalloonTip(5000, title, message, ToolTipIcon.Info);
    private void NotifyKept() => Notify("Recording kept", "Open Unsaved recordings from the tray to save it later.");
    public void Dispose() => notice?.Dispose();
}

internal sealed class SavedRecordingNotice : Form
{
    private readonly Label state = new() { AutoSize = true, MaximumSize = new Size(430, 0) };
    private readonly string path;
    private readonly string? cleanupWarning;
    private readonly string fileType;

    public SavedRecordingNotice(ExportResult result, bool autoCopy)
    {
        path = result.Path;
        cleanupWarning = result.CleanupWarning;
        var gif = Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase);
        fileType = gif ? "GIF" : "video";
        Text = gif ? "GIF saved" : "Recording saved";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var open = new Button { Text = "Open", AutoSize = true };
        var folder = new Button { Text = "Show in folder", AutoSize = true };
        var copy = new Button { Text = $"Copy {fileType} file", AutoSize = true };
        open.Click += (_, _) => Launch(new ProcessStartInfo(path) { UseShellExecute = true });
        folder.Click += (_, _) => Launch(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        copy.Click += (_, _) => Copy();
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        actions.Controls.AddRange([open, folder, copy]);
        var layout = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12),
        };
        layout.Controls.AddRange([state, actions]);
        Controls.Add(layout);
        if (autoCopy)
            Copy();
        else
            SetStatus("Saved");
    }

    protected override bool ShowWithoutActivation => true;

    public bool Copied { get; private set; }

    private void SetStatus(string status) => state.Text = string.Join(Environment.NewLine,
        new[] { status, path, cleanupWarning }.OfType<string>());

    private void Copy()
    {
        try
        {
            Clipboard.SetDataObject(FileData(path), copy: true, retryTimes: 5, retryDelay: 80);
            Copied = true;
            SetStatus($"Copied the {fileType} file");
        }
        catch (ExternalException)
        {
            SetStatus($"Saved. Clipboard is busy. Use Copy {fileType} file to retry.");
        }
    }

    internal static DataObject FileData(string path)
    {
        var data = new DataObject();
        data.SetFileDropList(new StringCollection { path });
        // Supply the encoded animation to image-aware apps as well as a persistent file for attachments.
        // Large recordings use the file alone to avoid duplicating them in clipboard memory.
        if (Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (new FileInfo(path).Length <= 32 * 1024 * 1024)
                {
                    var gif = File.ReadAllBytes(path);
                    data.SetData("GIF", false, new MemoryStream(gif, writable: false));
                    data.SetData("image/gif", false, new MemoryStream(gif, writable: false));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The Windows file drop can still be placed on the clipboard.
            }
        }
        return data;
    }

    private void Launch(ProcessStartInfo start)
    {
        try
        {
            Process.Start(start);
        }
        catch (Win32Exception exception)
        {
            SetStatus(exception.Message);
        }
    }
}
