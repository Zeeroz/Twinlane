using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Twinlane.Audio;
using Twinlane.Capture;
using Twinlane.Core;
using Twinlane.Direct;
using Twinlane.Util;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using static Twinlane.Util.Loc;
using Button = System.Windows.Controls.Button;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Twinlane;

public sealed record Choice(string Label, int Value) { public override string ToString() => Label; }

public partial class MainWindow : FluentWindow
{
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    private readonly Choice[] Resolutions =
    {
        new(T("Native", "Native"), 0),
        new("3840 × 2160 (4K)", 2160),
        new("2560 × 1440 (1440p)", 1440),
        new(T("1920 × 1080 (mise à l’échelle GPU)", "1920 × 1080 (GPU scaled)"), 1080),
        new("1600 × 900 (900p)", 900),
        new("1280 × 720 (720p)", 720),
    };

    private static readonly int[] FpsValues = { 30, 60, 120, 144 };

    private readonly Choice[] CodecChoices =
    {
        new("H.264", (int)DirectVideoCodec.H264),
        new("HEVC", (int)DirectVideoCodec.Hevc),
        new("AV1 (RTX 4000+)", (int)DirectVideoCodec.Av1),
    };

    private readonly Choice[] BitrateChoices = new[] { 15, 20, 30, 40, 60, 80, 120, 150 }
        .Select(b => new Choice(T($"{b} Mb/s", $"{b} Mbps"), b)).ToArray();

    private readonly AppSettings _s = App.Settings;
    private readonly StreamEngine _engine = App.Engine;
    private readonly LinkService _link = App.Link;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _updateTimer;
    private readonly Stopwatch _statClock = Stopwatch.StartNew();
    private readonly Process _process = Process.GetCurrentProcess();

    private List<DisplayInfo> _displays = new();
    private DisplayInfo? _selectedDisplay;
    private bool _chosenDisplayMissing;
    private DispatcherTimer? _autoStartTimer;
    private readonly DispatcherTimer _saveTimer;
    private string? _engineErrorShown, _audioErrorShown, _lastLoggedError;
    private readonly List<(DisplayInfo Display, RadioButton Radio, Border NumBox, TextBlock NumText)> _displayTiles = new();
    private readonly List<(int Fps, RadioButton Radio)> _fpsButtons = new();

    private UpdateInfo? _update;
    private DateTime? _lastUpdateCheck;
    private bool _loading = true;
    private bool _inSettings;
    private HwndSource? _hwndSource;
    private bool _exiting;
    private bool _closed;
    private bool _updating;
    private bool _firewallAllowed;
    private string? _localLanIp;
    private bool _previewOpaqueBg;
    private bool _pulseActive;
    private double _pulseWidth;
    private Storyboard? _pulseStoryboard;
    private bool _vbCableInstalled;
    private bool _hiFiCableInstalled;
    private bool _lastLinkVbMissing;
    private readonly Dictionary<FrameworkElement, string> _appliedStyles = new();
    private readonly Dictionary<(FrameworkElement, DependencyProperty), string> _appliedBrushes = new();
    private float _sysLevel, _micLevel, _returnLevel, _shareLevel, _micLinkLevel;
    private double _lastCpuPct;
    private double _lastFps;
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
        CodecCombo.ItemsSource = CodecChoices;
        BitrateCombo.ItemsSource = BitrateChoices;
        BuildFpsSegmented();
        LoadDisplays();
        LoadAudioDevices();
        RefreshNetworkInfo();
        ApplySettingsToUi();
        RefreshVbCableStatus();
        RefreshObsPluginStatus();
        UpdateUiState();
        _loading = false;

