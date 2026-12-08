using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FenixLink.Audio;
using FenixLink.Capture;
using FenixLink.Core;
using FenixLink.Direct;
using FenixLink.Util;
using Wpf.Ui.Controls;
using static FenixLink.Util.Loc;

namespace FenixLink;

public sealed record Choice(string Label, int Value) { public override string ToString() => Label; }

public partial class MainWindow : FluentWindow
{
    private readonly Choice[] Resolutions =
    {
        new("Native", 0),
        new("2160p", 2160),
        new("1440p", 1440),
        new("1080p", 1080),
        new("900p", 900),
        new("720p", 720),
    };

    private static string FpsUnit => T("i/s", "fps");

    private readonly Choice[] FpsChoices = new[] { 30, 60, 120, 144 }.Select(f => new Choice($"{f} {FpsUnit}", f)).ToArray();

    private readonly Choice[] CodecChoices =
    {
        new("H.264", (int)DirectVideoCodec.H264),
        new("HEVC", (int)DirectVideoCodec.Hevc),
        new("AV1 (RTX 4000+)", (int)DirectVideoCodec.Av1),
    };

    private readonly Choice[] BitrateChoices = new[] { 40, 60, 80, 120, 150 }.Select(b => new Choice($"{b} Mbps", b)).ToArray();

    private readonly AppSettings _s = App.Settings;
    private readonly StreamEngine _engine = App.Engine;
    private readonly LinkService _link = App.Link;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _updateTimer;
    private readonly Stopwatch _statClock = Stopwatch.StartNew();
    private readonly Process _process = Process.GetCurrentProcess();

    private List<DisplayInfo> _displays = new();
    private UpdateInfo? _update;
    private bool _loading = true;
    private bool _inSettings;
    private bool _exiting;
    private bool _closed;
    private bool _updating;
    private float _sysLevel, _micLevel, _returnLevel, _shareLevel, _micLinkLevel;
    private long _lastFrames;
    private TimeSpan _lastCpu;
    private double _lastStatTime;

    private bool IsStreamPc => _s.Role == PcRole.Stream;

