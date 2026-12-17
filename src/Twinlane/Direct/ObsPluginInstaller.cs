using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Twinlane.Util;

namespace Twinlane.Direct;

public enum ObsPluginState
{
    NotInstalled,
    Outdated,
    Installed,
    SourceMissing,
}

/// <summary>
/// Détecte et installe en un clic le plugin OBS natif « twinlane-obs.dll » (D3D11VA Zero-Copy)
/// dans C:\ProgramData\obs-studio\plugins\twinlane-obs\bin\64bit\twinlane-obs.dll,
/// en remplaçant l'ancien plugin fenixlink-obs.dll si présent.
/// </summary>
public static class ObsPluginInstaller
{
    private const string ResourceName = "Twinlane.Assets.obs-plugin.twinlane-obs.dll";
    public const string PluginFileName = "twinlane-obs.dll";

    public static string TargetDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "obs-studio", "plugins", "twinlane-obs", "bin", "64bit");

    public static string TargetPath => Path.Combine(TargetDir, PluginFileName);

    private static string LegacyPluginRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "obs-studio", "plugins", "fenixlink-obs");

    public static bool IsObsInstalled()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return File.Exists(Path.Combine(pf, "obs-studio", "bin", "64bit", "obs64.exe"))
               || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "obs-studio"));
    }

    private static byte[]? LoadBundledDll()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(ResourceName);
        if (stream != null)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        // Repli : fichier à côté de l'exécutable (utile en développement).
        string sibling = Path.Combine(AppContext.BaseDirectory, "obs-plugin", PluginFileName);
        if (File.Exists(sibling)) return File.ReadAllBytes(sibling);
        return null;
    }

    public static ObsPluginState GetState()
    {
        var bundled = LoadBundledDll();
        if (bundled == null || bundled.Length == 0) return ObsPluginState.SourceMissing;
        if (!File.Exists(TargetPath)) return ObsPluginState.NotInstalled;

        try
        {
            byte[] h1 = SHA256.HashData(bundled);
            byte[] h2 = SHA256.HashData(File.ReadAllBytes(TargetPath));
            return h1.AsSpan().SequenceEqual(h2) ? ObsPluginState.Installed : ObsPluginState.Outdated;
        }
        catch
        {
            return ObsPluginState.Installed;
        }
    }

    public static bool IsObsRunning() =>
        Process.GetProcessesByName("obs64").Length > 0 || Process.GetProcessesByName("obs32").Length > 0;

    /// <summary>Installe ou met à jour twinlane-obs.dll dans le dossier plugins d'OBS Studio.</summary>
    public static Task InstallAsync() => Task.Run(() =>
    {
        var bytes = LoadBundledDll()
            ?? throw new FileNotFoundException("Plugin OBS introuvable dans cette build de Twinlane.");

        try
        {
            Directory.CreateDirectory(TargetDir);
            File.WriteAllBytes(TargetPath, bytes);
            if (Directory.Exists(LegacyPluginRoot))
            {
                try { Directory.Delete(LegacyPluginRoot, recursive: true); } catch { /* nettoyé au prochain démarrage ou via élévation */ }
            }
            Log.Info("Plugin OBS installé directement dans " + TargetPath);
            return;
        }
        catch (UnauthorizedAccessException)
        {
            // ProgramData peut nécessiter l'élévation UAC : copie via un petit cmd élevé.
        }
        catch (IOException) when (IsObsRunning())
        {
            throw new IOException("Ferme OBS Studio avant de mettre à jour le plugin Twinlane.");
        }

        string tmp = Path.Combine(Path.GetTempPath(), $"twinlane-obs-{Environment.ProcessId}.dll");
        File.WriteAllBytes(tmp, bytes);
        try
        {
            string cleanupLegacy = Directory.Exists(LegacyPluginRoot)
                ? $" && (rmdir /S /Q \"{LegacyPluginRoot}\" 2>nul || ver >nul)"
                : "";
            var psi = new ProcessStartInfo("cmd.exe",
                $"/c (if not exist \"{TargetDir}\" mkdir \"{TargetDir}\") && copy /Y \"{tmp}\" \"{TargetPath}\"{cleanupLegacy}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Impossible de lancer l'installation.");
            p.WaitForExit(30_000);
            if (p.ExitCode != 0 || GetState() != ObsPluginState.Installed)
                throw new InvalidOperationException("La copie du plugin OBS a échoué (ferme OBS si le fichier est verrouillé).");
            Log.Info("Plugin OBS installé (avec élévation) dans " + TargetPath);
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* ignoré */ }
        }
    });
}
