using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;

namespace SimpleVideoSnipper;

internal static class Program
{
    internal static string Profile { get; } = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "SnipperProfile")?.Value ?? "SimpleVideoSnipper";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var startInTray = args.Contains("--tray");
        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Profile);
        using var instance = new Mutex(true, $@"Local\{Profile}.Running", out var firstInstance);
        using var showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{Profile}.ShowWindow");
        if (!firstInstance)
        {
            if (!startInTray)
                showWindow.Set();
            return;
        }

        try
        {
            var store = new PreferencesStore(Path.Combine(appData, "settings.json"));
            var preferences = store.Load(out var warning);
            var storage = new RecordingStorage(appData, Profile);
            storage.Apply(preferences);
            using var tray = new RecordingTray(RecordingHost.Start(storage.PrepareCapture), storage,
                store, preferences, warning, args.Contains("--open"), startInTray, showWindow);
            Application.Run(tray);
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }

    private static void ShowError(string message) =>
        MessageBox.Show(message, "Simple Video Snipper", MessageBoxButtons.OK, MessageBoxIcon.Error);

    private sealed class RecordingTray : ApplicationContext
    {
        private enum CaptureMode { Area, Window, Gif }

        private readonly RecordingHost host;
        private readonly NotifyIcon icon;
        private readonly ContextMenuStrip menu;
        private readonly Form window;
        private readonly System.Windows.Forms.Timer refresh;
        private readonly GlobalCaptureShortcut shortcut;
        private readonly GlobalCaptureShortcut gifShortcut;
        private readonly SaveWorkflow saves;
        private RecordingToolbar? captureToolbar;
        private bool selecting;

        public RecordingTray(RecordingHost host, RecordingStorage storage, PreferencesStore store,
            SavePreferences preferences, string? settingsWarning, bool openOnLaunch, bool startInTray, EventWaitHandle showWindow)
        {
            this.host = host;
            menu = new ContextMenuStrip();
            icon = new NotifyIcon
            {
                Text = "Simple Video Snipper",
                Icon = SystemIcons.Application,
                ContextMenuStrip = menu,
                Visible = true,
            };
            shortcut = new GlobalCaptureShortcut(preferences.SnipShortcut, () => BeginCapture(CaptureMode.Area));
            gifShortcut = new GlobalCaptureShortcut(CaptureShortcut.QuickGif, () => BeginCapture(CaptureMode.Gif));
            saves = new SaveWorkflow(storage, store, preferences, icon, shortcut);
            var selectArea = menu.Items.Add("Record area", null, (_, _) => BeginCapture(CaptureMode.Area));
            var selectGif = menu.Items.Add("Record GIF", null, (_, _) => BeginCapture(CaptureMode.Gif));
            var selectWindow = menu.Items.Add("Record window", null, (_, _) => BeginCapture(CaptureMode.Window));
            menu.Items.Add("Open Chrome recorder", null, (_, _) => OpenRecorder());
            var stop = menu.Items.Add("Stop recording", null, (_, _) => RequestStop());
            var settings = menu.Items.Add("Settings…", null, (_, _) => saves.ShowSettings());
            var pending = menu.Items.Add("Unsaved recordings…", null, (_, _) => saves.ShowPending());
            menu.Items.Add("Open save folder", null, (_, _) => saves.OpenSaveFolder());
            menu.Items.Add(new ToolStripSeparator());
            var exit = menu.Items.Add("Exit", null, (_, _) => ExitThread());
            menu.Opening += (_, _) =>
            {
                selectArea.Enabled = !selecting && !host.IsRecording && !saves.Busy;
                selectWindow.Enabled = selectGif.Enabled = selectArea.Enabled;
                stop.Enabled = host.IsRecording;
                settings.Enabled = pending.Enabled = !selecting && !host.IsRecording && !saves.Busy;
                exit.Enabled = !selecting && !host.IsRecording && !saves.Busy;
            };

            var areaButton = new Button { Text = "Record area", AutoSize = true };
            areaButton.Click += (_, _) => BeginCapture(CaptureMode.Area);
            var gifButton = new Button { Text = "Record GIF", AutoSize = true };
            gifButton.Click += (_, _) => BeginCapture(CaptureMode.Gif);
            var windowButton = new Button { Text = "Record window", AutoSize = true };
            windowButton.Click += (_, _) => BeginCapture(CaptureMode.Window);
            var openButton = new Button { Text = "Open Chrome recorder", AutoSize = true };
            openButton.Click += (_, _) => OpenRecorder();
            var stopButton = new Button { Text = "Stop recording", AutoSize = true, Enabled = false };
            stopButton.Click += (_, _) => RequestStop();
            var settingsButton = new Button { Text = "Settings", AutoSize = true };
            settingsButton.Click += (_, _) => saves.ShowSettings();
            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            var shortcutLabel = new Label
            {
                AutoSize = true,
                Margin = new Padding(3, 8, 3, 3),
            };
            actions.Controls.AddRange([areaButton, gifButton, windowButton, openButton, stopButton, settingsButton]);
            var layout = new FlowLayoutPanel
            {
                AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12),
            };
            layout.Controls.AddRange([actions, shortcutLabel]);
            shortcut.Changed += UpdateShortcutLabels;
            UpdateShortcutLabels();

            window = new Form
            {
                Text = "Simple Video Snipper",
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                AutoScaleMode = AutoScaleMode.Dpi,
                AcceptButton = openButton,
            };
            icon.DoubleClick += (_, _) => ShowWindow();
            window.Controls.Add(layout);
            window.FormClosing += (_, args) =>
            {
                if (args.CloseReason == CloseReason.UserClosing)
                {
                    args.Cancel = true;
                    window.Hide();
                }
            };
            refresh = new System.Windows.Forms.Timer { Interval = 250 };
            refresh.Tick += (_, _) =>
            {
                if (!selecting && !saves.Busy && showWindow.WaitOne(0))
                    ShowWindow();
                var recording = host.IsRecording;
                stopButton.Enabled = recording;
                areaButton.Enabled = !recording && !selecting && !saves.Busy;
                windowButton.Enabled = gifButton.Enabled = areaButton.Enabled;
                settingsButton.Enabled = !recording && !selecting && !saves.Busy;
                if (!recording && !selecting)
                    saves.ProcessReady();
            };
            refresh.Start();
            // Chrome recordings and startup notifications need a UI handle even before the window is shown.
            _ = window.Handle;
            host.RecordingReady += OnRecordingReady;
            window.BeginInvoke(() =>
            {
                saves.Start(settingsWarning);
                if (startInTray && !gifShortcut.IsRegistered)
                    icon.ShowBalloonTip(5000, "GIF shortcut unavailable",
                        $"{gifShortcut.Binding} is in use. Choose Record GIF from the tray.", ToolTipIcon.Warning);
                if (openOnLaunch)
                    OpenRecorder();
            });
            if (!startInTray)
                window.Show();

            void UpdateShortcutLabels()
            {
                var binding = shortcut.Binding;
                selectArea.Text = shortcut.IsRegistered ? $"Record area ({binding})" : "Record area";
                selectGif.Text = gifShortcut.IsRegistered ? $"Record GIF ({gifShortcut.Binding})" : "Record GIF";
                var areaHint = shortcut.IsRegistered ? $"Area shortcut: {binding}" : $"{binding} is unavailable. Use Record area.";
                var stopKey = CaptureShortcut.GifStopForCurrentLayout() ?? gifShortcut.Binding;
                var gifHint = gifShortcut.IsRegistered ? $"GIF: {gifShortcut.Binding} to start, {stopKey} to stop and copy."
                    : $"{gifShortcut.Binding} is unavailable. Use Record GIF.";
                shortcutLabel.Text = $"{areaHint}     {gifHint}";
            }
        }

        private void ShowWindow()
        {
            if (captureToolbar is not null)
            {
                captureToolbar.Activate();
                return;
            }
            window.Show();
            if (window.WindowState == FormWindowState.Minimized)
                window.WindowState = FormWindowState.Normal;
            window.Activate();
        }

        private void OnRecordingReady(PendingClip clip)
        {
            try
            {
                if (window.IsHandleCreated && !window.IsDisposed)
                    window.BeginInvoke(() => saves.Enqueue(clip));
            }
            catch (InvalidOperationException) when (!window.IsHandleCreated || window.IsDisposed)
            {
                // The finalized clip will be available in Unsaved recordings on the next launch.
            }
        }

        private void OpenRecorder() => Open("chrome.exe", host.RecorderUrl);

        private void RequestStop()
        {
            if (captureToolbar is not null)
                captureToolbar.RequestStop();
            else
                host.RequestStop();
        }

        private async void BeginCapture(CaptureMode mode)
        {
            var gif = mode == CaptureMode.Gif;
            if (captureToolbar is not null)
            {
                if (!captureToolbar.IsGif)
                    captureToolbar.Activate();
                else if (gif && captureToolbar.UseGifShortcutToStop)
                    captureToolbar.RequestStop();
                return;
            }
            if (selecting || saves.Busy)
                return;
            if (host.IsRecording)
            {
                window.Show();
                window.Activate();
                return;
            }

            // Resolve ² before the selection overlay takes focus from the app being recorded.
            var stopKey = gif ? CaptureShortcut.GifStopForCurrentLayout() : null;
            var showWindowOnCancel = window.Visible;
            window.Hide();
            try
            {
                selecting = true;
                CaptureTarget target;
                AudioSelection audio;
                try
                {
                    var startOnRelease = gif || (mode == CaptureMode.Area && saves.StartAreaOnSelection);
                    var savedAudio = gif ? default : saves.CaptureAudio;
                    var selection = mode == CaptureMode.Window ? ChooseWindow()
                        : ChooseArea(startOnRelease, gif, stopKey ?? (gifShortcut.IsRegistered ? gifShortcut.Binding : null));
                    using var options = selection is null || startOnRelease ? null : new AudioOptionsDialog(savedAudio);
                    if (selection is null || (options is not null && options.ShowDialog() != DialogResult.OK))
                    {
                        if (showWindowOnCancel)
                            window.Show();
                        return;
                    }

                    target = selection.Value;
                    audio = options?.Selection ?? savedAudio;
                }
                finally
                {
                    selecting = false;
                }

                using var session = host.TryStartRecording();
                if (session is null)
                {
                    ShowError("Finish the current recording before starting another.");
                    return;
                }

                var pendingFolder = host.PrepareCaptureFolder();
                using var toolbar = new RecordingToolbar(target, session, gif ? gifShortcut : null, stopKey);
                captureToolbar = toolbar;
                var excluded = NativeCaptureMethods.ExcludeWindow(toolbar);
                toolbar.Show();
                if (!target.IsWindow && !excluded && toolbar.Bounds.IntersectsWith(target.Bounds))
                    toolbar.Hide(); // The tray Stop remains available for full-display selections.

                var warnings = gif ? null : new Progress<string>(message =>
                {
                    if (!toolbar.IsDisposed)
                        toolbar.ShowAudioWarning(message);
                    icon.ShowBalloonTip(4000, "Recording audio", message, ToolTipIcon.Warning);
                });
                var staged = await Task.Run(() => ScreenRecorder.RecordAsync(target, audio, pendingFolder,
                    session.StopRequested, warnings));
                if (staged is null)
                {
                    if (gif)
                        icon.ShowBalloonTip(4000, "No GIF recorded", "Wait for recording to start before stopping.", ToolTipIcon.Info);
                    return;
                }

                var clip = new PendingClip(staged, ExportFormat.Mp4);
                if (gif)
                {
                    toolbar.ShowGifExport();
                    await saves.SaveQuickGifAsync(clip);
                }
                else
                    saves.Enqueue(clip);
            }
            catch (Exception exception)
            {
                ShowError(exception.GetBaseException().Message);
            }
            finally
            {
                captureToolbar = null;
            }
        }

        private static CaptureTarget? ChooseArea(bool startOnRelease, bool gif, CaptureShortcut? stopKey)
        {
            using var overlay = new AreaSelectionOverlay(Screen.FromPoint(Cursor.Position), startOnRelease, gif, stopKey);
            NativeCaptureMethods.ExcludeWindow(overlay);
            return overlay.ShowDialog() == DialogResult.OK && !overlay.Selection.Region.IsEmpty
                ? CaptureTarget.FromArea(overlay.Selection)
                : null;
        }

        private static CaptureTarget? ChooseWindow()
        {
            using var picker = new WindowSelectionDialog();
            return picker.ShowDialog() == DialogResult.OK && picker.Selection is { } selected
                ? new CaptureTarget(selected.Handle, selected.Bounds, null)
                : null;
        }

        private static void Open(string target, string arguments = "")
        {
            try
            {
                Process.Start(new ProcessStartInfo(target, arguments) { UseShellExecute = true });
            }
            catch (Win32Exception exception)
            {
                ShowError(exception.Message);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                refresh.Dispose();
                host.RecordingReady -= OnRecordingReady;
                shortcut.Dispose();
                gifShortcut.Dispose();
                window.Dispose();
                saves.Dispose();
                icon.Dispose();
                menu.Dispose();
                host.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
