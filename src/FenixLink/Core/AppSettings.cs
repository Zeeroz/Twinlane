using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

using FenixLink.Direct;

namespace FenixLink.Core;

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

    public bool Microphone { get; set; }
    public string MicrophoneDeviceId { get; set; } = "";
    public double MicrophoneVolume { get; set; } = 1.0;

    public string SourceName { get; set; } = "FenixLink";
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

    /// <summary>PC de jeu : FenixLink passe derrière le jeu (GPU et processeur). Si le PC sature, c'est le flux qui saccade, pas le jeu.</summary>
    public bool GamePriority { get; set; } = true;

    /// <summary>Cherche une nouvelle version sur GitHub au lancement puis toutes les 6 h (rien n'est installé sans clic).</summary>
    public bool CheckUpdates { get; set; } = true;

    /// <summary>Langue de l'interface : "fr", "en" ou "" (automatique).</summary>
    public string Language { get; set; } = "";

    public bool AutoStartStream { get; set; }
    public bool StartMinimized { get; set; }
    public bool CloseToTray { get; set; } = true;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FenixLink");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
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
    private const string ValueName = "FenixLink";

    public static bool IsEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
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
