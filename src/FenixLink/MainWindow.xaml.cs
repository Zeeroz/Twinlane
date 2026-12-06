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
using FenixLink.Ndi;
using FenixLink.Util;
using Wpf.Ui.Controls;

namespace FenixLink;

public sealed record Choice(string Label, int Value);

public partial class MainWindow : FluentWindow
{
    private static readonly Choice[] Resolutions =
    {
        new("Native", 0),
        new("2160p", 2160),
        new("1440p", 1440),
        new("1080p", 1080),
        new("900p", 900),
        new("720p", 720),
    };

    private static readonly Choice[] FpsChoices =
    {
        new("30 i/s", 30),
        new("50 i/s", 50),
        new("60 i/s", 60),
        new("120 i/s", 120),
        new("144 i/s", 144),
    };

    private readonly AppSettings _s = App.Settings;
    private readonly StreamEngine _engine = App.Engine;
    private readonly LinkService _link = App.Link;
    private readonly DispatcherTimer _uiTimer;
    private bool _loading = true;
    private bool _exiting;
    private List<DisplayInfo> _displays = new();

    private float _sysLevel, _micLevel, _returnLevel, _shareLevel, _micLinkLevel;
    private bool IsStreamPc => _s.Role == PcRole.Stream;
    private long _lastFrames;
    private TimeSpan _lastCpu;
    private readonly Stopwatch _statClock = Stopwatch.StartNew();
    private double _lastStatTime;
    private readonly Process _process = Process.GetCurrentProcess();

