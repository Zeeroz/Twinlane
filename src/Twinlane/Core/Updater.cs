using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Twinlane.Util;
using static Twinlane.Util.Loc;

namespace Twinlane.Core;

/// <summary>Une version publiée sur GitHub (release stable ou preview).</summary>
public sealed record UpdateInfo(Version Version, string DisplayVersion, string Tag, string ExeUrl, string? Sha256Url, string PageUrl, string Notes, bool IsPrerelease);

/// <summary>
/// Mises à jour depuis les releases GitHub du projet.
/// La release doit contenir l'installeur (<c>Twinlane-*-Setup-x64.exe</c> ou <c>Twinlane-Setup.exe</c>) et son <c>.sha256</c> :
/// l'installateur est téléchargé, vérifié, puis lancé en mode silencieux ; il remplace Twinlane et le relance.
/// Rien n'est installé sans un clic de l'utilisateur, et jamais pendant un direct.
/// </summary>
public static class Updater
{
    /// <summary>Dépôt GitHub « propriétaire/nom ».</summary>
    public const string DefaultRepository = "Zeeroz/Twinlane";

    // Redirections réservées aux tests (serveur local qui imite l'API GitHub).
    public static string Repository => Environment.GetEnvironmentVariable("TWINLANE_UPDATE_REPO") ?? DefaultRepository;
    private static string ApiBase => Environment.GetEnvironmentVariable("TWINLANE_UPDATE_API") ?? "https://api.github.com";

