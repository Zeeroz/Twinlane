using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using Twinlane.Direct;

namespace Twinlane.Core;

public enum PcRole { Game, Stream }
public enum TransportMode { Direct, Ndi }

public sealed class AppSettings
{
    /// <summary>Mode de transport vidéo : Direct (GPU + UDP ~3–5 ms) ou NDI (DistroAV).</summary>
    public TransportMode Transport { get; set; } = TransportMode.Direct;
    public DirectVideoCodec DirectCodec { get; set; } = DirectVideoCodec.H264;
    /// <summary>Débit vidéo en mode Direct (Mbps sur réseau local).</summary>
    public int DirectBitrateMbps { get; set; } = 80;
    public int DirectPort { get; set; } = DirectProtocol.DefaultPort;
    /// <summary>Capture basse latence (évite le retard d'une image en mode NDI).</summary>
    public bool LowLatencyCapture { get; set; } = true;

    public string DisplayDeviceName { get; set; } = "";
    /// <summary>Hauteur cible (0 = native).</summary>
    public int TargetHeight { get; set; } = 1080;
    public int Fps { get; set; } = 60;
    public bool ShowCursor { get; set; } = true;

    public bool SystemAudio { get; set; } = true;
    public string SystemAudioDeviceId { get; set; } = "";
    public double SystemVolume { get; set; } = 1.0;
    /// <summary>Vide = tout le son du PC (sauf Twinlane). Sinon, liste d'exécutables séparés par virgule (ex. « cs2.exe, spotify.exe »).</summary>
    public string CapturedApps { get; set; } = "";
    /// <summary>Exclut la fenêtre Twinlane de la capture d'écran (WDA_EXCLUDEFROMCAPTURE).</summary>
    public bool HideWindowFromCapture { get; set; }

    public bool Microphone { get; set; }
    public string MicrophoneDeviceId { get; set; } = "";
    public double MicrophoneVolume { get; set; } = 1.0;

    public string SourceName { get; set; } = "Twinlane";
    /// <summary>Le micro part sur sa propre source NDI « Nom Micro » au lieu d'être mélangé au son du PC.</summary>
    public bool SeparateMicSource { get; set; } = true;

    /// <summary>Rôle de ce PC : PC de jeu (envoie l'image) ou PC de stream (renvoie son son au PC de jeu).</summary>
    public PcRole Role { get; set; } = PcRole.Game;

    // PC de jeu : retour du son du PC de stream dans le casque.
    public bool ReturnAudio { get; set; } = true;
    public string ReturnDeviceId { get; set; } = "";
    public double ReturnVolume { get; set; } = 1.0;
    /// <summary>PC de jeu : envoie le micro au PC de stream (pour Discord via VB-CABLE) quand celui-ci le demande.</summary>
    public bool ForwardMic { get; set; } = true;

    // PC de stream : partage de son son vers le PC de jeu.
    public bool ShareAudio { get; set; } = true;
    public double ShareVolume { get; set; } = 1.0;
    /// <summary>PC de stream : joue le micro du PC de jeu dans VB-CABLE (« CABLE Input »).</summary>
    public bool ReceiveMic { get; set; } = true;
    /// <summary>Sortie où jouer le micro du PC de jeu ("" = VB-CABLE détecté automatiquement).</summary>
    public string MicOutputDeviceId { get; set; } = "";
    public double MicLinkVolume { get; set; } = 1.0;
    /// <summary>PC de stream : sortie virtuelle où jouer le son du jeu pour un partage Discord sans OBS ("" = désactivé).</summary>
    public string GameAudioOutputDeviceId { get; set; } = "";

    /// <summary>PC de jeu : Twinlane passe derrière le jeu (GPU et processeur). Si le PC sature, c'est le flux qui saccade, pas le jeu.</summary>
    public bool GamePriority { get; set; } = true;

    /// <summary>Cherche une nouvelle version sur GitHub au lancement puis toutes les 6 h (rien n'est installé sans clic).</summary>
    public bool CheckUpdates { get; set; } = true;

    /// <summary>Langue de l'interface : "fr", "en" ou "" (automatique).</summary>
    public string Language { get; set; } = "";

    public bool AutoStartStream { get; set; }
    public bool StartMinimized { get; set; }
    public bool CloseToTray { get; set; } = true;
    /// <summary>Journalisation diagnostique approfondie (télémétrie CPU/GPU/réseau/audio toutes les 5 s).</summary>
    public bool DetailedLogs { get; set; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Twinlane");

    private static string LegacyFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FenixLink");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    /// <summary>Migre les réglages de l'ancien nom (%AppData%\FenixLink) au premier lancement de Twinlane.</summary>
    public static void MigrateLegacyIfNeeded()
    {
        try
        {
            if (Directory.Exists(Folder) || !Directory.Exists(LegacyFolder)) return;
            CopyDirectory(LegacyFolder, Folder);
        }
        catch { /* non bloquant */ }
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var dest = Path.Combine(destDir, Path.GetFileName(file));
            if (!File.Exists(dest)) File.Copy(file, dest);
        }
        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
        }
    }

    public static AppSettings Load()
    {
        MigrateLegacyIfNeeded();
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
                if (string.Equals(loaded.SourceName, "FenixLink", StringComparison.OrdinalIgnoreCase))
                    loaded.SourceName = "Twinlane";
                return loaded;
            }
        }
        catch { /* fichier corrompu : valeurs par défaut */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, true);
        }
        catch { /* non bloquant */ }
    }
}

/// <summary>Lancement automatique avec Windows (clé Run de l'utilisateur, sans droits admin).</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Twinlane";
    private const string LegacyValueName = "FenixLink";

    public static bool IsEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) is string || k?.GetValue(LegacyValueName) is string;
        }
    }

    public static void MigrateLegacyIfNeeded()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (k?.GetValue(LegacyValueName) is string)
            {
                k.DeleteValue(LegacyValueName, false);
                var exe = Environment.ProcessPath ?? "";
                if (!string.IsNullOrEmpty(exe))
                    k.SetValue(ValueName, $"\"{exe}\" --tray");
            }
        }
        catch { /* non bloquant */ }
    }

    public static void Set(bool enabled)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        k.DeleteValue(LegacyValueName, false);
        if (enabled)
        {
            var exe = Environment.ProcessPath ?? "";
            k.SetValue(ValueName, $"\"{exe}\" --tray");
        }
        else
        {
            k.DeleteValue(ValueName, false);
        }
    }
}