    public MainWindow()
    {
        InitializeComponent();

        ResolutionCombo.ItemsSource = Resolutions;
        FpsCombo.ItemsSource = FpsChoices;
        LoadDisplays();
        LoadAudioDevices();
        ApplySettingsToUi();
        RefreshNdiStatus();
        UpdateUiState();
        _loading = false;

        _engine.StateChanged += (_, _) => Dispatcher.BeginInvoke(UpdateUiState);
        _uiTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += (_, _) => OnUiTick();
        // Rien ne tourne pour l'interface quand la fenêtre est cachée ou réduite (en jeu, typiquement).
        IsVisibleChanged += (_, _) => UpdateUiTimer();
        StateChanged += (_, _) => UpdateUiTimer();
        UpdateUiTimer();

        // Mises à jour : première vérification 15 s après le lancement, puis toutes les 6 h.
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(6);
            if (_s.CheckUpdates) await CheckForUpdateAsync(manual: false);
        };
        _updateTimer.Start();
    }

    private readonly DispatcherTimer _updateTimer;
    private UpdateInfo? _update;
    private bool _updating;

    private async System.Threading.Tasks.Task CheckForUpdateAsync(bool manual)
    {
        if (_updating) return;
        if (!Updater.IsConfigured)
        {
            if (manual) ShowUpdateMessage("Mises à jour", "Le dépôt GitHub de FenixLink n'est pas encore configuré dans cette version.", showButtons: false);
            return;
        }
        try
        {
            var update = await Updater.CheckAsync();
            if (update != null)
            {
                _update = update;
                Log.Info($"Mise à jour disponible : {update.Tag}");
                ShowUpdateMessage($"FenixLink {update.Version} est disponible",
                    $"Tu as la version {Updater.CurrentVersion}. La mise à jour prend quelques secondes et relance FenixLink.", showButtons: true);
            }
            else if (manual) ShowUpdateMessage("FenixLink est à jour", $"Version {Updater.CurrentVersion}.", showButtons: false);
        }
        catch (Exception ex)
        {
            Log.Warn("Vérification des mises à jour impossible : " + ex.Message);
            if (manual) ShowUpdateMessage("Vérification impossible", ex.Message, showButtons: false);
        }
    }

    private void ShowUpdateMessage(string title, string text, bool showButtons)
    {
        UpdateTitle.Text = title;
        UpdateText.Text = text;
        UpdateButtons.Visibility = showButtons ? Visibility.Visible : Visibility.Collapsed;
        UpdateBar.Visibility = Visibility.Visible;
        if (!showButtons)
        {
            // Message d'information : disparaît tout seul.
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            t.Tick += (_, _) => { t.Stop(); if (UpdateButtons.Visibility != Visibility.Visible) UpdateBar.Visibility = Visibility.Collapsed; };
            t.Start();
        }
    }

    /// <summary>Premier lancement après une mise à jour.</summary>
    public void ShowUpdatedNotice() =>
        ShowUpdateMessage($"FenixLink est passé en version {Updater.CurrentVersion}", "La mise à jour s'est bien installée.", showButtons: false);

    private async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_update == null) return;
        if (_engine.IsRunning)
        {
            UpdateText.Text = "Coupe le direct avant de mettre à jour : FenixLink doit redémarrer.";
            return;
        }
        _updating = true;
        UpdateInstallButton.IsEnabled = false;
        var progress = new Progress<string>(m => UpdateText.Text = m);
        try
        {
            await Updater.DownloadAndApplyAsync(_update, progress, () => ((App)Application.Current).ExitApp());
        }
        catch (Exception ex)
        {
            Log.Error("Mise à jour échouée", ex);
            UpdateText.Text = "Échec de la mise à jour : " + ex.Message;
            UpdateInstallButton.IsEnabled = true;
            _updating = false;
        }
    }

    private void UpdateNotes_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_update?.PageUrl)) return;
        try { Process.Start(new ProcessStartInfo(_update.PageUrl) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e) => UpdateBar.Visibility = Visibility.Collapsed;

    private async void CheckNow_Click(object sender, RoutedEventArgs e)
    {
        CheckNowButton.IsEnabled = false;
        try { await CheckForUpdateAsync(manual: true); }
        finally { CheckNowButton.IsEnabled = true; }
    }

    private void CheckUpdates_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.CheckUpdates = CheckUpdatesSwitch.IsChecked == true;
        _s.Save();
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

    private void UpdateUiTimer()
    {
        bool on = IsVisible && WindowState != WindowState.Minimized && !_exiting;
        if (on == _uiTimer.IsEnabled) return;
        if (on) { _lastStatTime = _statClock.Elapsed.TotalSeconds; _process.Refresh(); _lastCpu = _process.TotalProcessorTime; _lastFrames = _engine.FramesSent; _uiTimer.Start(); }
        else _uiTimer.Stop();
    }

    // Initialisation

    private void LoadDisplays()
    {
        try { _displays = DisplayEnumerator.Enumerate(); }
        catch (Exception ex) { _displays = new List<DisplayInfo>(); ShowError("Impossible de lister les écrans : " + ex.Message); }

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
        micOuts[0] = new AudioDeviceInfo(AudioDevices.DefaultId, "VB-CABLE (CABLE Input), détecté automatiquement");
        MicOutputCombo.ItemsSource = micOuts;
        MicOutputCombo.SelectedItem = micOuts.FirstOrDefault(d => d.Id == _s.MicOutputDeviceId) ?? micOuts[0];
    }

    private void ApplySettingsToUi()
    {
        ResolutionCombo.SelectedItem = Resolutions.FirstOrDefault(r => r.Value == _s.TargetHeight) ?? Resolutions[3];
        FpsCombo.SelectedItem = FpsChoices.FirstOrDefault(f => f.Value == _s.Fps) ?? FpsChoices[2];
        CursorSwitch.IsChecked = _s.ShowCursor;

        SystemAudioSwitch.IsChecked = _s.SystemAudio;
        SystemVolume.Value = _s.SystemVolume;
        MicSwitch.IsChecked = _s.Microphone;
        MicVolume.Value = _s.MicrophoneVolume;
        ReturnSwitch.IsChecked = _s.ReturnAudio;
        ReturnVolume.Value = _s.ReturnVolume;
        ShareVolume.Value = _s.ShareVolume;
        MicLinkVolume.Value = _s.MicLinkVolume;
        MicLinkSwitch.IsChecked = _s.ReceiveMic;
        ForwardMicSwitch.IsChecked = _s.ForwardMic;
        GamePrioritySwitch.IsChecked = _s.GamePriority;
        CheckUpdatesSwitch.IsChecked = _s.CheckUpdates;
        AppVersionRun.Text = $"FenixLink {Updater.CurrentVersion}" + (Updater.IsConfigured ? $" · github.com/{Updater.Repository}" : "");
        SeparateMicSwitch.IsChecked = _s.SeparateMicSource;
        RoleCombo.SelectedIndex = IsStreamPc ? 1 : 0;

        SourceNameBox.Text = _s.SourceName;
        UpdateSourceHint();

        AutostartSwitch.IsChecked = Autostart.IsEnabled;
        AutoStreamSwitch.IsChecked = _s.AutoStartStream;
        StartMinimizedSwitch.IsChecked = _s.StartMinimized;
        CloseToTraySwitch.IsChecked = _s.CloseToTray;
        UpdateVolumeTexts();
    }

    private void RefreshNdiStatus()
    {
        bool ok = NdiLib.TryInitialize();
        NdiBar.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        NdiVersionRun.Text = ok
            ? $"{NdiLib.Version}. NDI® est une marque déposée de Vizrt NDI AB."
            : "NDI® est une marque déposée de Vizrt NDI AB.";
    }

    // Flux

    public void StartStream()
    {
        if (_engine.IsRunning) return;
        HideError();
        if (!NdiLib.TryInitialize())
        {
            RefreshNdiStatus();
            ShowError("Installe d'abord le NDI Runtime, puis clique sur Vérifier.");
            return;
        }
        if (DisplayCombo.SelectedItem is not DisplayInfo display)
        {
            ShowError("Aucun écran sélectionné.");
            return;
        }

        try
        {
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

    /// <summary>Le gros bouton (et le menu de la zone de notification) : direct sur le PC de jeu, partage sur le PC de stream.</summary>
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
        catch (Exception ex) { ShowError("Lien audio : " + ex.Message); }
        ((App)Application.Current).UpdateTray(IsStreamPc ? _link.IsSharing : _engine.State == EngineState.Live, _s.Role);
    }

    private void UpdateUiState()
    {
        StreamPanel.Visibility = IsStreamPc ? Visibility.Visible : Visibility.Collapsed;
        GamePanel.Visibility = GameMore.Visibility = IsStreamPc ? Visibility.Collapsed : Visibility.Visible;
        StreamMore.Visibility = IsStreamPc ? Visibility.Visible : Visibility.Collapsed;
        if (IsStreamPc)
        {
            UpdateStreamPcState();
            return;
        }

        bool running = _engine.IsRunning;
        SeparateMicSwitch.IsEnabled = !running;
        GamePrioritySwitch.IsEnabled = !running;
        DisplayCombo.IsEnabled = ResolutionCombo.IsEnabled = FpsCombo.IsEnabled = CursorSwitch.IsEnabled = !running;
        IdentifyButton.IsEnabled = true;
        RefreshDisplaysButton.IsEnabled = !running;
        SourceNameBox.IsEnabled = !running;
        VideoLockedHint.Visibility = running ? Visibility.Visible : Visibility.Collapsed;

        StartLabel.Text = running ? "Couper le direct" : "Passer en direct";
        StartButton.Appearance = running ? ControlAppearance.Secondary : ControlAppearance.Primary;
        StartButton.Foreground = (Brush)FindResource(running ? "ChalkText" : "WindowBg");

        // Point de couleur : vert = direct, ambre = transition, rouge = erreur, gris = repos.
        var (text, dot) = _engine.State switch
        {
            EngineState.Live => ("En direct", Rgb(0x3D, 0xDC, 0x84)),
            EngineState.Starting => ("Démarrage…", Rgb(0xFF, 0xB0, 0x40)),
            EngineState.Recovering => ("Reconnexion…", Rgb(0xFF, 0xB0, 0x40)),
            EngineState.Error => ("Erreur", Rgb(0xFF, 0x5E, 0x6C)),
            _ => ("Hors ligne", Rgb(0x5E, 0x5C, 0x66)),
        };
        StatusText.Text = text;
        StatusDot.Fill = new SolidColorBrush(dot);

        if (_engine.State == EngineState.Error && _engine.StatusMessage != null) ShowError(_engine.StatusMessage);
        else if (_engine.State == EngineState.Live) HideError();

        if (running)
        {
            SourceLine.Visibility = Visibility.Visible;
            SourceLine.Text = _engine.SourceFullName ?? "";
            SourceLine.ToolTip = _engine.GpuName;
            if (_engine.State == EngineState.Recovering && _engine.StatusMessage != null)
                SourceLine.Text = _engine.StatusMessage;
        }
        else
        {
            SourceLine.Visibility = Visibility.Collapsed;
            StatsLine.Text = "Prêt à émettre";
            StatsLine.ToolTip = null;
        }
    }

    private void UpdateStreamPcState()
    {
        bool sharing = _link.IsSharing;
        bool connected = _link.ShareConnected;
        StatusText.Text = !sharing ? "Partage en pause" : connected ? "Son partagé" : "En attente";
        StatusDot.Fill = new SolidColorBrush(!sharing ? Rgb(0x5E, 0x5C, 0x66)
            : connected ? Rgb(0x3D, 0xDC, 0x84) : Rgb(0xFF, 0xB0, 0x40));
        StatsLine.Text = _link.ShareStatus;
        StatsLine.ToolTip = null;
        SourceLine.Visibility = Visibility.Collapsed;
        ObsHint.Text = !sharing ? ""
            : _link.ShareExcludesObs ? "OBS est exclu : le son du jeu ne revient pas dans le casque."
            : "Si OBS tourne sur ce PC, son son est exclu automatiquement pour éviter l'écho.";
        MicLinkStatusText.Text = _link.MicReceiveStatus;
        VbCableBar.Visibility = _link.VbCableMissing ? Visibility.Visible : Visibility.Collapsed;

        StartLabel.Text = sharing ? "Mettre le partage en pause" : "Partager le son";
        StartButton.Appearance = sharing ? ControlAppearance.Secondary : ControlAppearance.Primary;
        StartButton.Foreground = (Brush)FindResource(sharing ? "ChalkText" : "WindowBg");
    }

    private void OnUiTick()
    {
        if (!IsVisible) return;

        // Vumètres (échelle dB, -60 → 0 dB), retombée douce.
        _sysLevel = Smooth(_sysLevel, _engine.IsRunning ? _engine.SystemPeak : 0);
        _micLevel = Smooth(_micLevel, _engine.IsRunning ? _engine.MicPeak : 0);
        SystemMeter.Width = SystemMeterTrack.ActualWidth * _sysLevel;
        MicMeter.Width = MicMeterTrack.ActualWidth * _micLevel;
        _returnLevel = Smooth(_returnLevel, _link.ReturnPeak);
        _shareLevel = Smooth(_shareLevel, _link.SharePeak);
        ReturnMeter.Width = ReturnMeterTrack.ActualWidth * _returnLevel;
        ShareMeter.Width = ShareMeterTrack.ActualWidth * _shareLevel;
        _micLinkLevel = Smooth(_micLinkLevel, _link.MicLinkPeak);
        MicLinkMeter.Width = MicLinkMeterTrack.ActualWidth * _micLinkLevel;

        double t = _statClock.Elapsed.TotalSeconds;
        if (t - _lastStatTime < 0.5) return;
        double dt = t - _lastStatTime;
        _lastStatTime = t;

        if (IsStreamPc) UpdateStreamPcState();
        else
        {
            ReturnStatusText.Text = _link.ReturnStatus ?? "";
            var micStatus = _link.MicSendStatus;
            MicSendStatusText.Text = micStatus ?? "";
            MicSendStatusText.Visibility = micStatus == null ? Visibility.Collapsed : Visibility.Visible;
        }

        _process.Refresh();
        var cpu = _process.TotalProcessorTime;
        double cpuPct = (cpu - _lastCpu).TotalSeconds / dt / Environment.ProcessorCount * 100;
        _lastCpu = cpu;

        if (!_engine.IsRunning) return;

        long frames = _engine.FramesSent;
        double fps = (frames - _lastFrames) / dt;
        _lastFrames = frames;

        string fpsText = _engine.State == EngineState.Live ? fps.ToString("0") : "0";
        string resText = _engine.OutputHeight > 0 ? $"{_engine.OutputHeight}p" : "–";
        int receivers = _engine.Connections;
        string cpuText = cpuPct.ToString(cpuPct < 10 ? "0.0" : "0");
        StatsLine.Text = $"{fpsText} i/s · {resText} · {receivers} récepteur{(receivers > 1 ? "s" : "")} · CPU {cpuText} %";
        StatsLine.ToolTip = _engine.OutputHeight > 0 ? $"{_engine.OutputWidth}×{_engine.OutputHeight} UYVY" : null;

        var audioErr = _engine.AudioError;
        if (audioErr != null && !ErrorBar.IsOpen) ShowError("Audio : " + audioErr);
    }

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private static float Smooth(float current, float peak)
    {
        float target = peak <= 0.000_001f ? 0 : Math.Clamp((20f * MathF.Log10(peak) + 60f) / 60f, 0f, 1f);
        return target > current ? target : Math.Max(0, current - 0.03f);
    }

    // Réglages

    private void Video_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (DisplayCombo.SelectedItem is DisplayInfo d) _s.DisplayDeviceName = d.DeviceName;
        if (ResolutionCombo.SelectedItem is Choice r) _s.TargetHeight = r.Value;
        if (FpsCombo.SelectedItem is Choice f) _s.Fps = f.Value;
        _s.Save();
    }

    private void Video_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.ShowCursor = CursorSwitch.IsChecked == true;
        _s.Save();
    }

    private void Audio_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.SystemAudio = SystemAudioSwitch.IsChecked == true;
        _s.Microphone = MicSwitch.IsChecked == true;
        _s.Save();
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
        try
        {
            _engine.ConfigureAudio(_s);
            var err = _engine.AudioError;
            if (err != null) ShowError("Audio : " + err); else HideError();
        }
        catch (Exception ex) { ShowError("Audio : " + ex.Message); }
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

    private void UpdateVolumeTexts()
    {
        SystemVolumeText.Text = $"{SystemVolume.Value * 100:0} %";
        MicVolumeText.Text = $"{MicVolume.Value * 100:0} %";
        if (ReturnVolumeText != null) ReturnVolumeText.Text = $"{ReturnVolume.Value * 100:0} %";
        if (ShareVolumeText != null) ShareVolumeText.Text = $"{ShareVolume.Value * 100:0} %";
        if (MicLinkVolumeText != null) MicLinkVolumeText.Text = $"{MicLinkVolume.Value * 100:0} %";
    }

    // Lien audio entre les deux PC

    private void LinkVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ReturnVolumeText == null || ShareVolumeText == null || SystemVolumeText == null || MicLinkVolumeText == null) return;
        UpdateVolumeTexts();
        if (_loading) return;
        _s.ReturnVolume = Math.Round(ReturnVolume.Value, 2);
        _s.ShareVolume = Math.Round(ShareVolume.Value, 2);
        _s.MicLinkVolume = Math.Round(MicLinkVolume.Value, 2);
        _link.SetVolumes(_s.ReturnVolume, _s.ShareVolume, _s.MicLinkVolume);
        _s.Save();
    }

    private void MicLink_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.ReceiveMic = MicLinkSwitch.IsChecked == true;
        _s.Save();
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

    private void GamePriority_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.GamePriority = GamePrioritySwitch.IsChecked == true;
        _s.Save();
        StreamEngine.ApplyProcessPriority(!IsStreamPc && _s.GamePriority);
    }

    private void ForwardMic_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.ForwardMic = ForwardMicSwitch.IsChecked == true;
        _s.Save();
        ApplyLink();
    }

    private async void VbCableInstall_Click(object sender, RoutedEventArgs e)
    {
        VbCableInstallButton.IsEnabled = false;
        VbCableProgress.Visibility = Visibility.Visible;
        var progress = new Progress<string>(m => VbCableProgress.Text = m);
        try
        {
            var result = await VbCableInstaller.InstallAsync(progress);
            await System.Threading.Tasks.Task.Run(() => _link.RecheckMicOutput());
            VbCableProgress.Text = result switch
            {
                VbCableInstaller.Result.Installed => "VB-CABLE est installé. Si Discord ne voit pas « CABLE Output », redémarre le PC.",
                VbCableInstaller.Result.InstallerOpened => "Termine l'installation dans la fenêtre VB-CABLE, puis redémarre le PC si besoin.",
                _ => "Installation annulée.",
            };
        }
        catch (Exception ex) { Log.Error("Installation de VB-CABLE échouée", ex); VbCableProgress.Text = "Échec : " + ex.Message; }
        finally
        {
            VbCableInstallButton.IsEnabled = true;
            UpdateStreamPcState();
        }
    }

    private void VbCable_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(LinkService.VbCableUrl) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void Return_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.ReturnAudio = ReturnSwitch.IsChecked == true;
        _s.Save();
        ApplyLink();
        ReturnStatusText.Text = _link.ReturnStatus ?? "";
    }

    private void ReturnDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ReturnDeviceCombo.SelectedItem is AudioDeviceInfo d) _s.ReturnDeviceId = d.Id;
        _s.Save();
        ApplyLink();
    }

    private void Role_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var role = RoleCombo.SelectedIndex == 1 ? PcRole.Stream : PcRole.Game;
        if (role == _s.Role) return;
        if (role == PcRole.Stream && _engine.IsRunning) StopStream();
        _s.Role = role;
        _s.Save();
        StreamEngine.ApplyProcessPriority(role == PcRole.Game && _s.GamePriority);
        HideError();
        ApplyLink();
        UpdateUiState();
    }

    private void SourceName_Changed(object sender, TextChangedEventArgs e)
    {
        if (SourceNameHint == null) return;
        if (!_loading)
        {
            _s.SourceName = SourceNameBox.Text.Trim();
            _s.Save();
        }
        UpdateSourceHint();
    }

    private void UpdateSourceHint()
    {
        var name = string.IsNullOrWhiteSpace(SourceNameBox.Text) ? "FenixLink" : SourceNameBox.Text.Trim();
        SourceNameHint.Text = $"Dans OBS : source NDI, puis {Environment.MachineName.ToUpperInvariant()} ({name})";
    }

    private void Options_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try { Autostart.Set(AutostartSwitch.IsChecked == true); }
        catch (Exception ex) { ShowError("Lancement avec Windows : " + ex.Message); }
        _s.AutoStartStream = AutoStreamSwitch.IsChecked == true;
        _s.StartMinimized = StartMinimizedSwitch.IsChecked == true;
        _s.CloseToTray = CloseToTraySwitch.IsChecked == true;
        _s.SeparateMicSource = SeparateMicSwitch.IsChecked == true;
        _s.Save();
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        bool open = MorePanel.Visibility != Visibility.Visible;
        MorePanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        MoreChevron.Symbol = open ? SymbolRegular.ChevronUp24 : SymbolRegular.ChevronDown24;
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

    private void NdiDownload_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(NdiLib.RuntimeDirectUrl) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void NdiRetry_Click(object sender, RoutedEventArgs e)
    {
        RefreshNdiStatus();
        if (NdiLib.IsAvailable) HideError();
        else ShowError("NDI Runtime introuvable. Redémarre FenixLink après l'installation.");
    }

    // Fenêtre

    private void ShowError(string message)
    {
        Log.Warn("Affiché à l'utilisateur : " + message);
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }

    private void HideError() => ErrorBar.IsOpen = false;

    private bool _closed;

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
            if (_s.CloseToTray)
            {
                e.Cancel = true;
                Hide();
                ((App)Application.Current).NotifyHiddenToTray();
                return;
            }
            // Fermeture réelle : on quitte l'application après la fermeture de la fenêtre.
            _exiting = true;
            Dispatcher.BeginInvoke(() => ((App)Application.Current).ExitApp());
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
    }
}