    public static Version CurrentVersion { get; } =
        Assembly.GetExecutingAssembly().GetName().Version is { } v
            ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0))
            : new Version(0, 1, 0);

    public static string CurrentVersionString { get; } = ResolveInformationalVersion();

    public static bool IsCurrentPreview => CurrentVersionString.Contains('-', StringComparison.Ordinal);

    private static string ResolveInformationalVersion()
    {
        var raw = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            int plus = raw.IndexOf('+');
            return plus >= 0 ? raw[..plus] : raw;
        }
        return CurrentVersion.ToString();
    }

    public static bool IsConfigured => !Repository.StartsWith("OWNER/", StringComparison.Ordinal);

    private static HttpClient NewClient(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        // En-tête générique : aucune information personnelle n'est envoyée.
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Twinlane/{CurrentVersionString}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>La dernière version publiée si elle est plus récente, sinon null (inclut les previews si la build courante est une preview).</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return null;
        using var http = NewClient(TimeSpan.FromSeconds(15));
        using var resp = await http.GetAsync($"{ApiBase}/repos/{Repository}/releases?per_page=10", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode)
        {
            Log.Warn($"Vérification des mises à jour : HTTP {(int)resp.StatusCode}");
            return null;
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        UpdateInfo? best = null;
        string bestDisplay = CurrentVersionString;

        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
            bool pre = rel.TryGetProperty("prerelease", out var p) && p.GetBoolean();
            if (pre && !IsCurrentPreview) continue;

            var tag = rel.GetProperty("tag_name").GetString() ?? "";
            if (!TryParseSemVer(tag, out var ver, out var display)) continue;
            if (CompareSemVer(display, bestDisplay) <= 0) continue;

            string? exe = null, exeName = null, sha = null;
            if (rel.TryGetProperty("assets", out var assets))
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    var url = a.GetProperty("browser_download_url").GetString();
                    if (name.StartsWith("Twinlane", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                        name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                    {
                        exe = url;
                        exeName = name;
                    }
                }
                if (exeName != null)
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        var name = a.GetProperty("name").GetString() ?? "";
                        var url = a.GetProperty("browser_download_url").GetString();
                        if (string.Equals(name, exeName + ".sha256", StringComparison.OrdinalIgnoreCase))
                            sha = url;
                    }
                }
            }
            if (exe == null) continue;

            var page = rel.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
            var notes = rel.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            best = new UpdateInfo(ver, display, tag, exe, sha, page, notes, pre);
            bestDisplay = display;
        }

        return best;
    }

    internal static bool TryParseSemVer(string tag, out Version version, out string display)
    {
        var s = tag.Trim().TrimStart('v', 'V');
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        display = s;

        int dash = s.IndexOf('-');
        var core = dash >= 0 ? s[..dash] : s;
        if (Version.TryParse(core, out var v))
        {
            version = new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
            return true;
        }
        version = new Version(0, 0, 0);
        return false;
    }

    internal static int CompareSemVer(string a, string b)
    {
        TryParseSemVer(a, out var va, out var da);
        TryParseSemVer(b, out var vb, out var db);
        int cmp = va.CompareTo(vb);
        if (cmp != 0) return cmp;

        int ia = da.IndexOf('-');
        int ib = db.IndexOf('-');
        if (ia < 0 && ib < 0) return 0;
        if (ia < 0) return 1;  // stable > prerelease
        if (ib < 0) return -1; // prerelease < stable

        var pa = da[(ia + 1)..].Split('.');
        var pb = db[(ib + 1)..].Split('.');
        int n = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < n; i++)
        {
            if (i >= pa.Length) return -1;
            if (i >= pb.Length) return 1;
            bool na = int.TryParse(pa[i], out int xa);
            bool nb = int.TryParse(pb[i], out int xb);
            int c = na && nb ? xa.CompareTo(xb) : string.Compare(pa[i], pb[i], StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        return 0;
    }

    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Dossier temporaire des installateurs téléchargés.</summary>
    private static string DownloadFolder => Path.Combine(Path.GetTempPath(), "Twinlane-update");

    /// <summary>
    /// Télécharge l'installateur de la nouvelle version, vérifie son empreinte SHA-256, le lance en mode silencieux
    /// puis ferme Twinlane : l'installateur attend la fermeture, remplace les fichiers et relance Twinlane.
    /// Retourne seulement en cas d'échec (sinon l'application se ferme).
    /// </summary>
    public static async Task DownloadAndApplyAsync(UpdateInfo update, IProgress<string> progress, Func<bool> isStreaming, Action exitApp, CancellationToken ct = default)
    {
        var current = Environment.ProcessPath ?? "";
        if (!current.EndsWith("Twinlane.exe", StringComparison.OrdinalIgnoreCase) || current.Contains(Path.Combine("bin", "Debug"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("Mise à jour automatique indisponible pour une version de développement.", "Automatic updates are not available for a development build."));

        Directory.CreateDirectory(DownloadFolder);
        var newFile = Path.Combine(DownloadFolder, $"Twinlane-{update.DisplayVersion}-Setup-x64.exe");
        try { await DownloadAndCheckAsync(update, newFile, progress, ct); }
        catch
        {
            try { File.Delete(newFile); } catch { /* sera supprimé au prochain démarrage */ }
            throw;
        }

        // Un direct a pu être lancé pendant le téléchargement : on ne le coupe jamais.
        if (isStreaming())
            throw new InvalidOperationException(T("Un direct est en cours : relance la mise à jour quand il sera terminé.", "A stream is running: start the update again once it has ended."));

        // L'installateur (mode silencieux) attend que Twinlane soit fermé, installe au même endroit puis relance avec --updated.
        progress.Report(T("Installation…", "Installing…"));
        var args = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /twinlaneupdate=1 /LANG={(Loc.English ? "en" : "fr")}";
        Log.Info($"Mise à jour {CurrentVersionString} → {update.DisplayVersion} : lancement de l'installateur {newFile} {args}");
        Process.Start(new ProcessStartInfo(newFile, args) { UseShellExecute = true });
        Log.Flush();
        exitApp();
    }

    private static async Task DownloadAndCheckAsync(UpdateInfo update, string newFile, IProgress<string> progress, CancellationToken ct)
    {
        using var http = NewClient(TimeSpan.FromMinutes(10));
        progress.Report(T($"Téléchargement de la version {update.DisplayVersion}…", $"Downloading version {update.DisplayVersion}…"));
        Log.Info($"Mise à jour vers {update.Tag} : téléchargement {update.ExeUrl}");

        using (var resp = await http.GetAsync(update.ExeUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(newFile);
            var buffer = new byte[81920];
            long done = 0; int read, lastPct = -1;
            // Le délai du client HTTP ne couvre pas la lecture du fichier : sans celui-ci, une connexion figée bloquerait pour toujours.
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            async Task<int> ReadOrStall()
            {
                stall.CancelAfter(StallTimeout);
                try { return await src.ReadAsync(buffer, stall.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException(T("Le téléchargement ne répond plus. Vérifie ta connexion puis réessaie.", "The download stopped responding. Check your connection and try again."));
                }
            }
            while ((read = await ReadOrStall()) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0)
                {
                    int pct = (int)(done * 100 / total);
                    if (pct != lastPct && pct % 5 == 0) { lastPct = pct; progress.Report(T($"Téléchargement de la version {update.DisplayVersion}… {pct} %", $"Downloading version {update.DisplayVersion}… {pct}%")); }
                }
            }
        }

        progress.Report(T("Vérification du fichier…", "Checking the file…"));
        if (update.Sha256Url == null)
        {
            throw new InvalidOperationException(T("La release n'a pas d'empreinte SHA-256 : mise à jour refusée.", "The release has no SHA-256 checksum: update refused."));
        }
        var expected = (await http.GetStringAsync(update.Sha256Url, ct)).Trim().Split(' ', '\t', '\r', '\n')[0].ToLowerInvariant();
        string actual;
        await using (var f = File.OpenRead(newFile))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
        if (expected != actual)
        {
            Log.Error($"Empreinte invalide : attendue {expected}, obtenue {actual}");
            throw new InvalidOperationException(T("Le fichier téléchargé est corrompu (empreinte SHA-256 différente) : mise à jour annulée.",
                                                  "The downloaded file is corrupted (SHA-256 mismatch): update cancelled."));
        }
    }

    /// <summary>Au démarrage : supprime les installateurs téléchargés et les anciens fichiers temporaires.</summary>
    public static void CleanupOldVersion()
    {
        try
        {
            if (Directory.Exists(DownloadFolder))
                foreach (var f in Directory.GetFiles(DownloadFolder, "Twinlane*Setup*.exe"))
                    for (int i = 0; i < 10 && File.Exists(f); i++)
                    {
                        try { File.Delete(f); } catch { Thread.Sleep(300); }
                    }

            var dir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
            if (string.IsNullOrEmpty(dir)) return;
            foreach (var name in new[] { "Twinlane.old.exe", "Twinlane.new.exe" })
            {
                var f = Path.Combine(dir, name);
                if (File.Exists(f)) try { File.Delete(f); } catch { /* ignoré */ }
            }
        }
        catch { /* ignoré */ }
    }
}
