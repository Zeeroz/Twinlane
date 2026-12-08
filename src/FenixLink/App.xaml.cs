using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using FenixLink.Core;
using FenixLink.Ndi;
using FenixLink.Util;
using Microsoft.Win32;
using Wpf.Ui.Appearance;

namespace FenixLink;

public partial class App : Application
{
    private const string MutexName = "FenixLink.SingleInstance.v1";
    private const string ShowEventName = "FenixLink.ShowWindow.v1";
    private const string AppUserModelId = "FenixLink.Desktop.v2";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    private static void RegisterNotificationIdentity()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            Directory.CreateDirectory(AppSettings.Folder);
            string iconPath = Path.Combine(AppSettings.Folder, "fenixlink-v2.png");
            var res = GetResourceStream(new Uri("pack://application:,,,/Assets/fenixlink.png"));
            if (res?.Stream != null)
            {
                using var s = res.Stream;
                using var fs = File.Create(iconPath);
                s.CopyTo(fs);
            }
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
            key.SetValue("DisplayName", "FenixLink", RegistryValueKind.String);
            key.SetValue("IconUri", iconPath, RegistryValueKind.String);
            key.SetValue("IconBackgroundColor", "FF16161B", RegistryValueKind.String);
        }
        catch { /* non bloquant */ }
    }

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private TrayIcon? _tray;
    private MainWindow? _window;

    public static AppSettings Settings { get; private set; } = new();
    public static StreamEngine Engine { get; } = new();
    public static LinkService Link { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length >= 2 && e.Args[0] == "--selftest")
        {
            Shutdown(SelfTest.Run(e.Args[1]));
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--ndiperf")
        {
            Shutdown(SelfTest.RunNdiPerf(e.Args[1]));
            return;
        }
        if (e.Args.Length >= 4 && e.Args[0] == "--ndirecv")
        {
            Shutdown(SelfTest.RunNdiReceiver(e.Args[1], int.Parse(e.Args[2]), e.Args[3]));
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--linktest")
        {
            Shutdown(SelfTest.RunLink(e.Args[1]));
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--directtest")
        {
            Shutdown(SelfTest.RunDirectTest(e.Args[1]));
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--uipreview")
        {
            RenderUiPreviews(e.Args[1]);
            Shutdown(0);
            return;
        }

        bool updated = e.Args.Contains("--updated");
        bool restarted = e.Args.Contains("--restart");
        _mutex = new Mutex(true, MutexName, out var isFirst);
        // Juste après une mise à jour ou un changement de langue, l'ancienne instance peut mettre un instant à se fermer.
        if (!isFirst && (updated || restarted))
        {
            try { isFirst = _mutex.WaitOne(5000); } catch (AbandonedMutexException) { isFirst = true; }
        }
        if (!isFirst)
        {
            // Une instance tourne déjà : on lui demande de s'afficher.
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { /* ignoré */ }
            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var listener = new Thread(() =>
        {
            while (_showEvent.WaitOne())
                Dispatcher.BeginInvoke(ShowMainWindow);
        }) { IsBackground = true, Name = "FenixLink instance" };
        listener.Start();

        Thread.CurrentThread.Name ??= "interface";
        Log.Start();
        Log.Info($"FenixLink {Updater.CurrentVersion} démarré ({string.Join(' ', e.Args)}) ; Windows {Environment.OSVersion.Version} ; " +
                 $"{Environment.ProcessorCount} threads ; .NET {Environment.Version}");
        Updater.CleanupOldVersion();

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Erreur non gérée (interface)", args.Exception);
            MessageBox.Show(args.Exception.Message, Loc.T("FenixLink — erreur inattendue", "FenixLink — unexpected error"), MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Error("Erreur fatale", args.ExceptionObject as Exception);
            Log.Flush();
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Erreur dans une tâche", args.Exception);
            args.SetObserved();
        };

        // Orange #FF5C28 tel quel (WPF-UI éclaircit sinon l'accent en thème sombre).
        ApplicationAccentColorManager.Apply(
            Color.FromRgb(0xFF, 0x5C, 0x28),
            Color.FromRgb(0xFF, 0x5C, 0x28),
            Color.FromRgb(0xFF, 0x5C, 0x28),
            Color.FromRgb(0xFF, 0x7A, 0x4A));

        Settings = AppSettings.Load();
        Settings.Transport = TransportMode.Direct;
        RegisterNotificationIdentity();
        Loc.Init(Settings.Language);
        StreamEngine.ApplyProcessPriority(Settings.Role == PcRole.Game);
        Log.Info($"Réglages : rôle {Settings.Role}, {(Settings.TargetHeight == 0 ? "natif" : Settings.TargetHeight + "p")}{Settings.Fps}, " +
                 $"codec {Settings.DirectCodec}, {Settings.DirectBitrateMbps} Mbps");
        Link = new LinkService();
        try { Link.Apply(Settings); } catch { /* l'interface affichera l'erreur */ }

        _window = new MainWindow();
        _tray = new TrayIcon(ShowMainWindow, ToggleStream, ExitApp);
        Engine.StateChanged += (state, _) => Dispatcher.BeginInvoke(() => _tray?.SetLive(state == EngineState.Live, PcRole.Game));

        bool toTray = !updated && !restarted && (e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase)) || Settings.StartMinimized);
        if (updated) _window.ShowUpdatedNotice();
        if (!toTray) _window.Show();

        if (Settings.AutoStartStream && Settings.Role == PcRole.Game) _window.StartStream();
        _tray.SetLive(Settings.Role == PcRole.Stream && Link.IsSharing, Settings.Role);
    }

    private void RenderUiPreviews(string outDir)
    {
        Directory.CreateDirectory(outDir);
        ApplicationAccentColorManager.Apply(
            Color.FromRgb(0xFF, 0x5C, 0x28),
            Color.FromRgb(0xFF, 0x5C, 0x28),
            Color.FromRgb(0xFF, 0x5C, 0x28),
            Color.FromRgb(0xFF, 0x7A, 0x4A));
        Settings = AppSettings.Load();
        Loc.Init("fr");
        Link = new LinkService();
        var win = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowInTaskbar = false };
        win.Show();

        void Snap(string file)
        {
            win.UpdateLayout();
            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
            var root = (FrameworkElement)win.Content;
            int w = Math.Max(1, (int)Math.Round(root.ActualWidth * 2));
            int h = Math.Max(1, (int)Math.Round(root.ActualHeight * 2));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 192, 192, PixelFormats.Pbgra32);
            rtb.Render(root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(outDir, file));
            enc.Save(fs);
        }

        win.SetRole(PcRole.Game);
        win.SetSettingsPage(false);
        Snap("ui_game.png");

        win.SetRole(PcRole.Stream);
        win.SetSettingsPage(false);
        Snap("ui_stream.png");

        win.SetRole(PcRole.Game);
        win.SetSettingsPage(true);
        Snap("ui_settings.png");

        win.PrepareExit();
        Link.Dispose();
    }

    public void ShowMainWindow()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }

    private void ToggleStream() => _window?.ToggleMainAction();

    public void NotifyHiddenToTray() => _tray?.NotifyHidden();

    public void UpdateTray(bool active, PcRole role) => _tray?.SetLive(active, role);

    /// <summary>Relance FenixLink (changement de langue).</summary>
    public void Restart()
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        ExitApp();
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--restart") { UseShellExecute = false });
    }

    public void ExitApp()
    {
        Log.Info("Fermeture de FenixLink");
        _window?.PrepareExit();
        Engine.Stop();
        Link.Dispose();
        Settings.Save();
        NdiLib.Shutdown();
        _tray?.Dispose();
        _tray = null;
        _showEvent?.Dispose();
        Log.Flush();
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        Shutdown();
    }
}
