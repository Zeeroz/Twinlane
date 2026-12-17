using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Twinlane.Util;

using static Twinlane.Util.Loc;

namespace Twinlane.Audio;

/// <summary>
/// Installe VB-CABLE (donationware de VB-Audio, www.vb-cable.com) en un clic :
/// téléchargement du paquet officiel tel quel, vérification de la signature, installation.
/// La licence VB-Audio autorise ce déploiement à condition de citer l'origine et le modèle donationware.
/// </summary>
internal static class VbCableInstaller
{
    public const string PageUrl = "https://vb-audio.com/Cable/";
    private const string FallbackZipUrl = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip";
    private const string HiFiFallbackZipUrl = "https://download.vb-audio.com/Download_CABLE/HiFiCableAsioBridgeSetup_v1007.zip";
    private static readonly Regex ZipLink = new(@"https://download\.vb-audio\.com/Download_CABLE/VBCABLE_Driver_Pack\d+\.zip", RegexOptions.IgnoreCase);
    private static readonly Regex HiFiZipFile = new(@"HiFiCableAsioBridgeSetup_v\d+\.zip", RegexOptions.IgnoreCase);

    public enum Result { Installed, InstallerOpened, Cancelled }

    /// <summary>Télécharge, vérifie et installe. <paramref name="progress"/> reçoit des messages courts.</summary>
    public static async Task<Result> InstallAsync(IProgress<string> progress, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Twinlane");

        progress.Report(T("Téléchargement de VB-CABLE…", "Downloading VB-CABLE…"));
        string zipUrl = FallbackZipUrl;
        try
        {
            // Toujours le paquet le plus récent publié sur la page officielle.
            var page = await http.GetStringAsync(PageUrl, ct);
            var m = ZipLink.Match(page);
            if (m.Success) zipUrl = m.Value;
        }
        catch when (!ct.IsCancellationRequested) { /* page indisponible : lien connu */ }

        var dir = Path.Combine(Path.GetTempPath(), "Twinlane", "vbcable-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, "pack.zip");
        await using (var s = await http.GetStreamAsync(zipUrl, ct))
        await using (var f = File.Create(zip))
            await s.CopyToAsync(f, ct);

        var extract = Path.Combine(dir, "pack");
        ZipFile.ExtractToDirectory(zip, extract);
        Log.Info("VB-CABLE : paquet " + zipUrl);
        var setup = PickSetup(extract) ?? throw new InvalidOperationException("Programme d'installation introuvable dans le paquet VB-CABLE.");

        progress.Report(T("Vérification de la signature…", "Checking the signature…"));
        VerifySignature(setup);

        progress.Report(T("Installation de VB-CABLE (accepte la demande de Windows)…", "Installing VB-CABLE (accept the Windows prompt)…"));
        try
        {
            // Installation silencieuse ; si le câble n'apparaît pas, on ouvre l'installateur normal.
            if (await RunElevatedAsync(setup, "-i -h", ct) && await WaitForCableAsync(TimeSpan.FromSeconds(15), ct))
                return Result.Installed;

            progress.Report(T("Clique sur « Install Driver » dans la fenêtre VB-CABLE…", "Click “Install Driver” in the VB-CABLE window…"));
            await RunElevatedAsync(setup, "", ct);
            return await WaitForCableAsync(TimeSpan.FromSeconds(10), ct) ? Result.Installed : Result.InstallerOpened;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // l'utilisateur a refusé l'élévation
        {
            return Result.Cancelled;
        }
    }

    /// <summary>Télécharge, vérifie la signature VB-Audio et installe le 2e câble gratuit Hi-Fi Cable.</summary>
    public static async Task<Result> InstallHiFiCableAsync(IProgress<string> progress, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Twinlane");

        progress.Report(T("Téléchargement de Hi-Fi Cable…", "Downloading Hi-Fi Cable…"));
        string zipUrl = HiFiFallbackZipUrl;
        try
        {
            var page = await http.GetStringAsync(PageUrl, ct);
            var m = HiFiZipFile.Match(page);
            if (m.Success) zipUrl = "https://download.vb-audio.com/Download_CABLE/" + m.Value;
        }
        catch when (!ct.IsCancellationRequested) { /* page indisponible : lien connu */ }

        var dir = Path.Combine(Path.GetTempPath(), "Twinlane", "hificable-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, "hifi.zip");
        try
        {
            await using var s = await http.GetStreamAsync(zipUrl, ct);
            await using var f = File.Create(zip);
            await s.CopyToAsync(f, ct);
        }
        catch when (!ct.IsCancellationRequested && zipUrl != HiFiFallbackZipUrl)
        {
            await using var s = await http.GetStreamAsync(HiFiFallbackZipUrl, ct);
            await using var f = File.Create(zip);
            await s.CopyToAsync(f, ct);
            zipUrl = HiFiFallbackZipUrl;
        }

        var extract = Path.Combine(dir, "pack");
        ZipFile.ExtractToDirectory(zip, extract);
        Log.Info("Hi-Fi Cable : paquet " + zipUrl);
        var setup = Directory.GetFiles(extract, "HiFiCable*Setup*.exe", SearchOption.AllDirectories).FirstOrDefault()
                 ?? Directory.GetFiles(extract, "*.exe", SearchOption.AllDirectories).FirstOrDefault()
                 ?? throw new InvalidOperationException(T("Programme d'installation introuvable dans le paquet Hi-Fi Cable.", "Installer not found inside the Hi-Fi Cable package."));

        progress.Report(T("Vérification de la signature…", "Checking the signature…"));
        VerifySignature(setup);

        progress.Report(T("Installation de Hi-Fi Cable (accepte la demande de Windows)…", "Installing Hi-Fi Cable (accept the Windows prompt)…"));
        try
        {
            if (await RunElevatedAsync(setup, "-i -h", ct) && await WaitForHiFiCableAsync(TimeSpan.FromSeconds(15), ct))
                return Result.Installed;

            progress.Report(T("Clique sur « Install » dans la fenêtre Hi-Fi Cable…", "Click “Install” in the Hi-Fi Cable window…"));
            await RunElevatedAsync(setup, "", ct);
            return await WaitForHiFiCableAsync(TimeSpan.FromSeconds(10), ct) ? Result.Installed : Result.InstallerOpened;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return Result.Cancelled;
        }
    }

    private static string? PickSetup(string folder)
    {
        var exes = Directory.GetFiles(folder, "VBCABLE_Setup*.exe", SearchOption.AllDirectories);
        string arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            _ => "",
        };
        return exes.FirstOrDefault(e => arch != "" && Path.GetFileNameWithoutExtension(e).EndsWith(arch, StringComparison.OrdinalIgnoreCase))
               ?? exes.FirstOrDefault(e => Environment.Is64BitOperatingSystem && e.Contains("x64", StringComparison.OrdinalIgnoreCase))
               ?? exes.FirstOrDefault();
    }

    private static async Task<bool> RunElevatedAsync(string exe, string args, CancellationToken ct)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        });
        if (p == null) return false;
        await p.WaitForExitAsync(ct);
        return true;
    }

    private static async Task<bool> WaitForCableAsync(TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            using (var d = AudioDevices.FindVbCable()) if (d != null) return true;
            await Task.Delay(1000, ct);
        }
        return false;
    }

    private static async Task<bool> WaitForHiFiCableAsync(TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            using (var d = AudioDevices.FindHiFiCable()) if (d != null) return true;
            await Task.Delay(1000, ct);
        }
        return false;
    }

    /// <summary>Refuse de lancer en administrateur un fichier qui ne serait pas signé par VB-Audio.</summary>
    internal static void VerifySignature(string file)
    {
        if (!IsTrusted(file)) throw new InvalidOperationException(T("Signature du programme VB-CABLE invalide : installation annulée.", "Invalid VB-CABLE installer signature: installation cancelled."));
        string subject;
        try
        {
#pragma warning disable SYSLIB0057
            subject = X509Certificate.CreateFromSignedFile(file).Subject;
#pragma warning restore SYSLIB0057
        }
        catch { throw new InvalidOperationException(T("Programme VB-CABLE non signé : installation annulée.", "VB-CABLE installer is not signed: installation cancelled.")); }
        if (!subject.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) && !subject.Contains("Burel", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("Le programme VB-CABLE n'est pas signé par VB-Audio (", "The VB-CABLE installer is not signed by VB-Audio (") + subject + T(") : installation annulée.", "): installation cancelled."));
    }

    // WinVerifyTrust : chaîne de certificats valide et fichier intact.
    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData, pSIPClientData;
        public uint dwUIChoice, fdwRevocationChecks, dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData, pwszURLReference;
        public uint dwProvFlags, dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

    private static bool IsTrusted(string file)
    {
        var path = Marshal.StringToCoTaskMemUni(file);
        var fileInfo = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        var pFile = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,      // WTD_UI_NONE
                dwUnionChoice = 1,   // WTD_CHOICE_FILE
                pFile = pFile,
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data) == 0;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pFile);
            Marshal.FreeCoTaskMem(path);
        }
    }
}
