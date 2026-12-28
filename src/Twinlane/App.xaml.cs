using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using Twinlane.Core;
using Twinlane.Ndi;
using Twinlane.Util;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace Twinlane;

public partial class App : Application
{
    private const string MutexName = "Twinlane.SingleInstance.v1";
    private const string ShowEventName = "Twinlane.ShowWindow.v1";
    private const string ControlPipeName = "Twinlane.Control.v1";
    private const string AppUserModelId = "Twinlane.Desktop.v1";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    private static void RegisterNotificationIdentity()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            Directory.CreateDirectory(AppSettings.Folder);
            string iconPath = Path.Combine(AppSettings.Folder, "twinlane-v1.png");
            var res = GetResourceStream(new Uri("pack://application:,,,/Assets/twinlane.png"));
            if (res?.Stream != null)
            {
                using var s = res.Stream;
                using var fs = File.Create(iconPath);
                s.CopyTo(fs);
            }
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
            key.SetValue("DisplayName", "Twinlane", RegistryValueKind.String);
            key.SetValue("IconUri", iconPath, RegistryValueKind.String);
            key.SetValue("IconBackgroundColor", "FF202020", RegistryValueKind.String);
        }
        catch { /* non bloquant */ }
    }

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _ipcCts;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private ApplicationTheme _currentTheme = ApplicationTheme.Dark;
    private bool _applyingTheme;
    private bool _errorShowing;
    private DateTime _lastErrorShown = DateTime.MinValue;

    public static AppSettings Settings { get; private set; } = new();
    public static StreamEngine Engine { get; } = new();
    public static LinkService Link { get; private set; } = null!;
    public ApplicationTheme CurrentTheme => _currentTheme;

    public static ApplicationTheme DetectWindowsTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v && v == 1)
                return ApplicationTheme.Light;
        }
        catch { /* défaut sombre */ }
        return ApplicationTheme.Dark;
    }

    public void ApplyTheme(ApplicationTheme theme)
    {
        if (_applyingTheme) return;
        _applyingTheme = true;
        try
        {
            _currentTheme = theme;
            ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, updateAccent: false);
            ApplyCustomPalette(theme);
        }
        finally
        {
            _applyingTheme = false;
        }
    }

    public void ApplyCustomPalette(ApplicationTheme theme)
    {
        _currentTheme = theme;
        bool light = theme == ApplicationTheme.Light;
        var accent = light ? Color.FromRgb(0xC9, 0x3D, 0x0C) : Color.FromRgb(0xFF, 0x6A, 0x3D);
        var hover = light ? Color.FromRgb(0xB5, 0x35, 0x0A) : Color.FromRgb(0xFF, 0x7C, 0x54);
        var pressed = light ? Color.FromRgb(0x9E, 0x2D, 0x08) : Color.FromRgb(0xE8, 0x5B, 0x30);
        ApplicationAccentColorManager.Apply(accent, accent, hover, pressed);

        var targetUri = new Uri(light ? "Themes/Light.xaml" : "Themes/Dark.xaml", UriKind.Relative);
        var merged = Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            var src = merged[i].Source?.OriginalString;
            if (src != null && (src.EndsWith("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase)
                             || src.EndsWith("Themes/Light.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                merged.RemoveAt(i);
            }
        }
        merged.Add(new ResourceDictionary { Source = targetUri });
        _window?.OnThemeApplied();
    }

    private void OnSystemPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General) return;
        var theme = DetectWindowsTheme();
        if (theme != _currentTheme)
            Dispatcher.BeginInvoke(() => ApplyTheme(theme));
    }

    private void OnWpfUiThemeChanged(ApplicationTheme theme, Color _)
    {
        if (_applyingTheme) return;
        Dispatcher.BeginInvoke(() => ApplyCustomPalette(theme));
    }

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
        if (e.Args.Length >= 2 && e.Args[0] == "--nettest")
        {
            Shutdown(NetTest.Run(e.Args[1]));
            return;
        }
        if (e.Args.Length >= 4 && e.Args[0] == "--directserve")
        {
            Shutdown(NetTest.RunServe(int.Parse(e.Args[1]), int.Parse(e.Args[2]), e.Args[3],
                e.Args.Length > 4 ? Enum.Parse<Direct.DirectVideoCodec>(e.Args[4], ignoreCase: true) : Direct.DirectVideoCodec.H264,
                e.Args.Length > 5 ? int.Parse(e.Args[5]) : 1080));
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--uipreview")
        {
            RenderUiPreviews(e.Args[1]);
            Shutdown(0);
            return;
        }

        string? cliCommand = ParseCliCommand(e.Args);
        bool updated = e.Args.Contains("--updated");
        bool recovered = e.Args.Contains("--recover"); // relancé par le gardien après un plantage pendant un direct
        bool restarted = recovered || e.Args.Contains("--restart");
        _mutex = new Mutex(true, MutexName, out var isFirst);
        if (!isFirst && (updated || restarted))
        {
            try { isFirst = _mutex.WaitOne(5000); } catch (AbandonedMutexException) { isFirst = true; }
        }
        if (!isFirst)
        {
            // Une instance tourne déjà : on lui transmet la commande CLI (--start/--stop/--toggle/--show/--exit).
            string cmd = cliCommand ?? "show";
            if (!TrySendCliCommand(cmd) && cmd == "show")
            {
                try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { /* ignoré */ }
            }
            Shutdown(0);
            return;
        }
        if (cliCommand is "stop" or "exit")
        {
            // Rien à arrêter si aucune instance n'est active.
            _mutex.ReleaseMutex();
            _mutex.Dispose();
            _mutex = null;
            Shutdown(0);
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var showEvent = _showEvent;
        var listener = new Thread(() =>
        {
            try
            {
                while (showEvent.WaitOne())
                    Dispatcher.BeginInvoke(ShowMainWindow);
            }
            catch (ObjectDisposedException) { /* fermeture de Twinlane */ }
        }) { IsBackground = true, Name = "Twinlane instance" };
        listener.Start();

        _ipcCts = new CancellationTokenSource();
        var pipeThread = new Thread(() => ControlPipeLoop(_ipcCts.Token))
        {
            IsBackground = true,
            Name = "Twinlane CLI",
        };
        pipeThread.Start();

        Thread.CurrentThread.Name ??= "interface";
        AppSettings.MigrateLegacyIfNeeded();
        Autostart.MigrateLegacyIfNeeded();
        Log.Start();
        Log.Info($"Twinlane {Updater.CurrentVersionString} démarré ({string.Join(' ', e.Args)}) ; Windows {Environment.OSVersion.Version} ; " +
                 $"{Environment.ProcessorCount} threads ; .NET {Environment.Version}");
        if (recovered) Log.Warn("Twinlane a été relancé après un arrêt inattendu pendant un direct");
        System.Threading.Tasks.Task.Run(Updater.CleanupOldVersion);

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Erreur non gérée (interface)", args.Exception);
            args.Handled = true;
            // Une erreur répétée (ex. à chaque rafraîchissement) ne doit pas empiler les fenêtres pendant un direct.
            if (_errorShowing || (DateTime.UtcNow - _lastErrorShown).TotalSeconds < 60) return;
            _errorShowing = true;
            try
            {
                System.Windows.MessageBox.Show(args.Exception.Message, Loc.T("Twinlane — erreur inattendue", "Twinlane — unexpected error"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            }
            finally { _errorShowing = false; _lastErrorShown = DateTime.UtcNow; }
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

        ApplicationThemeManager.Changed += OnWpfUiThemeChanged;
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        ApplyTheme(DetectWindowsTheme());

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
        _tray = new TrayIcon(
            ShowMainWindow,
            ToggleStream,
            role => Dispatcher.BeginInvoke(() => _window?.SetRole(role)),
            OpenSettingsFromTray,
            ExitApp);
        Engine.StateChanged += (state, _) =>
        {
            CrashGuard.Set(streaming: state != EngineState.Stopped);
            Dispatcher.BeginInvoke(() => _tray?.SetLive(state == EngineState.Live, Settings.Role));
        };

        // Après un plantage, Twinlane revient sans fenêtre : il ne doit pas passer devant le jeu.
        bool toTray = recovered || !updated && !restarted && cliCommand != "show"
            && (e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase)) || Settings.StartMinimized);
        if (updated) _window.ShowUpdatedNotice();
        if (!toTray) _window.Show();

        if (cliCommand is "start" or "toggle")
        {
            if (Settings.Role == PcRole.Game) _window.StartStream();
            else _window.SetStreamSharing(true);
        }
        else if (Settings.Role == PcRole.Game && (recovered || Settings.AutoStartStream))
        {
            _window.AutoStartStream();
        }
        _tray.SetLive(Settings.Role == PcRole.Stream ? Link.IsSharing : Engine.State == EngineState.Live, Settings.Role);
    }

    private static string? ParseCliCommand(string[] args)
    {
        foreach (var raw in args)
        {
            switch (raw.ToLowerInvariant())
            {
                case "--start": return "start";
                case "--stop": return "stop";
                case "--toggle": return "toggle";
                case "--show": return "show";
                case "--exit": return "exit";
            }
        }
        return null;
    }

    private static bool TrySendCliCommand(string command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", ControlPipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(1500);
            var bytes = Encoding.UTF8.GetBytes(command + "\n");
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch { return false; }
    }

    private void ControlPipeLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    ControlPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                server.WaitForConnectionAsync(ct).GetAwaiter().GetResult();
                using var reader = new StreamReader(server, Encoding.UTF8);
                var cmd = reader.ReadLine()?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(cmd))
                    Dispatcher.BeginInvoke(() => HandleCliCommand(cmd));
            }
            catch (OperationCanceledException) { return; }
            catch { Thread.Sleep(100); }
        }
    }

    private void HandleCliCommand(string cmd)
    {
        Log.Info($"Commande CLI reçue : --{cmd}");
        switch (cmd)
        {
            case "start":
                if (Settings.Role == PcRole.Game) _window?.StartStream();
                else _window?.SetStreamSharing(true);
                break;
            case "stop":
                if (Settings.Role == PcRole.Game) _window?.StopStream();
                else _window?.SetStreamSharing(false);
                break;
            case "toggle":
                _window?.ToggleMainAction();
                break;
            case "show":
                ShowMainWindow();
                break;
            case "exit":
                ExitApp();
                break;
        }
    }

    private void RenderUiPreviews(string outDir)
    {
        Directory.CreateDirectory(outDir);
        Settings = AppSettings.Load();
        Loc.Init("fr");
        Link = new LinkService();
        var win = new MainWindow
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            WindowBackdropType = WindowBackdropType.None,
        };
        win.Show();
        win.ForceOpaquePreviewBackground(true);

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

        foreach (var theme in new[] { ApplicationTheme.Dark, ApplicationTheme.Light })
        {
            string tag = theme == ApplicationTheme.Dark ? "dark" : "light";
            ApplyTheme(theme);
            win.Width = 880;
            win.Height = 580;

            win.SetRole(PcRole.Game);
            win.SetSettingsPage(false);
            Snap($"ui_{tag}_game.png");

            win.SetRole(PcRole.Stream);
            win.SetSettingsPage(false);
            Snap($"ui_{tag}_stream.png");

            win.SetSettingsPage(true);
            Snap($"ui_{tag}_stream_settings.png");

            win.SetRole(PcRole.Game);
            win.SetSettingsPage(true);
            Snap($"ui_{tag}_settings.png");
        }

        ApplyTheme(ApplicationTheme.Dark);
        win.Width = 880;
        win.Height = 580;
        win.SetRole(PcRole.Stream);
        win.SetSettingsPage(false);
        win.ShowError("Impossible de mettre à jour Twinlane Camera : ferme complètement Discord (y compris dans la barre des tâches) et OBS, puis réessaie.");
        Snap("ui_dark_stream_error.png");

        win.Width = 720;
        win.Height = 520;
        Snap("ui_dark_stream_min_error.png");

        win.SetRole(PcRole.Game);
        win.SetSettingsPage(false);
        Snap("ui_dark_game_min.png");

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

    private void OpenSettingsFromTray()
    {
        Dispatcher.BeginInvoke(() =>
        {
            ShowMainWindow();
            _window?.SetSettingsPage(true);
        });
    }

    private void ToggleStream() => _window?.ToggleMainAction();

    public void NotifyHiddenToTray() => _tray?.NotifyHidden();

    public void UpdateTray(bool active, PcRole role) => _tray?.SetLive(active, role);

    /// <summary>Relance Twinlane (changement de langue).</summary>
    public void Restart()
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        ExitApp();
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--restart") { UseShellExecute = false });
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        Log.Info("Fermeture de Twinlane");
        // Chaque étape est isolée : une erreur ne doit ni empêcher la fermeture, ni perdre les réglages.
        Step("réglages", Settings.Save);
        Step("thème", () =>
        {
            ApplicationThemeManager.Changed -= OnWpfUiThemeChanged;
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        });
        Step("fenêtre", () => _window?.PrepareExit());
        Step("direct", Engine.Stop);
        Step("lien audio", () => Link.Dispose());
        Step("NDI", NdiLib.Shutdown);
        Step("icône", () => { _tray?.Dispose(); _tray = null; });
        Step("commandes", () => { _ipcCts?.Cancel(); _ipcCts = null; _showEvent?.Dispose(); });
        Log.Flush();
        Step("instance", () => { _mutex?.ReleaseMutex(); _mutex?.Dispose(); _mutex = null; });
        Shutdown();
    }

    private bool _exiting;

    private static void Step(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Error($"Fermeture ({what})", ex); }
    }

    /// <summary>Arrêt ou fermeture de session Windows : OBS est prévenu tout de suite et les réglages sont enregistrés.</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        if (!_exiting && _window != null)
        {
            _exiting = true;
            Step("réglages", Settings.Save);
            Step("direct", Engine.Stop);
            Log.Flush();
        }
        base.OnExit(e);
    }
}