    public MainWindow()
    {
        InitializeComponent();

        _s.Transport = TransportMode.Direct;
        _s.GamePriority = true;
        _s.ShowCursor = true;
        _s.CloseToTray = true;
        _s.ForwardMic = true;

        ResolutionCombo.ItemsSource = Resolutions;
        FpsCombo.ItemsSource = FpsChoices;
        CodecCombo.ItemsSource = CodecChoices;
        BitrateCombo.ItemsSource = BitrateChoices;
        LoadDisplays();
        LoadAudioDevices();
        ApplySettingsToUi();
        RefreshObsPluginStatus();
        UpdateUiState();
        _loading = false;

        _engine.StateChanged += (_, _) => Dispatcher.BeginInvoke(UpdateUiState);
        _uiTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += (_, _) => OnUiTick();
        IsVisibleChanged += (_, _) => UpdateUiTimer();
        StateChanged += (_, _) => UpdateUiTimer();
        UpdateUiTimer();

        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(6);
            if (_s.CheckUpdates) await CheckForUpdateAsync();
        };
        _updateTimer.Start();
    }

    // --- Navigation Principal / Réglages ---

    public void SetSettingsPage(bool open)
    {
        _inSettings = open;
        MainNavBar.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SettingsNavBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        MainView.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SettingsView.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        FooterBar.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => SetSettingsPage(true);
    private void CloseSettings_Click(object sender, RoutedEventArgs e) => SetSettingsPage(false);

    // --- Mises à jour ---

    private async System.Threading.Tasks.Task CheckForUpdateAsync()
    {
        if (_updating || !Updater.IsConfigured) return;
        try
        {
            var update = await Updater.CheckAsync();
            if (update == null) return;
            _update = update;
            ShowNotice(T($"FenixLink {update.Version} disponible", $"FenixLink {update.Version} available"),
                T("Mise à jour rapide avec redémarrage.", "Quick update with restart."), showUpdateButton: true);
        }
        catch { /* ignoré */ }
    }

    private void ShowNotice(string title, string text, bool showUpdateButton)
    {
        UpdateTitle.Text = title;
        UpdateText.Text = text;
        UpdateButtons.Visibility = showUpdateButton ? Visibility.Visible : Visibility.Collapsed;
        UpdateBar.Visibility = Visibility.Visible;
        if (!showUpdateButton)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            t.Tick += (_, _) => { t.Stop(); if (UpdateButtons.Visibility != Visibility.Visible) UpdateBar.Visibility = Visibility.Collapsed; };
            t.Start();
        }
    }

    public void ShowUpdatedNotice() =>
        ShowNotice(T($"FenixLink {Updater.CurrentVersion}", $"FenixLink {Updater.CurrentVersion}"),
            T("Mise à jour installée.", "Update installed."), showUpdateButton: false);

    private async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_update == null) return;
        if (_engine.IsRunning)
        {
            UpdateText.Text = T("Coupe le direct avant de mettre à jour.", "Stop the stream before updating.");
            return;
        }
        _updating = true;
        UpdateInstallButton.IsEnabled = false;
        var progress = new Progress<string>(m => UpdateText.Text = m);
        try { await Updater.DownloadAndApplyAsync(_update, progress, () => ((App)Application.Current).ExitApp()); }
        catch (Exception ex)
        {
            Log.Error("Mise à jour échouée", ex);
            UpdateText.Text = ex.Message;
            UpdateInstallButton.IsEnabled = true;
            _updating = false;
        }
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e) => UpdateBar.Visibility = Visibility.Collapsed;

    // --- Matériel ---

    private void LoadDisplays()
    {
        try { _displays = DisplayEnumerator.Enumerate(); }
        catch (Exception ex) { _displays = new List<DisplayInfo>(); ShowError(ex.Message); }

        DisplayCombo.ItemsSource = _displays;
        DisplayCombo.SelectedItem = _displays.FirstOrDefault(d => d.DeviceName == _s.DisplayDeviceName)
                                    ?? _displays.FirstOrDefault(d => d.IsPrimary)
                                    ?? _displays.FirstOrDefault();
    }

    private void LoadAudioDevices()
    {
        var outputs = AudioDevices.List(capture: false);
        SystemDeviceCombo.ItemsSource = outputs;
        SystemDeviceCombo.SelectedItem = outputs.FirstOrDefault(d => d.Id == _s.SystemAudioDeviceId) ?? outputs[0];

        var mics = AudioDevices.List(capture: true);
        MicDeviceCombo.ItemsSource = mics;
        MicDeviceCombo.SelectedItem = mics.FirstOrDefault(d => d.Id == _s.MicrophoneDeviceId) ?? mics[0];

        var heads = AudioDevices.List(capture: false);
        ReturnDeviceCombo.ItemsSource = heads;
        ReturnDeviceCombo.SelectedItem = heads.FirstOrDefault(d => d.Id == _s.ReturnDeviceId) ?? heads[0];

        var micOuts = AudioDevices.List(capture: false);
        micOuts[0] = new AudioDeviceInfo(AudioDevices.DefaultId, T("VB-CABLE (automatique)", "VB-CABLE (automatic)"));
        MicOutputCombo.ItemsSource = micOuts;
        MicOutputCombo.SelectedItem = micOuts.FirstOrDefault(d => d.Id == _s.MicOutputDeviceId) ?? micOuts[0];
    }

    private void ApplySettingsToUi()
    {
        ResolutionCombo.SelectedItem = Resolutions.FirstOrDefault(r => r.Value == _s.TargetHeight) ?? Resolutions[3];
        FpsCombo.SelectedItem = FpsChoices.FirstOrDefault(f => f.Value == _s.Fps) ?? FpsChoices[1];
        CodecCombo.SelectedItem = CodecChoices.FirstOrDefault(c => c.Value == (int)_s.DirectCodec) ?? CodecChoices[0];
        BitrateCombo.SelectedItem = BitrateChoices.FirstOrDefault(b => b.Value == _s.DirectBitrateMbps) ?? BitrateChoices[2];

        SystemAudioSwitch.IsChecked = _s.SystemAudio;
        SystemVolume.Value = _s.SystemVolume;
        MicSwitch.IsChecked = _s.Microphone;
        MicVolume.Value = _s.MicrophoneVolume;
        ReturnSwitch.IsChecked = _s.ReturnAudio;
        ReturnVolume.Value = _s.ReturnVolume;
        ShareVolume.Value = _s.ShareVolume;
        MicLinkVolume.Value = _s.MicLinkVolume;
        MicLinkSwitch.IsChecked = _s.ReceiveMic;

        AutostartSwitch.IsChecked = Autostart.IsEnabled;
        AutoStreamSwitch.IsChecked = _s.AutoStartStream;
        AppVersionRun.Text = $"FenixLink {Updater.CurrentVersion} · Direct GPU";
        UpdateVolumeTexts();
        UpdateAudioRowOpacities();
    }

    private void UpdateAudioRowOpacities()
    {
        SystemAudioRow.Opacity = _s.SystemAudio ? 1.0 : 0.42;
        MicAudioRow.Opacity = _s.Microphone ? 1.0 : 0.42;
        ReturnAudioRow.Opacity = _s.ReturnAudio ? 1.0 : 0.42;
        MicLinkRow.Opacity = _s.ReceiveMic ? 1.0 : 0.42;
    }

    // --- Plugin OBS ---

    private void RefreshObsPluginStatus()
    {
        var state = ObsPluginInstaller.GetState();
        switch (state)
        {
            case ObsPluginState.Installed:
                ObsPluginInstallButton.Content = T("Installé", "Installed");
                ObsPluginInstallButton.Appearance = ControlAppearance.Secondary;
                ObsPluginInstallButton.Foreground = (Brush)FindResource("LiveGreen");
                ObsPluginStatus.Text = T("Source « FenixLink (Direct GPU) » prête", "“FenixLink (Direct GPU)” ready in OBS");
                break;
            case ObsPluginState.Outdated:
                ObsPluginInstallButton.Content = T("Mettre à jour", "Update");
                ObsPluginInstallButton.Appearance = ControlAppearance.Primary;
                ObsPluginInstallButton.Foreground = (Brush)FindResource("WindowBg");
                ObsPluginStatus.Text = T("Mise à jour disponible", "Update available");
                break;
            case ObsPluginState.NotInstalled:
                ObsPluginInstallButton.Content = T("Installer", "Install");
                ObsPluginInstallButton.Appearance = ControlAppearance.Primary;
                ObsPluginInstallButton.Foreground = (Brush)FindResource("WindowBg");
                ObsPluginStatus.Text = T("Source directe (~3 ms) pour OBS", "Direct ~3 ms source for OBS");
                break;
            default:
                ObsPluginInstallButton.IsEnabled = false;
                ObsPluginStatus.Text = T("Absent de cette build", "Not bundled");
                break;
        }
    }

    private async void ObsPluginInstall_Click(object sender, RoutedEventArgs e)
    {
        ObsPluginInstallButton.IsEnabled = false;
        InstallPluginMoreButton.IsEnabled = false;
        ObsPluginStatus.Text = T("Installation…", "Installing…");
        try
        {
            await ObsPluginInstaller.InstallAsync();
            RefreshObsPluginStatus();
            var msg = ObsPluginInstaller.IsObsRunning()
                ? T("Installé. Redémarre OBS puis ajoute « FenixLink (Direct GPU) ».", "Installed. Restart OBS then add “FenixLink (Direct GPU)”.")
                : T("Installé. Ajoute « FenixLink (Direct GPU) » dans OBS.", "Installed. Add “FenixLink (Direct GPU)” in OBS.");
            ObsPluginStatus.Text = msg;
            if (!IsStreamPc || _inSettings)
            {
                SetSettingsPage(false);
                ShowNotice(T("Plugin OBS installé", "OBS plugin installed"), msg, showUpdateButton: false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Installation du plugin OBS échouée", ex);
            SetSettingsPage(false);
            ShowError(ex.Message);
            RefreshObsPluginStatus();
        }
        finally
        {
            ObsPluginInstallButton.IsEnabled = true;
            InstallPluginMoreButton.IsEnabled = true;
        }
    }

    // --- Rôle & Direct ---

    private void RoleGame_Click(object sender, RoutedEventArgs e) => SetRole(PcRole.Game);
    private void RoleStream_Click(object sender, RoutedEventArgs e) => SetRole(PcRole.Stream);

    public void SetRole(PcRole role)
    {
        if (role == _s.Role) return;
        if (role == PcRole.Stream && _engine.IsRunning) StopStream();
        _s.Role = role;
        _s.Save();
        StreamEngine.ApplyProcessPriority(role == PcRole.Game);
        HideError();
        ApplyLink();
        UpdateUiState();
    }

    public void StartStream()
    {
        if (_engine.IsRunning) return;
        HideError();
        if (DisplayCombo.SelectedItem is not DisplayInfo display)
        {
            ShowError(T("Aucun écran sélectionné.", "No display selected."));
            return;
        }
        try
        {
            _s.Transport = TransportMode.Direct;
            _s.Save();
            _engine.Start(_s, display);
            _lastFrames = 0;
        }
        catch (Exception ex)
        {
            _engine.Stop();
            ShowError(ex.Message);
        }
        UpdateUiState();
    }

    public void StopStream()
    {
        _engine.Stop();
        UpdateUiState();
    }

    private void StartButton_Click(object sender, RoutedEventArgs e) => ToggleMainAction();

    public void ToggleMainAction()
    {
        if (IsStreamPc)
        {
            _s.ShareAudio = !_link.IsSharing;
            _s.Save();
            ApplyLink();
            UpdateUiState();
        }
        else if (_engine.IsRunning) StopStream();
        else StartStream();
    }

    private void ApplyLink()
    {
        try { _link.Apply(_s); }
        catch (Exception ex) { ShowError(ex.Message); }
        ((App)Application.Current).UpdateTray(IsStreamPc ? _link.IsSharing : _engine.State == EngineState.Live, _s.Role);
    }

    // --- État de l'interface ---

    private void UpdateUiState()
    {
        bool stream = IsStreamPc;
        RoleGameButton.Appearance = stream ? ControlAppearance.Transparent : ControlAppearance.Secondary;
        RoleStreamButton.Appearance = stream ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        RoleGameButton.Background = (Brush)FindResource(stream ? "SurfaceBg" : "SurfaceElevated");
        RoleStreamButton.Background = (Brush)FindResource(stream ? "SurfaceElevated" : "SurfaceBg");
        RoleGameButton.Foreground = (Brush)FindResource(stream ? "MutedText" : "ChalkText");
        RoleStreamButton.Foreground = (Brush)FindResource(stream ? "ChalkText" : "MutedText");

        StreamPanel.Visibility = StreamAudioSettings.Visibility = stream ? Visibility.Visible : Visibility.Collapsed;
        GamePanel.Visibility = GameAudioSettings.Visibility = SettingsEncodeCard.Visibility = AutoStreamRow.Visibility =
            stream ? Visibility.Collapsed : Visibility.Visible;
        InstallPluginMoreButton.Visibility = stream ? Visibility.Collapsed : Visibility.Visible;

        if (stream)
        {
            UpdateStreamPcState();
            return;
        }

        bool running = _engine.IsRunning;
        bool live = _engine.State == EngineState.Live;
        DisplayCombo.IsEnabled = ResolutionCombo.IsEnabled = FpsCombo.IsEnabled = !running;
        CodecCombo.IsEnabled = BitrateCombo.IsEnabled = !running;

        StartLabel.Text = running ? T("Couper le direct", "Stop") : T("Passer en direct", "Go live");
        StartIcon.Symbol = running ? SymbolRegular.Stop20 : SymbolRegular.Play20;
        StartButton.Appearance = running ? ControlAppearance.Secondary : ControlAppearance.Primary;
        StartButton.Foreground = (Brush)FindResource(running ? "ChalkText" : "WindowBg");

        var (text, dot) = _engine.State switch
        {
            EngineState.Live => (T("En direct", "Live"), Rgb(0x3D, 0xDC, 0x84)),
            EngineState.Starting => (T("Démarrage…", "Starting…"), Rgb(0xFF, 0xB0, 0x40)),
            EngineState.Recovering => (T("Reconnexion…", "Reconnecting…"), Rgb(0xFF, 0xB0, 0x40)),
            EngineState.Error => (T("Erreur", "Error"), Rgb(0xFF, 0x5E, 0x6C)),
            _ => (T("Hors ligne", "Offline"), Rgb(0x60, 0x5E, 0x6B)),
        };
        StatusText.Text = text;
        StatusDot.Fill = new SolidColorBrush(dot);
        StatusHalo.Visibility = live ? Visibility.Visible : Visibility.Collapsed;

        if (_engine.State == EngineState.Error && _engine.StatusMessage != null) ShowError(_engine.StatusMessage);
        else if (live) HideError();

        if (!running)
        {
            StatsSubtitle.Text = T("Prêt à diffuser vers OBS", "Ready to stream to OBS");
            ModeBadgeText.Text = $"{_s.DirectCodec} · {_s.DirectBitrateMbps}M";
            ModeBadge.Background = (Brush)FindResource("SurfaceElevated");
            ModeBadgeText.Foreground = (Brush)FindResource("MutedText");
            MetricFps.Text = MetricRes.Text = MetricEncode.Text = MetricCpu.Text = "–";
            FooterHint.Text = $"Direct GPU · {_s.DirectCodec} {_s.DirectBitrateMbps} Mbps · UDP {_s.DirectPort}";
        }
        else
        {
            int rx = _engine.Connections;
            StatsSubtitle.Text = rx > 0
                ? T($"Diffusé vers {rx} OBS · {_engine.EncoderName ?? "GPU"}", $"Streaming to {rx} OBS · {_engine.EncoderName ?? "GPU"}")
                : T("En attente de la source OBS…", "Waiting for OBS source…");
            ModeBadgeText.Text = rx > 0 ? $"{rx} OBS" : T("Veille", "Idle");
            ModeBadge.Background = (Brush)FindResource(rx > 0 ? "LiveGreenSoft" : "SurfaceElevated");
            ModeBadgeText.Foreground = (Brush)FindResource(rx > 0 ? "LiveGreen" : "MutedText");
            FooterHint.Text = $"{_engine.EncoderName ?? "Direct GPU"} · UDP {_s.DirectPort}";
        }
    }

    private void UpdateStreamPcState()
    {
        bool sharing = _link.IsSharing;
        bool connected = _link.ShareConnected;
        StatusText.Text = !sharing ? T("En pause", "Paused") : connected ? T("Connecté", "Connected") : T("En attente", "Waiting");
        StatusDot.Fill = new SolidColorBrush(!sharing ? Rgb(0x60, 0x5E, 0x6B)
            : connected ? Rgb(0x3D, 0xDC, 0x84) : Rgb(0xFF, 0xB0, 0x40));
        StatusHalo.Visibility = sharing && connected ? Visibility.Visible : Visibility.Collapsed;

        StatsSubtitle.Text = _link.ShareStatus;
        ModeBadgeText.Text = connected ? T("Actif", "Active") : T("Audio LAN", "LAN Audio");
        ModeBadge.Background = (Brush)FindResource(connected ? "LiveGreenSoft" : "SurfaceElevated");
        ModeBadgeText.Foreground = (Brush)FindResource(connected ? "LiveGreen" : "MutedText");
        FooterHint.Text = T("Dans OBS : Sources → + → FenixLink (Direct GPU)", "In OBS: Sources → + → FenixLink (Direct GPU)");

        MicLinkStatusText.Text = _link.MicReceiveStatus;
        VbCableBar.Visibility = _link.VbCableMissing ? Visibility.Visible : Visibility.Collapsed;

        StartLabel.Text = sharing ? T("Mettre en pause", "Pause") : T("Partager le son", "Share audio");
        StartIcon.Symbol = sharing ? SymbolRegular.Pause20 : SymbolRegular.Play20;
        StartButton.Appearance = sharing ? ControlAppearance.Secondary : ControlAppearance.Primary;
        StartButton.Foreground = (Brush)FindResource(sharing ? "ChalkText" : "WindowBg");
    }

    private void UpdateUiTimer()
    {
        bool on = IsVisible && WindowState != WindowState.Minimized && !_exiting;
        if (on == _uiTimer.IsEnabled) return;
        if (on)
        {
            _lastStatTime = _statClock.Elapsed.TotalSeconds;
            _process.Refresh();
            _lastCpu = _process.TotalProcessorTime;
            _lastFrames = _engine.FramesSent;
            _uiTimer.Start();
        }
        else _uiTimer.Stop();
    }

    private void OnUiTick()
    {
        if (!IsVisible) return;

        _sysLevel = Smooth(_sysLevel, _engine.IsRunning ? _engine.SystemPeak : 0);
        _micLevel = Smooth(_micLevel, _engine.IsRunning ? _engine.MicPeak : 0);
        SystemMeter.Width = SystemMeterTrack.ActualWidth * _sysLevel;
        MicMeter.Width = MicMeterTrack.ActualWidth * _micLevel;
        _returnLevel = Smooth(_returnLevel, _link.ReturnPeak);
        _shareLevel = Smooth(_shareLevel, _link.SharePeak);
        _micLinkLevel = Smooth(_micLinkLevel, _link.MicLinkPeak);
        ReturnMeter.Width = ReturnMeterTrack.ActualWidth * _returnLevel;
        ShareMeter.Width = ShareMeterTrack.ActualWidth * _shareLevel;
        MicLinkMeter.Width = MicLinkMeterTrack.ActualWidth * _micLinkLevel;

        double t = _statClock.Elapsed.TotalSeconds;
        if (t - _lastStatTime < 0.5) return;
        double dt = t - _lastStatTime;
        _lastStatTime = t;

        if (IsStreamPc)
        {
            UpdateStreamPcState();
            return;
        }

        ReturnStatusText.Text = _link.ReturnStatus ?? "";

        _process.Refresh();
        var cpu = _process.TotalProcessorTime;
        double cpuPct = (cpu - _lastCpu).TotalSeconds / dt / Environment.ProcessorCount * 100;
        _lastCpu = cpu;

        if (!_engine.IsRunning) return;

        long frames = _engine.FramesSent;
        double fps = (frames - _lastFrames) / dt;
        _lastFrames = frames;

        MetricFps.Text = _engine.State == EngineState.Live ? fps.ToString("0") : "0";
        MetricRes.Text = _engine.OutputHeight > 0 ? $"{_engine.OutputHeight}p" : "–";
        MetricEncode.Text = _engine.AvgEncodeMs > 0 ? $"{_engine.AvgEncodeMs:0.0}ms" : "–";
        MetricCpu.Text = $"{cpuPct:0.0}%";

        int rx = _engine.Connections;
        StatsSubtitle.Text = rx > 0
            ? T($"Diffusé vers {rx} OBS · {_engine.EncoderName ?? "GPU"}", $"Streaming to {rx} OBS · {_engine.EncoderName ?? "GPU"}")
            : T("En attente de la source OBS…", "Waiting for OBS source…");
        ModeBadgeText.Text = rx > 0 ? $"{rx} OBS" : T("Veille", "Idle");
        ModeBadge.Background = (Brush)FindResource(rx > 0 ? "LiveGreenSoft" : "SurfaceElevated");
        ModeBadgeText.Foreground = (Brush)FindResource(rx > 0 ? "LiveGreen" : "MutedText");

        var audioErr = _engine.AudioError;
        if (audioErr != null && !ErrorBar.IsOpen) ShowError(audioErr);
    }

    private static string Pct(double v) => $"{v * 100:0}%";
    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private static float Smooth(float current, float peak)
    {
        float target = peak <= 0.000_001f ? 0 : Math.Clamp((20f * MathF.Log10(peak) + 60f) / 60f, 0f, 1f);
        return target > current ? target : Math.Max(0, current - 0.03f);
    }

    // --- Réglages ---

    private void Video_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (DisplayCombo.SelectedItem is DisplayInfo d) _s.DisplayDeviceName = d.DeviceName;
        if (ResolutionCombo.SelectedItem is Choice r) _s.TargetHeight = r.Value;
        if (FpsCombo.SelectedItem is Choice f) _s.Fps = f.Value;
        _s.Save();
    }

    private void Direct_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (CodecCombo.SelectedItem is Choice c) _s.DirectCodec = (DirectVideoCodec)c.Value;
        if (BitrateCombo.SelectedItem is Choice b) _s.DirectBitrateMbps = b.Value;
        _s.Save();
        UpdateUiState();
    }

    private void Audio_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.SystemAudio = SystemAudioSwitch.IsChecked == true;
        _s.Microphone = MicSwitch.IsChecked == true;
        _s.Save();
        UpdateAudioRowOpacities();
        ApplyAudioLive();
    }

    private void AudioDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (SystemDeviceCombo.SelectedItem is AudioDeviceInfo sd) _s.SystemAudioDeviceId = sd.Id;
        if (MicDeviceCombo.SelectedItem is AudioDeviceInfo md) _s.MicrophoneDeviceId = md.Id;
        _s.Save();
        ApplyAudioLive();
    }

    private void ApplyAudioLive()
    {
        if (!_engine.IsRunning) return;
        try { _engine.ConfigureAudio(_s); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SystemVolumeText == null || MicVolumeText == null) return;
        UpdateVolumeTexts();
        if (_loading) return;
        _s.SystemVolume = Math.Round(SystemVolume.Value, 2);
        _s.MicrophoneVolume = Math.Round(MicVolume.Value, 2);
        _engine.SetVolumes(_s.SystemVolume, _s.MicrophoneVolume);
        _s.Save();
    }

    private void LinkVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ReturnVolumeText == null || ShareVolumeText == null || MicLinkVolumeText == null) return;
        UpdateVolumeTexts();
        if (_loading) return;
        _s.ReturnVolume = Math.Round(ReturnVolume.Value, 2);
        _s.ShareVolume = Math.Round(ShareVolume.Value, 2);
        _s.MicLinkVolume = Math.Round(MicLinkVolume.Value, 2);
        _link.SetVolumes(_s.ReturnVolume, _s.ShareVolume, _s.MicLinkVolume);
        _s.Save();
    }

    private void UpdateVolumeTexts()
    {
        SystemVolumeText.Text = Pct(SystemVolume.Value);
        MicVolumeText.Text = Pct(MicVolume.Value);
        if (ReturnVolumeText != null) ReturnVolumeText.Text = Pct(ReturnVolume.Value);
        if (ShareVolumeText != null) ShareVolumeText.Text = Pct(ShareVolume.Value);
        if (MicLinkVolumeText != null) MicLinkVolumeText.Text = Pct(MicLinkVolume.Value);
    }

    private void Return_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.ReturnAudio = ReturnSwitch.IsChecked == true;
        _s.Save();
        UpdateAudioRowOpacities();
        ApplyLink();
    }

    private void ReturnDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ReturnDeviceCombo.SelectedItem is AudioDeviceInfo d) _s.ReturnDeviceId = d.Id;
        _s.Save();
        ApplyLink();
    }

    private void MicLink_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.ReceiveMic = MicLinkSwitch.IsChecked == true;
        _s.Save();
        UpdateAudioRowOpacities();
        ApplyLink();
        UpdateStreamPcState();
    }

    private void MicOutput_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (MicOutputCombo.SelectedItem is AudioDeviceInfo d) _s.MicOutputDeviceId = d.Id;
        _s.Save();
        ApplyLink();
        if (IsStreamPc) UpdateStreamPcState();
    }

    private async void VbCableInstall_Click(object sender, RoutedEventArgs e)
    {
        VbCableInstallButton.IsEnabled = false;
        var progress = new Progress<string>(m => VbCableProgress.Text = m);
        try
        {
            var result = await VbCableInstaller.InstallAsync(progress);
            await System.Threading.Tasks.Task.Run(() => _link.RecheckMicOutput());
            VbCableProgress.Text = result switch
            {
                VbCableInstaller.Result.Installed => T("Installé. Dans Discord : micro « CABLE Output ».", "Installed. In Discord: mic “CABLE Output”."),
                VbCableInstaller.Result.InstallerOpened => T("Termine dans la fenêtre VB-CABLE.", "Finish in the VB-CABLE window."),
                _ => T("Annulé.", "Cancelled."),
            };
        }
        catch (Exception ex) { Log.Error("VB-CABLE", ex); VbCableProgress.Text = ex.Message; }
        finally { VbCableInstallButton.IsEnabled = true; UpdateStreamPcState(); }
    }

    private void Options_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try { Autostart.Set(AutostartSwitch.IsChecked == true); }
        catch (Exception ex) { ShowError(ex.Message); }
        _s.AutoStartStream = AutoStreamSwitch.IsChecked == true;
        _s.Save();
    }

    private void Identify_Click(object sender, RoutedEventArgs e)
    {
        if (DisplayCombo.SelectedItem is DisplayInfo d) IdentifyOverlay.Flash(d);
    }

    private void RefreshDisplays_Click(object sender, RoutedEventArgs e)
    {
        _loading = true;
        LoadDisplays();
        LoadAudioDevices();
        _loading = false;
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Log.Folder);
            var file = Log.CurrentFile;
            Process.Start(new ProcessStartInfo("explorer.exe", System.IO.File.Exists(file) ? $"/select,\"{file}\"" : $"\"{Log.Folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    // --- Fenêtre ---

    private void ShowError(string message)
    {
        Log.Warn("Affiché à l'utilisateur : " + message);
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }

    private void HideError() => ErrorBar.IsOpen = false;

    public void PrepareExit()
    {
        _exiting = true;
        _uiTimer.Stop();
        _updateTimer.Stop();
        if (!_closed) Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            Hide();
            ((App)Application.Current).NotifyHiddenToTray();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
    }
}
