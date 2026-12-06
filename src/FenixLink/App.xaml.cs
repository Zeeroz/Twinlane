using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using FenixLink.Core;
using FenixLink.Ndi;
using FenixLink.Util;
using Wpf.Ui.Appearance;

namespace FenixLink;

public partial class App : Application
{
    private const string MutexName = "FenixLink.SingleInstance.v1";
    private const string ShowEventName = "FenixLink.ShowWindow.v1";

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
        Loc.Init(Settings.Language);
        StreamEngine.ApplyProcessPriority(Settings.Role == PcRole.Game && Settings.GamePriority);
        if (NdiLib.TryInitialize()) Log.Info($"NDI : {NdiLib.Version} ({NdiLib.LoadedPath})");
        else Log.Warn("NDI indisponible : " + NdiLib.LastError);
        Log.Info($"Réglages : langue {(Loc.English ? "en" : "fr")}, rôle {Settings.Role},{(Settings.TargetHeight == 0 ? "natif" : Settings.TargetHeight + "p")}{Settings.Fps}, " +
                 $"priorité au jeu {Settings.GamePriority}, son {Settings.SystemAudio}, micro {Settings.Microphone}, " +
                 $"retour {Settings.ReturnAudio}, micro vers stream {Settings.ForwardMic}, partage {Settings.ShareAudio}, VB-CABLE {Settings.ReceiveMic}");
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