        SourceInitialized += (_, _) => ApplyWindowCaptureAffinity();
        ContentRendered += (_, _) => Dispatcher.BeginInvoke(InstallTitleBarHitTestHook);
        Loaded += (_, _) =>
        {
            if (!_previewOpaqueBg)
                SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, updateAccents: false);
            ApplyWindowCaptureAffinity();
            UpdatePulseAnimation(_pulseActive);
        };
        PreviewKeyDown += MainWindow_PreviewKeyDown;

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
            if (_s.CheckUpdates) await CheckForUpdateAsync(manual: false);
        };
        _updateTimer.Start();

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _s.Save(); };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    /// <summary>Un curseur envoie des dizaines de valeurs par seconde : une seule écriture quand il s'arrête.</summary>
    private void SaveSoon()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void ForceOpaquePreviewBackground(bool opaque)
    {
        _previewOpaqueBg = opaque;
        RootGrid.SetResourceReference(Panel.BackgroundProperty, opaque ? "WindowBg" : "");
        if (!opaque) RootGrid.Background = Brushes.Transparent;
    }

    public void OnThemeApplied()
    {
        if (_previewOpaqueBg)
            RootGrid.SetResourceReference(Panel.BackgroundProperty, "WindowBg");
        UpdateDisplayTileVisuals();
        UpdateAudioTrackVisuals();
        UpdateUiState();
    }

    // --- Raccourcis clavier (Ctrl+L, Ctrl+,, Échap) ---

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _inSettings)
        {
            SetSettingsPage(false);
            e.Handled = true;
            return;
        }
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            if (e.Key == Key.L)
            {
                ToggleMainAction();
                e.Handled = true;
            }
            else if (e.Key == Key.OemComma)
            {
                SetSettingsPage(!_inSettings);
                e.Handled = true;
            }
        }
    }

    // --- Navigation Principal / Réglages ---

    public void SetSettingsPage(bool open)
    {
        _inSettings = open;
        TitleNavPanel.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        MainView.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SettingsView.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            RefreshVbCableStatus();
            RefreshObsPluginStatus();
            RefreshNetworkInfo();
            UpdateStartupStateLabels();
        }
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => SetSettingsPage(true);
    private void CloseSettings_Click(object sender, RoutedEventArgs e) => SetSettingsPage(false);

    // --- Mises à jour ---

    private void SyncUpdateButtonUi()
    {
        if (_update != null)
        {
            CheckUpdateButton.Content = T("Installer la mise à jour", "Install update");
            CheckUpdateButton.Style = (Style)FindResource("PrimaryActionButton");
        }
        else
        {
            CheckUpdateButton.Content = T("Rechercher une mise à jour", "Check for updates");
            CheckUpdateButton.Style = (Style)FindResource("SecondaryActionButton");
        }
        CheckUpdateButton.IsEnabled = !_updating;
        UpdateInstallButton.IsEnabled = !_updating;
        UpdateLaterButton.IsEnabled = !_updating;
    }

    private async Task CheckForUpdateAsync(bool manual)
    {
        if (_updating || !Updater.IsConfigured) return;
        if (manual)
        {
            CheckUpdateButton.IsEnabled = false;
            UpdateStatusText.Text = T("Recherche en cours…", "Checking…");
        }
        try
        {
            var update = await Updater.CheckAsync();
            _lastUpdateCheck = DateTime.Now;
            if (update == null)
            {
                _update = null;
                UpdateStatusText.Text = T($"À jour · vérifié à {_lastUpdateCheck:HH:mm}", $"Up to date · checked at {_lastUpdateCheck:HH:mm}");
                return;
            }
            _update = update;
            UpdateStatusText.Text = T($"Version {update.DisplayVersion} disponible", $"Version {update.DisplayVersion} available");
            ShowNotice(T($"Twinlane {update.DisplayVersion} disponible", $"Twinlane {update.DisplayVersion} available"),
                T("Clique sur « Installer la mise à jour » pour télécharger et redémarrer.", "Click “Install update” to download and restart."),
                showUpdateButton: true);
        }
        catch
        {
            if (manual)
                UpdateStatusText.Text = T("Impossible de vérifier les mises à jour.", "Could not check for updates.");
        }
        finally
        {
            SyncUpdateButtonUi();
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_update != null)
            await InstallUpdateAsync();
        else
            await CheckForUpdateAsync(manual: true);
    }

    private void ShowNotice(string title, string text, bool showUpdateButton)
    {
        UpdateTitleText.Text = title;
        UpdateMessageText.Text = text;
        UpdateBarIcon.Symbol = showUpdateButton ? SymbolRegular.ArrowDownload20 : SymbolRegular.CheckmarkCircle20;
        UpdateBarIcon.SetResourceReference(ForegroundProperty, showUpdateButton ? "AccentBrush" : "LiveGreen");
        UpdateButtons.Visibility = showUpdateButton ? Visibility.Visible : Visibility.Collapsed;
        UpdateCloseButton.Visibility = showUpdateButton ? Visibility.Collapsed : Visibility.Visible;
        UpdateBar.Visibility = Visibility.Visible;
        if (!showUpdateButton)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            t.Tick += (_, _) => { t.Stop(); if (UpdateButtons.Visibility != Visibility.Visible) UpdateBar.Visibility = Visibility.Collapsed; };
            t.Start();
        }
    }

    public void ShowUpdatedNotice() =>
        ShowNotice(T($"Twinlane {Updater.CurrentVersionString}", $"Twinlane {Updater.CurrentVersionString}"),
            T("Mise à jour installée.", "Update installed."), showUpdateButton: false);

    private async Task InstallUpdateAsync()
    {
        if (_update == null || _updating) return;
        if (_engine.IsRunning)
        {
            var msg = T("Coupe le direct avant de mettre à jour.", "Stop the stream before updating.");
            UpdateMessageText.Text = msg;
            UpdateStatusText.Text = msg;
            UpdateBar.Visibility = Visibility.Visible;
            return;
        }
        _updating = true;
        SyncUpdateButtonUi();
        UpdateBar.Visibility = Visibility.Visible;
        var progress = new Progress<string>(m =>
        {
            UpdateMessageText.Text = m;
            UpdateStatusText.Text = m;
        });
        try { await Updater.DownloadAndApplyAsync(_update, progress, () => _engine.IsRunning, () => ((App)Application.Current).ExitApp()); }
        catch (Exception ex)
        {
            Log.Error("Mise à jour échouée", ex);
            UpdateMessageText.Text = ex.Message;
            UpdateStatusText.Text = ex.Message;
            _updating = false;
            SyncUpdateButtonUi();
        }
    }

    private async void UpdateInstall_Click(object sender, RoutedEventArgs e) => await InstallUpdateAsync();

    private void UpdateLater_Click(object sender, RoutedEventArgs e) => UpdateBar.Visibility = Visibility.Collapsed;

    // --- Matériel (Tuiles radio d'écrans + Contrôle segmenté FPS + Audio) ---

    private void BuildFpsSegmented()
    {
        FpsSegmentedGrid.Children.Clear();
        _fpsButtons.Clear();
        foreach (int fps in FpsValues)
        {
            var rb = new RadioButton
            {
                GroupName = "FpsGroup",
                Style = (Style)FindResource("SegmentedItemRadio"),
                Content = fps.ToString(),
                Padding = new Thickness(0),
                Margin = new Thickness(1, 0, 1, 0),
                Tag = fps,
            };
            AutomationProperties.SetName(rb, T($"{fps} images par seconde", $"{fps} frames per second"));
            rb.Checked += FpsRadio_Checked;
            FpsSegmentedGrid.Children.Add(rb);
            _fpsButtons.Add((fps, rb));
        }
    }

    private void FpsRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: int fps }) return;
        _s.Fps = fps;
        _s.Save();
        UpdateUiState();
    }

    private void LoadDisplays()
    {
        try { _displays = DisplayEnumerator.Enumerate(); }
        catch (Exception ex) { _displays = new List<DisplayInfo>(); Log.Warn("Liste des écrans illisible : " + ex.Message); }

        var chosen = DisplayEnumerator.Match(_displays, _s.DisplayDeviceName, _s.DisplayFriendlyName);
        _chosenDisplayMissing = chosen == null && !string.IsNullOrEmpty(_s.DisplayDeviceName);
        if (chosen != null)
        {
            _s.DisplayDeviceName = chosen.DeviceName;
            _s.DisplayFriendlyName = chosen.FriendlyName;
        }
        _selectedDisplay = chosen
                        ?? _displays.FirstOrDefault(d => d.IsPrimary)
                        ?? _displays.FirstOrDefault();

        BuildDisplayTiles();
    }

    /// <summary>Écran branché, débranché ou réorganisé : la liste suit, sauf pendant un direct (le moteur s'en charge).</summary>
    private void RefreshDisplays()
    {
        if (_engine.IsRunning || _exiting) return;
        LoadDisplays();
        UpdateUiState();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(RefreshDisplays);

    private void BuildDisplayTiles()
    {
        DisplayTilesGrid.Children.Clear();
        _displayTiles.Clear();

        foreach (var d in _displays)
        {
            string displayName = d.IsPrimary
                ? T("Principal", "Primary")
                : (_displays.Count == 2 && (d.FriendlyName == "Moniteur" || d.FriendlyName == "Monitor"))
                    ? T("Secondaire", "Secondary")
                    : d.FriendlyName;

            var numText = new TextBlock
            {
                Text = d.Index.ToString(),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var numBox = new Border
            {
                Width = 26,
                Height = 18,
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Child = numText,
            };

            var nameText = new TextBlock
            {
                Text = displayName,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "ChalkText");

            var specText = new TextBlock
            {
                Text = d.Spec,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            specText.SetResourceReference(TextBlock.ForegroundProperty, "FaintText");

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            textStack.Children.Add(nameText);
            textStack.Children.Add(specText);

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(numBox, 0);
            Grid.SetColumn(textStack, 1);
            row.Children.Add(numBox);
            row.Children.Add(textStack);

            var rb = new RadioButton
            {
                GroupName = "DisplayTileGroup",
                Style = (Style)FindResource("DisplayTileRadio"),
                Content = row,
                Margin = new Thickness(4, 0, 4, 8),
                IsChecked = d == _selectedDisplay,
                Tag = d,
                ToolTip = $"{d.FriendlyName} ({d.AdapterName})",
            };
            AutomationProperties.SetName(rb, $"{displayName}, {d.Spec}");
            rb.Checked += DisplayTile_Checked;

            DisplayTilesGrid.Children.Add(rb);
            _displayTiles.Add((d, rb, numBox, numText));
        }

        UpdateDisplayTileVisuals();
    }

    private void UpdateDisplayTileVisuals()
    {
        foreach (var (d, rb, numBox, numText) in _displayTiles)
        {
            string key = rb.IsChecked == true ? "ChalkText" : "FaintText";
            numBox.SetResourceReference(Border.BorderBrushProperty, key);
            numText.SetResourceReference(TextBlock.ForegroundProperty, key);
        }
    }

    private void DisplayTile_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: DisplayInfo d }) return;
        _selectedDisplay = d;
        UpdateDisplayTileVisuals();
        if (_loading) return;
        _s.DisplayDeviceName = d.DeviceName;
        _s.DisplayFriendlyName = d.FriendlyName;
        _chosenDisplayMissing = false;
        _s.Save();
        UpdateUiState();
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

        var gameOuts = new List<AudioDeviceInfo> { new(AudioDevices.DefaultId, T("Désactivé", "Off")) };
        gameOuts.AddRange(AudioDevices.List(capture: false)
            .Skip(1)
            .OrderByDescending(d => IsVirtualCableName(d.Name))
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase));
        GameAudioOutputCombo.ItemsSource = gameOuts;
        GameAudioOutputCombo.SelectedItem = gameOuts.FirstOrDefault(d => d.Id == _s.GameAudioOutputDeviceId) ?? gameOuts[0];

        UpdateMicSubtitle();
        UpdateGameAudioOutputSubtitle();
    }

    private static bool IsVirtualCableName(string name)
    {
        var s = name.ToLowerInvariant();
        return s.Contains("hi-fi") || s.Contains("cable") || s.Contains("vb-audio") ||
               s.Contains("voicemeeter") || s.Contains("wave link") || s.Contains("virtual");
    }

    private void UpdateGameAudioOutputSubtitle()
    {
        if (string.IsNullOrEmpty(_s.GameAudioOutputDeviceId))
        {
            GameAudioOutputSub.Text = T("Câble virtuel (ex. Hi-Fi Cable) · sans OBS", "Virtual cable (e.g. Hi-Fi Cable) · no OBS");
            return;
        }
        bool sameAsMic = _s.ReceiveMic && (
            string.Equals(_s.GameAudioOutputDeviceId, _s.MicOutputDeviceId, StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrEmpty(_s.MicOutputDeviceId) &&
             GameAudioOutputCombo.SelectedItem is AudioDeviceInfo gd &&
             gd.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)));
        GameAudioOutputSub.Text = sameAsMic
            ? T("Attention : même câble que le micro (coupe le micro ou utilise Hi-Fi Cable)",
                "Warning: same cable as mic (turn off mic or use Hi-Fi Cable)")
            : T("Son du jeu pur (sans micro) · choisis sa sortie dans Discord",
                "Pure game audio (no mic) · pick its output in Discord");
    }

    private void UpdateMicSubtitle()
    {
        if (MicDeviceCombo.SelectedItem is AudioDeviceInfo md && !string.IsNullOrEmpty(md.Id))
            MicSubtitleText.Text = T($"{md.Name}, vers OBS", $"{md.Name}, to OBS");
        else
            MicSubtitleText.Text = T("Micro, vers OBS", "Microphone, to OBS");
    }

    private void ApplySettingsToUi()
    {
        ResolutionCombo.SelectedItem = Resolutions.FirstOrDefault(r => r.Value == _s.TargetHeight) ?? Resolutions[3];
        foreach (var (fps, rb) in _fpsButtons)
            rb.IsChecked = fps == _s.Fps;
        if (!_fpsButtons.Any(x => x.Radio.IsChecked == true) && _fpsButtons.Count > 1)
            _fpsButtons[1].Radio.IsChecked = true;

        CodecCombo.SelectedItem = CodecChoices.FirstOrDefault(c => c.Value == (int)_s.DirectCodec) ?? CodecChoices[0];
        BitrateCombo.SelectedItem = BitrateChoices.FirstOrDefault(b => b.Value == _s.DirectBitrateMbps) ?? BitrateChoices.First(b => b.Value == 80);

        SystemAudioSwitch.IsChecked = _s.SystemAudio;
        SystemVolume.Value = _s.SystemVolume;
        MicSwitch.IsChecked = _s.Microphone;
        MicVolume.Value = _s.MicrophoneVolume;
        ReturnSwitch.IsChecked = _s.ReturnAudio;
        ReturnVolume.Value = _s.ReturnVolume;
        ShareAudioSwitch.IsChecked = _s.ShareAudio;
        ShareVolume.Value = _s.ShareVolume;
        MicLinkVolume.Value = _s.MicLinkVolume;
        MicLinkSwitch.IsChecked = _s.ReceiveMic;

        AutostartSwitch.IsChecked = Autostart.IsEnabled;
        AutoStreamSwitch.IsChecked = _s.AutoStartStream;
        HideCaptureSwitch.IsChecked = _s.HideWindowFromCapture;
        DetailedLogsSwitch.IsChecked = _s.DetailedLogs;
        CapturedAppsBox.Text = _s.CapturedApps ?? "";
        AppVersionRun.Text = $"Twinlane {Updater.CurrentVersionString}";
        UpdateStartupStateLabels();
        UpdateSystemSubtitle();
        UpdateVolumeTexts();
        UpdateAudioTrackVisuals();
    }

    private void UpdateStartupStateLabels()
    {
        AutostartStateText.Text = AutostartSwitch.IsChecked == true ? T("Activé", "On") : T("Désactivé", "Off");
        AutoStreamStateText.Text = AutoStreamSwitch.IsChecked == true ? T("Activé", "On") : T("Désactivé", "Off");
        HideCaptureStateText.Text = HideCaptureSwitch.IsChecked == true ? T("Activé", "On") : T("Désactivé", "Off");
        DetailedLogsStateText.Text = DetailedLogsSwitch.IsChecked == true ? T("Activé", "On") : T("Désactivé", "Off");
    }

    private void UpdateSystemSubtitle()
    {
        var apps = AppAudioCapture.ParseNames(_s.CapturedApps);
        SystemSubtitleText.Text = apps.Count > 0
            ? T($"Uniquement : {string.Join(", ", apps.OrderBy(a => a))}", $"Only: {string.Join(", ", apps.OrderBy(a => a))}")
            : T("Jeu et applications, vers OBS", "Game and apps, to OBS");
    }

    private void ApplyWindowCaptureAffinity()
    {
        if (_previewOpaqueBg) return;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowDisplayAffinity(hwnd, _s.HideWindowFromCapture ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
        }
        catch { /* ignoré */ }
    }

    private void UpdateAudioTrackVisuals()
    {
        ApplyTrackVisual(_s.SystemAudio, SystemAudioControls, SystemAudioIcon, SystemAudioTitle);
        ApplyTrackVisual(_s.Microphone, MicAudioControls, MicAudioIcon, MicAudioTitle);
        ApplyTrackVisual(_s.ReturnAudio, ReturnAudioControls, ReturnAudioIcon, ReturnAudioTitle);
        ApplyTrackVisual(_s.ShareAudio, ShareAudioControls, ShareAudioIcon, ShareAudioTitle);
        ApplyTrackVisual(_s.ReceiveMic, MicLinkControls, MicLinkIcon, MicLinkTitle);
    }

    private static void ApplyTrackVisual(bool enabled, FrameworkElement controls, SymbolIcon icon, TextBlock title)
    {
        controls.Opacity = enabled ? 1.0 : 0.4;
        icon.SetResourceReference(Control.ForegroundProperty, enabled ? "ChalkText" : "FaintText");
        title.SetResourceReference(TextBlock.ForegroundProperty, enabled ? "ChalkText" : "MutedText");
    }

    // --- Plugin OBS & VB-CABLE ---

    private void RefreshObsPluginStatus()
    {
        var state = ObsPluginInstaller.GetState();
        bool installed = state == ObsPluginState.Installed;
        ObsBadgeInstalled.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        ObsBadgeMissing.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;

        switch (state)
        {
            case ObsPluginState.Installed:
                ObsPluginInstallButton.Style = (Style)FindResource("SecondaryActionButton");
                ObsPluginInstallButton.Content = T("Réinstaller", "Reinstall");
                ObsPluginInstallButton.IsEnabled = true;
                ObsPluginStatus.Text = T($"Installé · version {Updater.CurrentVersionString}", $"Installed · version {Updater.CurrentVersionString}");
                SettingsObsStatusText.Text = ObsPluginStatus.Text;
                InstallPluginMoreButton.Content = T("Réinstaller", "Reinstall");
                break;
            case ObsPluginState.Outdated:
                ObsPluginInstallButton.Style = (Style)FindResource("PrimaryActionButton");
                ObsPluginInstallButton.Content = T("Mettre à jour", "Update");
                ObsPluginInstallButton.IsEnabled = true;
                ObsPluginStatus.Text = T("Mise à jour disponible", "Update available");
                SettingsObsStatusText.Text = ObsPluginStatus.Text;
                InstallPluginMoreButton.Content = T("Mettre à jour", "Update");
                break;
            case ObsPluginState.NotInstalled:
                ObsPluginInstallButton.Style = (Style)FindResource("PrimaryActionButton");
                ObsPluginInstallButton.Content = T("Installer", "Install");
                ObsPluginInstallButton.IsEnabled = true;
                ObsPluginStatus.Text = T("Non installé · réception GPU (~3 ms)", "Not installed · GPU receiver (~3 ms)");
                SettingsObsStatusText.Text = ObsPluginStatus.Text;
                InstallPluginMoreButton.Content = T("Installer", "Install");
                break;
            default:
                ObsPluginInstallButton.Style = (Style)FindResource("SecondaryActionButton");
                ObsPluginInstallButton.Content = T("Indisponible", "Unavailable");
                ObsPluginInstallButton.IsEnabled = false;
                ObsPluginStatus.Text = T("Absent de cette build", "Not bundled in this build");
                SettingsObsStatusText.Text = ObsPluginStatus.Text;
                InstallPluginMoreButton.IsEnabled = false;
                break;
        }

        RefreshVirtualCamStatus();
    }

    private void RefreshVirtualCamStatus()
    {
        var state = VirtualCamInstaller.GetState();
        bool installed = state == VirtualCamState.Installed;
        VcamBadgeInstalled.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        VcamBadgeMissing.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;

        switch (state)
        {
            case VirtualCamState.Installed:
                VcamInstallButton.Style = (Style)FindResource("SecondaryActionButton");
                VcamInstallButton.Content = T("Réinstaller", "Reinstall");
                VcamInstallButton.IsEnabled = true;
                VcamStatusText.Text = T("Installée · choisis « Twinlane Camera » dans Discord", "Installed · select “Twinlane Camera” in Discord");
                break;
            case VirtualCamState.Outdated:
                VcamInstallButton.Style = (Style)FindResource("PrimaryActionButton");
                VcamInstallButton.Content = T("Mettre à jour", "Update");
                VcamInstallButton.IsEnabled = true;
                VcamStatusText.Text = T("Mise à jour disponible", "Update available");
                break;
            case VirtualCamState.NotInstalled:
                VcamInstallButton.Style = (Style)FindResource("PrimaryActionButton");
                VcamInstallButton.Content = T("Installer", "Install");
                VcamInstallButton.IsEnabled = true;
                VcamStatusText.Text = T("Facultatif. Caméra virtuelle directe pour Discord, sans OBS.", "Optional. Direct virtual camera for Discord, without OBS.");
                break;
            default:
                VcamInstallButton.Style = (Style)FindResource("SecondaryActionButton");
                VcamInstallButton.Content = T("Indisponible", "Unavailable");
                VcamInstallButton.IsEnabled = false;
                VcamStatusText.Text = T("Absente de cette build", "Not bundled in this build");
                break;
        }
    }

    private async void VcamInstall_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        VcamInstallButton.IsEnabled = false;
        VcamStatusText.Text = T("Installation…", "Installing…");
        try
        {
            bool ok = await VirtualCamInstaller.InstallAsync();
            RefreshVirtualCamStatus();
            if (ok)
            {
                ShowNotice(T("Twinlane Camera installée", "Twinlane Camera installed"),
                    T("Dans Discord : Paramètres → Voix et vidéo → Caméra → « Twinlane Camera » (redémarre Discord si déjà ouvert).",
                      "In Discord: Settings → Voice & Video → Camera → “Twinlane Camera” (restart Discord if already open)."),
                    showUpdateButton: false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Installation Twinlane Camera", ex);
            ShowError(ex.Message);
            RefreshVirtualCamStatus();
        }
    }

    private async void ObsPluginInstall_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        ObsPluginInstallButton.IsEnabled = false;
        InstallPluginMoreButton.IsEnabled = false;
        ObsPluginStatus.Text = T("Installation…", "Installing…");
        try
        {
            await ObsPluginInstaller.InstallAsync();
            RefreshObsPluginStatus();
            var msg = ObsPluginInstaller.IsObsRunning()
                ? T("Installé. Redémarre OBS puis ajoute « Twinlane (Direct GPU) ».", "Installed. Restart OBS then add “Twinlane (Direct GPU)”.")
                : T("Installé. Ajoute « Twinlane (Direct GPU) » dans OBS.", "Installed. Add “Twinlane (Direct GPU)” in OBS.");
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

    private void RoleGame_Click(object sender, RoutedEventArgs e)
    {
        if (!_loading) SetRole(PcRole.Game);
    }

    private void RoleStream_Click(object sender, RoutedEventArgs e)
    {
        if (!_loading) SetRole(PcRole.Stream);
    }

    public void SetRole(PcRole role)
    {
        if (role == _s.Role)
        {
            UpdateUiState();
            return;
        }
        if (role == PcRole.Stream && _engine.IsRunning) StopStream();
        _s.Role = role;
        _s.Save();
        StreamEngine.ApplyProcessPriority(role == PcRole.Game);
        HideError();
        ApplyLink();
        RefreshVbCableStatus();
        RefreshObsPluginStatus();
        UpdateUiState();
    }

    /// <summary>
    /// Direct lancé sans l'utilisateur (démarrage de Windows, reprise après un plantage) : l'écran ou la carte graphique
    /// peuvent ne pas être prêts, on réessaie donc pendant deux minutes.
    /// </summary>
    public void AutoStartStream()
    {
        int left = 24;
        bool Attempt()
        {
            RefreshDisplays();
            // Écran choisi absent : ne jamais diffuser un autre écran sans que l'utilisateur l'ait décidé.
            if (!_chosenDisplayMissing) StartStream();
            if (_engine.IsRunning) return true;
            if (--left > 0) return false;
            if (_chosenDisplayMissing)
                ShowError(T("L'écran choisi est introuvable : le direct n'a pas démarré.", "The chosen display was not found: the stream did not start."));
            return true;
        }
        if (Attempt()) return;
        Log.Info("Démarrage automatique : nouvelle tentative toutes les 5 s");
        _autoStartTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _autoStartTimer.Tick += (_, _) => { if (_exiting || _s.Role != PcRole.Game || Attempt()) CancelAutoStart(); };
        _autoStartTimer.Start();
    }

    private void CancelAutoStart()
    {
        _autoStartTimer?.Stop();
        _autoStartTimer = null;
    }

    public void StartStream()
    {
        if (_engine.IsRunning) return;
        HideError();
        _engineErrorShown = null;
        var shown = _selectedDisplay;
        LoadDisplays();
        if (_chosenDisplayMissing && shown != null && shown.DeviceName != _selectedDisplay?.DeviceName)
        {
            // La sélection vient de changer sous les yeux de l'utilisateur : à lui de confirmer.
            ShowError(T("L'écran choisi n'est plus branché. Vérifie la sélection puis relance le direct.", "The chosen display is no longer connected. Check the selection, then start again."));
            UpdateUiState();
            return;
        }
        if (_selectedDisplay == null)
        {
            ShowError(T("Aucun écran sélectionné.", "No display selected."));
            return;
        }
        try
        {
            _s.Transport = TransportMode.Direct;
            _s.Save();
            _engine.Start(_s, _selectedDisplay);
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
        CancelAutoStart();
        _engine.Stop();
        ShowAudioError(null);
        UpdateUiState();
    }

    private void StartButton_Click(object sender, RoutedEventArgs e) => ToggleMainAction();

    public void SetStreamSharing(bool enable)
    {
        if (!IsStreamPc || _s.ShareAudio == enable) return;
        _s.ShareAudio = enable;
        _s.Save();
        _loading = true;
        ShareAudioSwitch.IsChecked = _s.ShareAudio;
        _loading = false;
        ApplyLink();
        UpdateAudioTrackVisuals();
        UpdateVolumeTexts();
        UpdateUiState();
    }

    public void ToggleMainAction()
    {
        if (IsStreamPc) SetStreamSharing(!_link.IsSharing);
        else if (_engine.IsRunning) StopStream();
        else StartStream();
    }

    private void ApplyLink()
    {
        try { _link.Apply(_s); }
        catch (Exception ex) { ShowError(ex.Message); }
        ((App)Application.Current).UpdateTray(IsStreamPc ? _link.IsSharing : _engine.State == EngineState.Live, _s.Role);
    }

    // --- Animation unique de la ligne de lien (respecte SystemParameters.ClientAreaAnimation) ---

    private void LinkTrackGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_pulseActive && Math.Abs(LinkTrackGrid.ActualWidth - _pulseWidth) > 1.0)
            StartPulseStoryboard();
    }

    private void UpdatePulseAnimation(bool active)
    {
        bool allowAnimation = SystemParameters.ClientAreaAnimation;
        if (!active || !allowAnimation)
        {
            _pulseActive = active;
            StopPulseStoryboard();
            if (LinkPulseCanvas.Visibility != Visibility.Collapsed)
                LinkPulseCanvas.Visibility = Visibility.Collapsed;
            return;
        }
        bool alreadyRunning = _pulseActive && _pulseStoryboard != null;
        _pulseActive = true;
        if (LinkPulseCanvas.Visibility != Visibility.Visible)
            LinkPulseCanvas.Visibility = Visibility.Visible;
        if (!alreadyRunning)
            StartPulseStoryboard();
    }

    private void StartPulseStoryboard()
    {
        double width = LinkTrackGrid.ActualWidth;
        if (width <= 10) return;

        StopPulseStoryboard();
        _pulseWidth = width;
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };

        var move = new DoubleAnimation
        {
            From = 0,
            To = width,
            Duration = TimeSpan.FromSeconds(1.6),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(move, LinkPulseTransform);
        Storyboard.SetTargetProperty(move, new PropertyPath(TranslateTransform.XProperty));

        var fade = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(1.6) };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(0.0)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.15)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.85)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0)));
        Storyboard.SetTarget(fade, LinkPulseDot);
        Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));

        sb.Children.Add(move);
        sb.Children.Add(fade);
        _pulseStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void StopPulseStoryboard()
    {
        if (_pulseStoryboard == null) return;
        try { _pulseStoryboard.Stop(this); } catch { /* ignoré */ }
        _pulseStoryboard = null;
    }

    private void SetStyleKey(FrameworkElement el, string key)
    {
        if (_appliedStyles.TryGetValue(el, out var prev) && prev == key) return;
        _appliedStyles[el] = key;
        el.Style = (Style)FindResource(key);
    }

    private void SetBrushKey(FrameworkElement el, DependencyProperty prop, string key)
    {
        var k = (el, prop);
        if (_appliedBrushes.TryGetValue(k, out var prev) && prev == key) return;
        _appliedBrushes[k] = key;
        el.SetResourceReference(prop, key);
    }

    private static void SetMeterWidth(Border meter, double width)
    {
        if (double.IsNaN(width) || width < 0) width = 0;
        if (Math.Abs(meter.Width - width) > 0.25) meter.Width = width;
    }

    private void RefreshVbCableStatus()
    {
        using (var dev = AudioDevices.FindVbCable())
            _vbCableInstalled = dev != null;
        using (var hifi = AudioDevices.FindHiFiCable())
            _hiFiCableInstalled = hifi != null;
    }

    // --- État de l'interface ---

    private void UpdateUiState()
    {
        bool stream = IsStreamPc;
        bool wasLoading = _loading;
        _loading = true;
        RoleGameButton.IsChecked = !stream;
        RoleStreamButton.IsChecked = stream;
        _loading = wasLoading;

        StreamPanel.Visibility = StreamAudioSettings.Visibility = SettingsObsPluginRow.Visibility =
            stream ? Visibility.Visible : Visibility.Collapsed;
        GamePanel.Visibility = GameAudioSettings.Visibility = SettingsEncodeGroup.Visibility = AutoStreamRow.Visibility =
            HideCaptureRow.Visibility = stream ? Visibility.Collapsed : Visibility.Visible;

        SetStyleKey(AutostartRowBorder, stream ? "SettingsRowSingle" : "SettingsRowTop");
        SetStyleKey(AboutVersionRowBorder, stream ? "SettingsRowTop" : "SettingsRowSingle");

        if (stream)
        {
            UpdateStreamPcState();
            return;
        }

        bool running = _engine.IsRunning;
        bool live = _engine.State == EngineState.Live;
        bool connected = live && _engine.Connections > 0;

        foreach (var (_, rb, _, _) in _displayTiles) rb.IsEnabled = !running;
        foreach (var (_, rb) in _fpsButtons) rb.IsEnabled = !running;
        ResolutionCombo.IsEnabled = CodecCombo.IsEnabled = BitrateCombo.IsEnabled = !running;

        // Bouton principal dans la carte Lien
        StartLabel.Text = running ? T("Couper le direct", "Stop streaming") : T("Passer en direct", "Go live");
        StartIcon.Symbol = running ? SymbolRegular.Stop16 : SymbolRegular.Play16;
        SetStyleKey(StartButton, running ? "SecondaryActionButton" : "PrimaryActionButton");

        // Pastille & titre (Vert = direct uniquement ; gris sinon)
        StatusText.Text = _engine.State switch
        {
            EngineState.Live => T("En direct", "Live"),
            EngineState.Starting => T("Démarrage…", "Starting…"),
            EngineState.Recovering => T("Reconnexion…", "Reconnecting…"),
            EngineState.Error => T("Erreur", "Error"),
            _ => T("Prêt à diffuser", "Ready to stream"),
        };
        SetBrushKey(StatusDot, System.Windows.Shapes.Shape.FillProperty, live ? "LiveGreen" : "DisabledText");
        StatusDotHalo.Visibility = live ? Visibility.Visible : Visibility.Collapsed;

        // Une erreur n'est affichée qu'une fois : l'utilisateur peut la fermer sans qu'elle revienne deux fois par seconde.
        if (_engine.State == EngineState.Error && _engine.StatusMessage is { } engineError)
        {
            if (engineError != _engineErrorShown) ShowError(_engineErrorShown = engineError);
        }
        else if (live && _engineErrorShown != null)
        {
            if (ErrorMessageText.Text == _engineErrorShown) HideError();
            _engineErrorShown = null;
        }

        var disp = _selectedDisplay ?? _displays.FirstOrDefault();
        int dispIndex = disp?.Index ?? 1;
        string gpuShort = !string.IsNullOrWhiteSpace(_engine.GpuName)
            ? ShortenGpu(_engine.GpuName)
            : (disp?.ShortAdapterName ?? "GPU");

        LeftNodeIcon.Symbol = SymbolRegular.Games20;
        SetBrushKey(LeftNodeIcon, Control.ForegroundProperty, "ChalkText");
        LeftNodeTitle.Text = T("Ce PC", "This PC");
        SetBrushKey(LeftNodeTitle, TextBlock.ForegroundProperty, "ChalkText");
        LeftNodeSub.Text = !string.IsNullOrEmpty(_localLanIp)
            ? (string.IsNullOrEmpty(gpuShort) ? _localLanIp : $"{_localLanIp} · {gpuShort}")
            : (string.IsNullOrEmpty(gpuShort) ? Environment.MachineName : $"{Environment.MachineName} · {gpuShort}");
        LeftNodeSub.ToolTip = !string.IsNullOrEmpty(_localLanIp)
            ? $"{Environment.MachineName} · {_localLanIp} · {gpuShort}"
            : LeftNodeSub.Text;

        RightNodeIcon.Symbol = SymbolRegular.Desktop20;
        var peerIp = _engine.ConnectedPeerAddress;
        var streamPeer = _link.FirstPeer(PcRole.Stream);
        if (connected)
        {
            string peerName = _link.PeerNameOf(peerIp) ?? streamPeer?.Machine ?? T("PC de stream", "Streaming PC");
            RightNodeTitle.Text = peerName;
            SetBrushKey(RightNodeTitle, TextBlock.ForegroundProperty, "ChalkText");
            SetBrushKey(RightNodeIcon, Control.ForegroundProperty, "ChalkText");
            RightNodeSub.Text = peerIp != null ? $"OBS · {peerIp}" : "OBS";
        }
        else
        {
            RightNodeTitle.Text = streamPeer?.Machine ?? T("PC de stream", "Streaming PC");
            SetBrushKey(RightNodeTitle, TextBlock.ForegroundProperty, "FaintText");
            SetBrushKey(RightNodeIcon, Control.ForegroundProperty, "FaintText");
            RightNodeSub.Text = T("En attente d’OBS…", "Waiting for OBS…");
        }

        // Ligne centrale + animation + pastille latence
        LinkLineSolid.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        LinkLineDashed.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        UpdatePulseAnimation(live);

        if (!running)
        {
            StatsSubtitle.Text = T("Lance OBS sur le PC de stream, puis passe en direct",
                                   "Open OBS on the streaming PC, then go live");
            LinkLatencyText.Text = T("hors ligne", "offline");
            SetBrushKey(LinkLatencyText, TextBlock.ForegroundProperty, "FaintText");
            string endpoint = !string.IsNullOrEmpty(_localLanIp) ? $"{_localLanIp}:{_s.DirectPort}" : $"UDP {_s.DirectPort}";
            LinkDetailsText.Text = $"{CodecLabel(_s.DirectCodec)} · {_s.DirectBitrateMbps} {T("Mb/s", "Mbps")} · Direct GPU · {endpoint}";
        }
        else
        {
            int outW = _engine.OutputWidth > 0 ? _engine.OutputWidth : EstimateOutputWidth(disp, _s.TargetHeight);
            int outH = _engine.OutputHeight > 0 ? _engine.OutputHeight : (_s.TargetHeight > 0 ? _s.TargetHeight : (disp?.Height ?? 1080));
            double fpsShown = connected && _lastFps > 1 ? _lastFps : _s.Fps;
            StatsSubtitle.Text = T($"{outW} × {outH} à {fpsShown:0} i/s, depuis l’écran {dispIndex}",
                                   $"{outW} × {outH} at {fpsShown:0} fps, from display {dispIndex}");

            if (_engine.AvgEncodeMs > 0)
            {
                LinkLatencyText.Text = $"{_engine.AvgEncodeMs:0.0} ms";
                SetBrushKey(LinkLatencyText, TextBlock.ForegroundProperty, "ChalkText");
            }
            else
            {
                LinkLatencyText.Text = connected ? T("en direct", "live") : T("en veille", "idle");
                SetBrushKey(LinkLatencyText, TextBlock.ForegroundProperty, connected ? "ChalkText" : "FaintText");
            }

            string encLabel = ShortenEncoder(_engine.EncoderName);
            string encPart = _engine.AvgEncodeMs > 0
                ? T($"Encodage {encLabel} {_engine.AvgEncodeMs:0.0} ms", $"{encLabel} encode {_engine.AvgEncodeMs:0.0} ms")
                : T($"Encodage {encLabel}", $"{encLabel} encode");
            long dropped = _engine.FramesLate;
            string dropPart = dropped == 1
                ? T("1 image perdue", "1 dropped frame")
                : T($"{dropped} images perdues", $"{dropped} dropped frames");
            if (dropped == 0) dropPart = T("0 image perdue", "0 dropped frames");

            LinkDetailsText.Text = $"{CodecLabel(_engine.ActiveCodec)} · {(_engine.CurrentBitrateMbps > 0 ? _engine.CurrentBitrateMbps : _s.DirectBitrateMbps)} {T("Mb/s", "Mbps")} · {encPart} · CPU {_lastCpuPct:0.0} % · {dropPart}";
        }
    }

    private void UpdateStreamPcState()
    {
        bool sharing = _link.IsSharing;
        var gamePeer = _link.FirstPeer(PcRole.Game);
        bool videoLive = gamePeer?.StreamActive == true;
        bool audioLinked = _link.ShareConnected;
        bool connected = audioLinked || videoLive;
        bool activeLink = sharing && connected;

        StatusText.Text = !sharing ? T("Son en pause", "Audio paused")
            : videoLive ? T("Connecté", "Connected")
            : audioLinked ? T("En attente du direct", "Waiting for stream")
            : T("En attente", "Waiting");
        SetBrushKey(StatusDot, System.Windows.Shapes.Shape.FillProperty, (sharing && videoLive) ? "LiveGreen" : "DisabledText");
        StatusDotHalo.Visibility = (sharing && videoLive) ? Visibility.Visible : Visibility.Collapsed;

        StatsSubtitle.Text = !sharing
            ? T("La vidéo arrive toujours dans OBS ; le son n’est plus partagé",
                "Video still arrives in OBS; audio sharing is paused")
            : videoLive
                ? T("La vidéo arrive dans OBS, le son circule dans les deux sens",
                    "Video arrives in OBS, audio flows both ways")
                : audioLinked
                    ? T("Audio connecté · clique sur « Passer en direct » sur le PC de jeu pour la vidéo",
                        "Audio connected · click “Go live” on the gaming PC for video")
                    : _link.ShareStatus;

        StartLabel.Text = sharing ? T("Mettre le son en pause", "Pause audio") : T("Partager le son", "Share audio");
        StartIcon.Symbol = sharing ? SymbolRegular.Pause16 : SymbolRegular.Play16;
        SetStyleKey(StartButton, sharing ? "SecondaryActionButton" : "PrimaryActionButton");

        // Carte lien inversée : PC de jeu distant → Ce PC · OBS · décodage GPU
        LeftNodeIcon.Symbol = SymbolRegular.Games20;
        if (gamePeer != null)
        {
            LeftNodeTitle.Text = gamePeer.Machine;
            SetBrushKey(LeftNodeTitle, TextBlock.ForegroundProperty, "ChalkText");
            SetBrushKey(LeftNodeIcon, Control.ForegroundProperty, "ChalkText");
            LeftNodeSub.Text = T($"PC de jeu · {gamePeer.Address}", $"Gaming PC · {gamePeer.Address}");
        }
        else
        {
            LeftNodeTitle.Text = T("PC de jeu", "Gaming PC");
            SetBrushKey(LeftNodeTitle, TextBlock.ForegroundProperty, "FaintText");
            SetBrushKey(LeftNodeIcon, Control.ForegroundProperty, "FaintText");
            LeftNodeSub.Text = T("En attente du PC de jeu…", "Waiting for gaming PC…");
        }

        RightNodeIcon.Symbol = SymbolRegular.Desktop20;
        SetBrushKey(RightNodeIcon, Control.ForegroundProperty, "ChalkText");
        RightNodeTitle.Text = T("Ce PC", "This PC");
        SetBrushKey(RightNodeTitle, TextBlock.ForegroundProperty, "ChalkText");
        RightNodeSub.Text = !string.IsNullOrEmpty(_localLanIp)
            ? T($"{_localLanIp} · OBS · décodage GPU", $"{_localLanIp} · OBS · GPU decode")
            : T("OBS · décodage GPU", "OBS · GPU decode");

        LinkLineSolid.Visibility = activeLink ? Visibility.Visible : Visibility.Collapsed;
        LinkLineDashed.Visibility = activeLink ? Visibility.Collapsed : Visibility.Visible;
        UpdatePulseAnimation(activeLink);

        double micLat = _link.MicLatencyMs;
        if (activeLink)
        {
            LinkLatencyText.Text = micLat > 0 ? $"{micLat:0.0} ms" : "~3 ms";
            SetBrushKey(LinkLatencyText, TextBlock.ForegroundProperty, "ChalkText");
        }
        else
        {
            LinkLatencyText.Text = !sharing ? T("en pause", "paused") : T("en attente", "waiting");
            SetBrushKey(LinkLatencyText, TextBlock.ForegroundProperty, "FaintText");
        }

        LinkDetailsText.Text = videoLive
            ? T($"Reçu depuis {gamePeer?.Machine ?? "PC de jeu"} · Décodage D3D11VA zéro copie · UDP {_s.DirectPort} · Audio 5 ms",
                $"Receiving from {gamePeer?.Machine ?? "Gaming PC"} · D3D11VA zero-copy decode · UDP {_s.DirectPort} · 5 ms audio")
            : (!_firewallAllowed && gamePeer == null
                ? T($"Décodage D3D11VA zéro copie · UDP {_s.DirectPort} · Aucun PC détecté ? Autorise le pare-feu dans Réglages",
                    $"D3D11VA zero-copy decode · UDP {_s.DirectPort} · No PC found? Allow firewall in Settings")
                : T($"Décodage D3D11VA zéro copie · UDP {_s.DirectPort} · En attente du flux vidéo depuis le PC de jeu",
                    $"D3D11VA zero-copy decode · UDP {_s.DirectPort} · Waiting for video stream from the gaming PC"));

        // Composant VB-CABLE (sans énumération COM à chaque tick — réactualisé uniquement lors d'un changement d'état)
        if (_link.VbCableMissing != _lastLinkVbMissing)
        {
            _lastLinkVbMissing = _link.VbCableMissing;
            RefreshVbCableStatus();
        }
        bool vbInstalled = _link.HasMicReceiver || (!_link.VbCableMissing && _vbCableInstalled);
        VbBadgeInstalled.Visibility = vbInstalled ? Visibility.Visible : Visibility.Collapsed;
        VbBadgeMissing.Visibility = vbInstalled ? Visibility.Collapsed : Visibility.Visible;
        SetStyleKey(VbCableInstallButton, vbInstalled ? "SecondaryActionButton" : "PrimaryActionButton");
        VbCableInstallButton.Content = vbInstalled ? T("Réinstaller", "Reinstall") : T("Installer", "Install");
        if (VbCableInstallButton.IsEnabled)
        {
            VbCableProgress.Text = vbInstalled
                ? T("Installé · micro du joueur acheminé vers Discord.", "Installed · player mic routed to Discord.")
                : T("Facultatif. Fait arriver le micro du joueur dans Discord.", "Optional. Routes the player mic into Discord.");
        }

        // Composant Hi-Fi Cable (2e câble gratuit pour le son du jeu dans Discord)
        bool hifiInstalled = _hiFiCableInstalled;
        HiFiBadgeInstalled.Visibility = hifiInstalled ? Visibility.Visible : Visibility.Collapsed;
        HiFiBadgeMissing.Visibility = hifiInstalled ? Visibility.Collapsed : Visibility.Visible;
        SetStyleKey(HiFiCableInstallButton, hifiInstalled ? "SecondaryActionButton" : "PrimaryActionButton");
        HiFiCableInstallButton.Content = hifiInstalled ? T("Réinstaller", "Reinstall") : T("Installer", "Install");
        SetStyleKey(HiFiCableSettingsButton, hifiInstalled ? "SecondaryActionButton" : "PrimaryActionButton");
        HiFiCableSettingsButton.Content = hifiInstalled ? T("Réinstaller", "Reinstall") : T("Installer", "Install");
        if (HiFiCableInstallButton.IsEnabled)
        {
            HiFiCableProgress.Text = hifiInstalled
                ? T("Installé · sélectionne « Hi-Fi Cable Input » dans Réglages.", "Installed · select “Hi-Fi Cable Input” in Settings.")
                : T("Facultatif. 2e câble virtuel pour partager le son du jeu sur Discord sans OBS.", "Optional. 2nd virtual cable to share game audio in Discord without OBS.");
            HiFiCableSettingsStatus.Text = hifiInstalled
                ? T("Installé · choisis « Hi-Fi Cable Output » dans Discord", "Installed · pick “Hi-Fi Cable Output” in Discord")
                : T("2e câble gratuit · sépare le son du jeu du micro", "Free 2nd cable · separates game audio from mic");
        }

        string micStatus = _link.MicReceiveStatus;
        MicLinkStatusText.Text = string.IsNullOrWhiteSpace(micStatus)
            ? T("Reçu sur CABLE Input · 5 ms", "Received on CABLE Input · 5 ms")
            : micStatus;

        bool wasLoading = _loading;
        _loading = true;
        ShareAudioSwitch.IsChecked = _s.ShareAudio;
        _loading = wasLoading;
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

        bool stream = IsStreamPc;
        if (stream)
        {
            _shareLevel = Smooth(_shareLevel, _s.ShareAudio ? _link.SharePeak : 0);
            _micLinkLevel = Smooth(_micLinkLevel, _s.ReceiveMic ? _link.MicLinkPeak : 0);
            SetMeterWidth(ShareMeter, ShareMeterTrack.ActualWidth * _shareLevel);
            SetMeterWidth(MicLinkMeter, MicLinkMeterTrack.ActualWidth * _micLinkLevel);
        }
        else
        {
            _sysLevel = Smooth(_sysLevel, _engine.IsRunning && _s.SystemAudio ? _engine.SystemPeak : 0);
            _micLevel = Smooth(_micLevel, _engine.IsRunning && _s.Microphone ? _engine.MicPeak : 0);
            _returnLevel = Smooth(_returnLevel, _s.ReturnAudio ? _link.ReturnPeak : 0);
            SetMeterWidth(SystemMeter, SystemMeterTrack.ActualWidth * _sysLevel);
            SetMeterWidth(MicMeter, MicMeterTrack.ActualWidth * _micLevel);
            SetMeterWidth(ReturnMeter, ReturnMeterTrack.ActualWidth * _returnLevel);
        }

        double t = _statClock.Elapsed.TotalSeconds;
        if (t - _lastStatTime < 0.5) return;
        double dt = t - _lastStatTime;
        _lastStatTime = t;

        if (stream)
        {
            UpdateStreamPcState();
            return;
        }

        string retStatus = _link.ReturnStatus ?? "";
        ReturnStatusText.Text = retStatus;
        ReturnStatusText.Visibility = string.IsNullOrWhiteSpace(retStatus) ? Visibility.Collapsed : Visibility.Visible;

        _process.Refresh();
        var cpu = _process.TotalProcessorTime;
        _lastCpuPct = Math.Max(0, (cpu - _lastCpu).TotalSeconds / dt / Environment.ProcessorCount * 100);
        _lastCpu = cpu;

        if (!_engine.IsRunning) return;

        long frames = _engine.FramesSent;
        _lastFps = (frames - _lastFrames) / dt;
        _lastFrames = frames;

        UpdateUiState();

        ShowAudioError(_engine.AudioError);
    }

    private void ShowAudioError(string? error)
    {
        if (error == _audioErrorShown) return;
        if (error != null) ShowError(error);
        else if (ErrorMessageText.Text == _audioErrorShown) HideError();
        _audioErrorShown = error;
    }

    private static string VolumeLabel(double v, bool enabled) =>
        enabled ? T($"{v * 100:0} %", $"{v * 100:0}%") : T("Coupé", "Muted");

    private static string CodecLabel(DirectVideoCodec c) => c switch
    {
        DirectVideoCodec.Hevc => "HEVC",
        DirectVideoCodec.Av1 => "AV1",
        _ => "H.264",
    };

    private static string ShortenGpu(string name)
    {
        var n = name.Trim();
        foreach (var prefix in new[] { "NVIDIA GeForce ", "NVIDIA ", "AMD Radeon(TM) ", "AMD Radeon ", "Intel(R) " })
        {
            if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return n[prefix.Length..].Trim();
        }
        return n;
    }

    private static string ShortenEncoder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "GPU";
        if (name.Contains("NVENC", StringComparison.OrdinalIgnoreCase)) return "NVENC";
        if (name.Contains("AMF", StringComparison.OrdinalIgnoreCase) || name.Contains("AMD", StringComparison.OrdinalIgnoreCase)) return "AMF";
        if (name.Contains("QSV", StringComparison.OrdinalIgnoreCase) || name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return "QSV";
        return name;
    }

    private static int EstimateOutputWidth(DisplayInfo? d, int targetHeight)
    {
        if (d == null || d.Height <= 0) return targetHeight == 0 ? 1920 : (int)Math.Round(targetHeight * 16.0 / 9.0);
        if (targetHeight <= 0 || targetHeight >= d.Height) return d.Width;
        return (int)Math.Round((double)d.Width * targetHeight / d.Height / 2.0) * 2;
    }

    private static float Smooth(float current, float peak)
    {
        float target = peak <= 0.000_001f ? 0 : Math.Clamp((20f * MathF.Log10(peak) + 60f) / 60f, 0f, 1f);
        return target > current ? target : Math.Max(0, current - 0.03f);
    }

    // --- Réglages ---

    private void Video_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ResolutionCombo.SelectedItem is Choice r) _s.TargetHeight = r.Value;
        _s.Save();
        UpdateUiState();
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
        UpdateAudioTrackVisuals();
        UpdateVolumeTexts();
        ApplyAudioLive();
    }

    private void ShareAudio_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.ShareAudio = ShareAudioSwitch.IsChecked == true;
        _s.Save();
        UpdateAudioTrackVisuals();
        UpdateVolumeTexts();
        ApplyLink();
        UpdateGameAudioOutputSubtitle();
        UpdateStreamPcState();
    }

    private void AudioDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (SystemDeviceCombo.SelectedItem is AudioDeviceInfo sd) _s.SystemAudioDeviceId = sd.Id;
        if (MicDeviceCombo.SelectedItem is AudioDeviceInfo md) _s.MicrophoneDeviceId = md.Id;
        _s.Save();
        UpdateMicSubtitle();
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
        SaveSoon();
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
        SaveSoon();
    }

    private void UpdateVolumeTexts()
    {
        if (SystemVolumeText != null) SystemVolumeText.Text = VolumeLabel(SystemVolume.Value, _s.SystemAudio);
        if (MicVolumeText != null) MicVolumeText.Text = VolumeLabel(MicVolume.Value, _s.Microphone);
        if (ReturnVolumeText != null) ReturnVolumeText.Text = VolumeLabel(ReturnVolume.Value, _s.ReturnAudio);
        if (ShareVolumeText != null) ShareVolumeText.Text = VolumeLabel(ShareVolume.Value, _s.ShareAudio);
        if (MicLinkVolumeText != null) MicLinkVolumeText.Text = VolumeLabel(MicLinkVolume.Value, _s.ReceiveMic);
    }

    private void Return_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.ReturnAudio = ReturnSwitch.IsChecked == true;
        _s.Save();
        UpdateAudioTrackVisuals();
        UpdateVolumeTexts();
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
        UpdateAudioTrackVisuals();
        UpdateVolumeTexts();
        ApplyLink();
        UpdateGameAudioOutputSubtitle();
        UpdateStreamPcState();
    }

    private void MicOutput_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (MicOutputCombo.SelectedItem is AudioDeviceInfo d) _s.MicOutputDeviceId = d.Id;
        _s.Save();
        ApplyLink();
        UpdateGameAudioOutputSubtitle();
        if (IsStreamPc) UpdateStreamPcState();
    }

    private void GameAudioOutput_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (GameAudioOutputCombo.SelectedItem is AudioDeviceInfo d) _s.GameAudioOutputDeviceId = d.Id;
        _s.Save();
        ApplyLink();
        UpdateGameAudioOutputSubtitle();
    }

    private async void VbCableInstall_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        VbCableInstallButton.IsEnabled = false;
        var progress = new Progress<string>(m => VbCableProgress.Text = m);
        try
        {
            var result = await VbCableInstaller.InstallAsync(progress);
            await Task.Run(() => _link.RecheckMicOutput());
            RefreshVbCableStatus();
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

    private async void HiFiCableInstall_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        HiFiCableInstallButton.IsEnabled = false;
        HiFiCableSettingsButton.IsEnabled = false;
        var progress = new Progress<string>(m =>
        {
            HiFiCableProgress.Text = m;
            HiFiCableSettingsStatus.Text = m;
        });
        try
        {
            var result = await VbCableInstaller.InstallHiFiCableAsync(progress);
            RefreshVbCableStatus();

            // Recharge les périphériques et sélectionne automatiquement Hi-Fi Cable Input s'il vient d'apparaître.
            _loading = true;
            LoadAudioDevices();
            string? autoSelectedId = null;
            using (var hifi = AudioDevices.FindHiFiCable())
            {
                if (hifi != null && string.IsNullOrEmpty(_s.GameAudioOutputDeviceId))
                {
                    autoSelectedId = hifi.ID;
                    _s.GameAudioOutputDeviceId = hifi.ID;
                    _s.Save();
                    if (GameAudioOutputCombo.ItemsSource is IEnumerable<AudioDeviceInfo> list)
                        GameAudioOutputCombo.SelectedItem = list.FirstOrDefault(d => d.Id == hifi.ID);
                }
            }
            _loading = false;

            if (autoSelectedId != null)
            {
                ApplyLink();
                UpdateGameAudioOutputSubtitle();
            }

            if (result == VbCableInstaller.Result.Installed)
            {
                string msg = autoSelectedId != null
                    ? T("Hi-Fi Cable installé et sélectionné. Dans le partage Discord, choisis « Hi-Fi Cable Output ».",
                        "Hi-Fi Cable installed and selected. In Discord screen share, pick “Hi-Fi Cable Output”.")
                    : T("Hi-Fi Cable installé. Sélectionne « Hi-Fi Cable Input » puis « Hi-Fi Cable Output » dans Discord.",
                        "Hi-Fi Cable installed. Select “Hi-Fi Cable Input” then “Hi-Fi Cable Output” in Discord.");
                ShowNotice(T("Hi-Fi Cable installé", "Hi-Fi Cable installed"), msg, showUpdateButton: false);
            }
            else if (result == VbCableInstaller.Result.InstallerOpened)
            {
                string msg = T("Termine l’installation dans la fenêtre Hi-Fi Cable, puis clique sur Actualiser dans Réglages.",
                               "Finish in the Hi-Fi Cable window, then click Refresh in Settings.");
                ShowNotice(T("Installation de Hi-Fi Cable", "Hi-Fi Cable installation"), msg, showUpdateButton: false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Hi-Fi Cable", ex);
            ShowError(ex.Message);
        }
        finally
        {
            HiFiCableInstallButton.IsEnabled = true;
            HiFiCableSettingsButton.IsEnabled = true;
            UpdateStreamPcState();
        }
    }

    private void Options_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try { Autostart.Set(AutostartSwitch.IsChecked == true); }
        catch (Exception ex) { ShowError(ex.Message); }
        _s.AutoStartStream = AutoStreamSwitch.IsChecked == true;
        _s.HideWindowFromCapture = HideCaptureSwitch.IsChecked == true;
        bool wasDetailed = _s.DetailedLogs;
        _s.DetailedLogs = DetailedLogsSwitch.IsChecked == true;
        _s.Save();
        _engine.DetailedLogs = _s.DetailedLogs;
        if (wasDetailed != _s.DetailedLogs)
            Log.Info(_s.DetailedLogs ? "Journal détaillé activé (télémétrie toutes les 5 s)" : "Journal détaillé désactivé");
        ApplyWindowCaptureAffinity();
        UpdateStartupStateLabels();
    }

    private void CapturedApps_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyCapturedAppsFilter();
            Keyboard.ClearFocus();
        }
    }

    private void CapturedApps_Changed(object sender, RoutedEventArgs e) => ApplyCapturedAppsFilter();

    private void ApplyCapturedAppsFilter()
    {
        if (_loading) return;
        var val = (CapturedAppsBox.Text ?? "").Trim();
        if (string.Equals(val, _s.CapturedApps ?? "", StringComparison.Ordinal)) return;
        _s.CapturedApps = val;
        _s.Save();
        UpdateSystemSubtitle();
        ApplyAudioLive();
    }

    private void Identify_Click(object sender, RoutedEventArgs e)
    {
        foreach (var d in _displays) IdentifyOverlay.Flash(d);
    }

    private void RefreshNetworkInfo()
    {
        _localLanIp = Link.LinkDiscovery.GetPrimaryLanIp();
        _firewallAllowed = FirewallHelper.IsRuleInstalled();
        FirewallButton.Content = _firewallAllowed
            ? T("Pare-feu ✓", "Firewall ✓")
            : T("Pare-feu", "Firewall");
    }

    private async void Firewall_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        FirewallButton.IsEnabled = false;
        try
        {
            bool ok = await FirewallHelper.EnsureRulesAsync();
            RefreshNetworkInfo();
            UpdateUiState();
            if (ok)
            {
                ShowNotice(T("Pare-feu Windows configuré", "Windows Firewall configured"),
                    T("Ports UDP 47810–47813 et 47816 autorisés sur les réseaux privés et publics.",
                      "UDP ports 47810–47813 and 47816 allowed on Private and Public networks."),
                    showUpdateButton: false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Configuration pare-feu échouée", ex);
            ShowError(ex.Message);
        }
        finally
        {
            FirewallButton.IsEnabled = true;
        }
    }

    private void RefreshDisplays_Click(object sender, RoutedEventArgs e)
    {
        _loading = true;
        LoadDisplays();
        LoadAudioDevices();
        RefreshVbCableStatus();
        RefreshNetworkInfo();
        _loading = false;
        UpdateUiState();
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

    internal void ShowError(string message)
    {
        if (message != _lastLoggedError) Log.Warn("Affiché à l'utilisateur : " + message);
        _lastLoggedError = message;
        ErrorMessageText.Text = message;
        ErrorBar.Visibility = Visibility.Visible;
    }

    private void HideError() => ErrorBar.Visibility = Visibility.Collapsed;

    private void ErrorClose_Click(object sender, RoutedEventArgs e) => HideError();

    public void PrepareExit()
    {
        _exiting = true;
        CancelAutoStart();
        _saveTimer.Stop();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        StopPulseStoryboard();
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

    private const int WmNcHitTest = 0x0084;
    private const int HtClient = 1;

    private void InstallTitleBarHitTestHook()
    {
        if (_hwndSource != null) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(TitleBarNavHitTestHook);
    }

    private IntPtr TitleBarNavHitTestHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmNcHitTest || !TitleNavPanel.IsVisible)
            return IntPtr.Zero;

        try
        {
            if (PresentationSource.FromVisual(TitleNavPanel) == null)
                return IntPtr.Zero;

            long lp = lParam.ToInt64();
            int screenX = unchecked((short)(lp & 0xFFFF));
            int screenY = unchecked((short)((lp >> 16) & 0xFFFF));
            Point local = TitleNavPanel.PointFromScreen(new Point(screenX, screenY));
            if (new Rect(TitleNavPanel.RenderSize).Contains(local))
            {
                handled = true;
                return new IntPtr(HtClient);
            }
        }
        catch
        {
            // Fenêtre en cours de fermeture ou hors arbre visuel.
        }

        return IntPtr.Zero;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _hwndSource?.RemoveHook(TitleBarNavHitTestHook);
        _hwndSource = null;
        StopPulseStoryboard();
        base.OnClosed(e);
    }
}
