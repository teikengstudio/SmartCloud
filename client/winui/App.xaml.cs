global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;

using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Forms = System.Windows.Forms;

namespace SmartCloud.Desktop;

public sealed partial class DesktopApp : Application
{
    private static readonly string IconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SmartCloud.ico");
    private readonly Dictionary<Window, Action> windows = [];
    private bool silentResident;
    private const int MaxActivationBytes = 32768;
    private Window? hiddenWindow;
    private DispatcherQueue? dispatcher;
    private Mutex? instance;
    private CancellationTokenSource? stop;
    private Forms.NotifyIcon? tray;
    private System.Drawing.Icon? trayIcon;
    private bool quitting;

    internal static DesktopApp Instance => (DesktopApp)Current;

    public DesktopApp()
    {
        DesktopCrash.Initialize(this);
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var request = DesktopLaunch.Parse(Environment.GetCommandLineArgs()[1..]);
        dispatcher = DispatcherQueue.GetForCurrentThread();
        if (instance is not null) { RouteLaunch(request); return; }

        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        // Two portable copies must not activate or update each other's installation.
        var install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).ToUpperInvariant();
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(install)).AsSpan(0, 16));
        string key = $"SmartCloud.Desktop.{identity.User!.Value}.{process.SessionId}.{scope}";
        var gate = new Mutex(initiallyOwned: true, $"Local\\{key}", out bool primary);
        if (!primary)
        {
            gate.Dispose();
            try
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(request);
                if (payload.Length > MaxActivationBytes) throw new IOException("Activation command is too long.");
                using var pipe = new NamedPipeClientStream(".", key, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(2000);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await pipe.WriteAsync(BitConverter.GetBytes(payload.Length), deadline.Token);
                await pipe.WriteAsync(payload, deadline.Token);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (request.SilentUpdate)
                {
                    DesktopUpdate.LogSilentUpdate($"无法转发更新请求：{ex.Message}");
                    Environment.ExitCode = 1;
                }
            }
            Exit();
            return;
        }

        instance = gate;
        DesktopCrash.StartNativeWatcher();
        stop = new CancellationTokenSource();
        silentResident = request.Silent && request.Error is null;
        _ = ListenAsync(key, stop.Token);
        SmartCloudWorkspace.Shared.SettingsChanged += UpdateTray;
        UpdateTray();
        DesktopTransferNotifications.Initialize();
        _ = MonitorLessonAsync(stop.Token);
        RouteLaunch(request);
        dispatcher.TryEnqueue(() => DesktopUpdate.ConfirmStartup());
    }

    internal void OpenWindow()
    {
        if (quitting) return;
        if (hiddenWindow is { } window and not QuickLessonWindow)
        {
            hiddenWindow = null;
            window.AppWindow.Show();
            window.Activate();
            return;
        }

        OpenWindow(null, null);
        if (hiddenWindow is QuickLessonWindow quick) CloseWindow(quick);
    }

    internal void OpenWindow(SmartCloudConnection? startConnection, SmartCloudCrumb[]? startTrail) => OpenBrowser(startConnection, startTrail);

    private SmartCloudBrowser? OpenBrowser(SmartCloudConnection? startConnection = null, SmartCloudCrumb[]? startTrail = null, DesktopLaunch? launch = null)
    {
        if (quitting) return null;
        var browser = new SmartCloudBrowser(startConnection, startTrail, launch);
        var window = new Window();
        var appTitle = DesktopText.Get("SmartCloudTitle");
        var appWindow = window.AppWindow;
        browser.WindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        bool customCaption = Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported();
        if (customCaption)
            window.ExtendsContentIntoTitleBar = true;
        string locationName = startTrail is { Length: > 0 } ? startTrail[^1].Label : DesktopText.Get("ThisPC");
        void UpdateTitle(string location)
        {
            locationName = location;
            window.Title = $"{location} — {appTitle}";
            double scale = browser.XamlRoot?.RasterizationScale ?? 1;
            browser.UpdateCaption(location, customCaption ? appWindow.TitleBar.RightInset / scale : 0);
        }
        UpdateTitle(locationName);
        browser.LocationChanged += UpdateTitle;
        window.AppWindow.SetIcon(IconPath);
        window.AppWindow.Resize(new SizeInt32(1060, 690));
        void OnActivated(object sender, WindowActivatedEventArgs args) => UpdateTitle(locationName);
        TrackWindow(window, () =>
        {
            if (customCaption) window.Activated -= OnActivated;
            browser.LocationChanged -= UpdateTitle;
            browser.CloseBrowser();
        });
        window.Content = browser;
        if (customCaption)
        {
            window.SetTitleBar(browser.CaptionDragTarget);
            window.Activated += OnActivated;
        }
        window.Activate();
        return browser;
    }

    private void TrackWindow(Window window, Action cleanup)
    {
        windows.Add(window, cleanup);
        window.AppWindow.Closing += (_, args) =>
        {
            if (!windows.ContainsKey(window)) return;
            args.Cancel = true;
            // Tear down the browser on the dispatcher before destroying its XAML root.
            dispatcher!.TryEnqueue(() => CloseWindow(window));
        };
    }

    private void CloseWindow(Window window)
    {
        if (!windows.TryGetValue(window, out var cleanup)) return;
        if (!quitting && windows.Count == 1)
        {
            if (silentUpdatePreparing || silentUpdate is not null)
            {
                hiddenWindow = window;
                window.AppWindow.Hide();
                InstallSilentUpdateIfIdle();
                return;
            }
            if (!KeepResident) { Quit(); return; }
            hiddenWindow = window;
            window.AppWindow.Hide();
            return;
        }

        windows.Remove(window);
        if (hiddenWindow == window) hiddenWindow = null;
        cleanup();
        window.Close();
        if (!quitting) InstallSilentUpdateIfIdle();
    }

    private bool KeepResident => silentResident || SmartCloudWorkspace.Shared.KeepReady;

    private void UpdateTray()
    {
        if (!KeepResident)
        {
            RemoveTray();
            if (hiddenWindow is { } hidden) CloseWindow(hidden);
            return;
        }
        if (tray is not null) return;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(DesktopText.Get("SmartCloudNewWindow"), null, (_, _) => dispatcher!.TryEnqueue(OpenWindow));
        menu.Items.Add("退出", null, (_, _) => dispatcher!.TryEnqueue(Quit));
        trayIcon = new System.Drawing.Icon(IconPath);
        tray = new Forms.NotifyIcon { Text = DesktopText.Get("SmartCloudTitle"), Icon = trayIcon, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => dispatcher!.TryEnqueue(OpenWindow);
        tray.Visible = true;
    }

    private void RemoveTray()
    {
        if (tray is not { } icon) return;
        tray = null;
        icon.Visible = false;
        var menu = icon.ContextMenuStrip;
        icon.Dispose();
        menu?.Dispose();
        trayIcon?.Dispose();
        trayIcon = null;
    }

    internal void Quit()
    {
        if (quitting) return;
        quitting = true;
        DesktopTransferNotifications.Dispose();
        SmartCloudWorkspace.Shared.SettingsChanged -= UpdateTray;
        stop?.Cancel();
        silentUpdate?.Dispose();
        silentUpdate = null;
        stop?.Dispose();
        lessonIpc.Dispose();
        RemoveTray();
        foreach (var window in windows.Keys.ToArray()) CloseWindow(window);
        SmartCloudWorkspace.Shared.Stop();
        instance?.ReleaseMutex();
        instance?.Dispose();
        instance = null;
        DesktopCrash.StopNativeWatcher();
        Exit();
    }

    private async Task ListenAsync(string key, CancellationToken ct)
    {
        var header = new byte[sizeof(int)];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(key, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await pipe.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
                    int size = BitConverter.ToInt32(header);
                    if (size is <= 0 or > MaxActivationBytes) continue;
                    var data = new byte[size];
                    await pipe.ReadExactlyAsync(data, deadline.Token).ConfigureAwait(false);
                    if (JsonSerializer.Deserialize<DesktopLaunch>(data) is { } request)
                        dispatcher!.TryEnqueue(() => RouteLaunch(request));
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (JsonException) { }
                catch (IOException) { await Task.Delay(150, ct).ConfigureAwait(false); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
