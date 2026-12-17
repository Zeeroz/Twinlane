using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Win32;
using Twinlane.Util;
using static Twinlane.Util.Loc;

namespace Twinlane.Direct;

public enum VirtualCamState
{
    NotInstalled,
    Outdated,
    Installed,
    SourceMissing,
}

/// <summary>
/// Installe, met à jour ou désinstalle la caméra virtuelle DirectShow « Twinlane Camera »
/// (twinlane-cam.dll dans C:\ProgramData\Twinlane\, enregistrée via regsvr32).
/// Utilisable directement dans Discord, navigateurs, Zoom ou Teams sans ouvrir OBS.
/// </summary>
public static class VirtualCamInstaller
{
    private const string ResourceName = "Twinlane.Assets.native.twinlane-cam.dll";
    public const string DllFileName = "twinlane-cam.dll";
    public const string Clsid = "{7A4F2C10-5B3E-4D89-9E12-8C4A1F6D3B01}";

    public static string TargetDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Twinlane");

    public static string TargetPath => Path.Combine(TargetDir, DllFileName);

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

        string sibling = Path.Combine(AppContext.BaseDirectory, "native", DllFileName);
        if (File.Exists(sibling)) return File.ReadAllBytes(sibling);
        return null;
    }

    private static bool IsRegisteredInCom()
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{Clsid}\InprocServer32", writable: false);
            return key?.GetValue(null) is string path && !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    public static VirtualCamState GetState()
    {
        var bundled = LoadBundledDll();
        if (bundled == null || bundled.Length == 0) return VirtualCamState.SourceMissing;
        if (!File.Exists(TargetPath) || !IsRegisteredInCom()) return VirtualCamState.NotInstalled;

        try
        {
            byte[] h1 = SHA256.HashData(bundled);
            byte[] h2 = SHA256.HashData(File.ReadAllBytes(TargetPath));
            return h1.AsSpan().SequenceEqual(h2) ? VirtualCamState.Installed : VirtualCamState.Outdated;
        }
        catch
        {
            return VirtualCamState.Installed;
        }
    }

    /// <summary>Copie twinlane-cam.dll dans ProgramData\Twinlane et l'enregistre via regsvr32 (1 élévation UAC).</summary>
    public static Task<bool> InstallAsync() => Task.Run(() =>
    {
        var bytes = LoadBundledDll()
            ?? throw new FileNotFoundException(T("Caméra virtuelle introuvable dans cette build de Twinlane.", "Virtual camera DLL missing from this Twinlane build."));

        string tmp = Path.Combine(Path.GetTempPath(), $"twinlane-cam-{Environment.ProcessId}.dll");
        File.WriteAllBytes(tmp, bytes);
        try
        {
            string cmd =
                $"/c (if not exist \"{TargetDir}\" mkdir \"{TargetDir}\")" +
                $" && copy /Y \"{tmp}\" \"{TargetPath}\"" +
                $" && regsvr32 /s \"{TargetPath}\"";

            var psi = new ProcessStartInfo("cmd.exe", cmd)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using var p = Process.Start(psi)
                ?? throw new InvalidOperationException(T("Impossible de lancer l'enregistrement de la caméra.", "Could not launch camera registration."));
            p.WaitForExit(30_000);
            if (p.ExitCode != 0 || !IsRegisteredInCom() || GetState() != VirtualCamState.Installed)
                throw new InvalidOperationException(T("Impossible de mettre à jour Twinlane Camera : ferme complètement Discord (y compris dans la barre des tâches) et OBS, puis réessaie.",
                                                      "Could not update Twinlane Camera: fully close Discord (including from the system tray) and OBS, then try again."));

            Log.Info("Twinlane Camera enregistrée : " + TargetPath);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return false; // UAC annulé
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    });

    /// <summary>Désenregistre Twinlane Camera via regsvr32 /u et supprime la DLL.</summary>
    public static Task<bool> UninstallAsync() => Task.Run(() =>
    {
        string cmd = $"/c regsvr32 /u /s \"{TargetPath}\" & del /F /Q \"{TargetPath}\" 2>nul";
        var psi = new ProcessStartInfo("cmd.exe", cmd)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi);
            p?.WaitForExit(30_000);
            Log.Info("Twinlane Camera désinstallée.");
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return false;
        }
    });
}
