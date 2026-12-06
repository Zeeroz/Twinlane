using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FenixLink.Util;
using static FenixLink.Util.Loc;

namespace FenixLink.Core;

/// <summary>Une version publiée sur GitHub.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string ExeUrl, string? Sha256Url, string PageUrl, string Notes);

/// <summary>
/// Mises à jour depuis les releases GitHub du projet.
/// La release doit contenir <c>FenixLink-Setup.exe</c> et <c>FenixLink-Setup.exe.sha256</c> (produits par build.ps1) :
/// l'installateur est téléchargé, vérifié, puis lancé en mode silencieux ; il remplace FenixLink et le relance.
/// Rien n'est installé sans un clic de l'utilisateur, et jamais pendant un direct.
/// </summary>
public static class Updater
{
    /// <summary>Dépôt GitHub « propriétaire/nom ».</summary>
    public const string DefaultRepository = "Zeeroz/FenixLink";

    /// <summary>Nom de l'installateur dans les releases.</summary>
    public const string SetupAsset = "FenixLink-Setup.exe";

    // Redirections réservées aux tests (serveur local qui imite l'API GitHub).
    public static string Repository => Environment.GetEnvironmentVariable("FENIXLINK_UPDATE_REPO") ?? DefaultRepository;
    private static string ApiBase => Environment.GetEnvironmentVariable("FENIXLINK_UPDATE_API") ?? "https://api.github.com";

    public static Version CurrentVersion { get; } =
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : new Version(1, 0, 0);

    public static bool IsConfigured => !Repository.StartsWith("OWNER/", StringComparison.Ordinal);

    private static HttpClient NewClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        // En-tête générique : aucune information personnelle n'est envoyée.
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"FenixLink/{CurrentVersion}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>La dernière version publiée si elle est plus récente, sinon null.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return null;
        using var http = NewClient(TimeSpan.FromSeconds(15));
        using var resp = await http.GetAsync($"{ApiBase}/repos/{Repository}/releases/latest", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // aucune release publiée pour l'instant
        if (!resp.IsSuccessStatusCode)
        {
            Log.Warn($"Vérification des mises à jour : HTTP {(int)resp.StatusCode}");
            return null;
        }
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.GetBoolean()) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.GetBoolean()) return null;

        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!TryParseVersion(tag, out var version) || version <= CurrentVersion) return null;

        string? exe = null, sha = null;
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString();
            var url = a.GetProperty("browser_download_url").GetString();
            if (string.Equals(name, SetupAsset, StringComparison.OrdinalIgnoreCase)) exe = url;
            else if (string.Equals(name, SetupAsset + ".sha256", StringComparison.OrdinalIgnoreCase)) sha = url;
        }
        if (exe == null) { Log.Warn($"Release {tag} sans {SetupAsset}"); return null; }

        var page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        return new UpdateInfo(version, tag, exe, sha, page, notes);
    }

    internal static bool TryParseVersion(string tag, out Version version)
    {
        var s = tag.Trim().TrimStart('v', 'V');
        int dash = s.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0) s = s[..dash];
        if (Version.TryParse(s, out var v))
        {
            version = new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
            return true;
        }
        version = new Version(0, 0, 0);
        return false;
    }

    /// <summary>Dossier temporaire des installateurs téléchargés.</summary>
    private static string DownloadFolder => Path.Combine(Path.GetTempPath(), "FenixLink-update");

    /// <summary>
    /// Télécharge l'installateur de la nouvelle version, vérifie son empreinte SHA-256, le lance en mode silencieux
    /// puis ferme FenixLink : l'installateur attend la fermeture, remplace les fichiers et relance FenixLink.
    /// Retourne seulement en cas d'échec (sinon l'application se ferme).
    /// </summary>
    public static async Task DownloadAndApplyAsync(UpdateInfo update, IProgress<string> progress, Action exitApp, CancellationToken ct = default)
    {
        var current = Environment.ProcessPath ?? "";
        if (!current.EndsWith("FenixLink.exe", StringComparison.OrdinalIgnoreCase) || current.Contains(Path.Combine("bin", "Debug"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("Mise à jour automatique indisponible pour une version de développement.", "Automatic updates are not available for a development build."));

        Directory.CreateDirectory(DownloadFolder);
        var newFile = Path.Combine(DownloadFolder, $"FenixLink-Setup-{update.Version}.exe");

        using var http = NewClient(TimeSpan.FromMinutes(10));
        progress.Report(T($"Téléchargement de la version {update.Version}…", $"Downloading version {update.Version}…"));
        Log.Info($"Mise à jour vers {update.Tag} : téléchargement {update.ExeUrl}");

        using (var resp = await http.GetAsync(update.ExeUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(newFile);
            var buffer = new byte[81920];
            long done = 0; int read, lastPct = -1;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0)
                {
                    int pct = (int)(done * 100 / total);
                    if (pct != lastPct && pct % 5 == 0) { lastPct = pct; progress.Report(T($"Téléchargement de la version {update.Version}… {pct} %", $"Downloading version {update.Version}… {pct}%")); }
                }
            }
        }

        progress.Report(T("Vérification du fichier…", "Checking the file…"));
        if (update.Sha256Url == null)
        {
            File.Delete(newFile);
            throw new InvalidOperationException(T("La release n'a pas d'empreinte SHA-256 : mise à jour refusée.", "The release has no SHA-256 checksum: update refused."));
        }
        var expected = (await http.GetStringAsync(update.Sha256Url, ct)).Trim().Split(' ', '\t', '\r', '\n')[0].ToLowerInvariant();
        string actual;
        await using (var f = File.OpenRead(newFile))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
        if (expected != actual)
        {
            File.Delete(newFile);
            Log.Error($"Empreinte invalide : attendue {expected}, obtenue {actual}");
            throw new InvalidOperationException(T("Le fichier téléchargé est corrompu (empreinte SHA-256 différente) : mise à jour annulée.",
                                                  "The downloaded file is corrupted (SHA-256 mismatch): update cancelled."));
        }

        // L'installateur (mode silencieux) attend que FenixLink soit fermé, installe au même endroit puis relance avec --updated.
        progress.Report(T("Installation…", "Installing…"));
        var args = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /fenixupdate=1 /LANG={(Loc.English ? "en" : "fr")}";
        Log.Info($"Mise à jour {CurrentVersion} → {update.Version} : lancement de l'installateur {newFile} {args}");
        Process.Start(new ProcessStartInfo(newFile, args) { UseShellExecute = true });
        Log.Flush();
        exitApp();
    }

    /// <summary>Au démarrage : supprime les installateurs téléchargés et l'ancienne version laissée par la 1.1.0 portable.</summary>
    public static void CleanupOldVersion()
    {
        try
        {
            if (Directory.Exists(DownloadFolder))
                foreach (var f in Directory.GetFiles(DownloadFolder, "FenixLink-Setup-*.exe"))
                    for (int i = 0; i < 10 && File.Exists(f); i++)
                    {
                        try { File.Delete(f); } catch { Thread.Sleep(300); }
                    }

            var dir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
            if (string.IsNullOrEmpty(dir)) return;
            foreach (var name in new[] { "FenixLink.old.exe", "FenixLink.new.exe" })
            {
                var f = Path.Combine(dir, name);
                if (File.Exists(f)) try { File.Delete(f); } catch { /* ignoré */ }
            }
        }
        catch { /* ignoré */ }
    }
}
