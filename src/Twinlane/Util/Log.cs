using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Twinlane.Util;

/// <summary>
/// Journal de diagnostic dans %AppData%\Twinlane\logs, un fichier par jour, 7 jours gardés.
/// L'écriture se fait sur un thread à part, en basse priorité : un appel à <see cref="Info"/>
/// ne fait que poser une ligne dans une file, sans jamais toucher au disque depuis la capture ou l'audio.
/// </summary>
internal static class Log
{
    private const int KeepDays = 7;
    private const long MaxBytesPerDay = 10 * 1024 * 1024;

    private static readonly BlockingCollection<string> Queue = new(new ConcurrentQueue<string>(), 10_000);
    private static Thread? _writer;
    private static readonly ConcurrentDictionary<string, DateTime> LastSeen = new();
    private static readonly string UserProfileDir =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');

    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Twinlane", "logs");

    public static string CurrentFile => Path.Combine(Folder, $"twinlane-{DateTime.Now:yyyy-MM-dd}.log");

    public static void Start()
    {
        if (_writer != null) return;
        try
        {
            Directory.CreateDirectory(Folder);
            foreach (var f in Directory.GetFiles(Folder, "twinlane-*.log")
                         .Where(f => File.GetLastWriteTime(f) < DateTime.Now.AddDays(-KeepDays)))
                File.Delete(f);
        }
        catch { /* journal facultatif */ }

        _writer = new Thread(Write) { IsBackground = true, Name = "Twinlane journal", Priority = ThreadPriority.BelowNormal };
        _writer.Start();
    }

    public static void Info(string message) => Add("INFO ", message);
    public static void Warn(string message) => Add("WARN ", message);
    public static void Error(string message, Exception? ex = null) => Add("ERROR", ex == null ? message : message + " : " + ex);

    /// <summary>Comme <see cref="Warn"/>, mais au plus une fois par <paramref name="every"/> pour une même clé (erreurs répétitives).</summary>
    public static void WarnThrottled(string key, string message, TimeSpan every)
    {
        var now = DateTime.UtcNow;
        if (LastSeen.TryGetValue(key, out var last) && now - last < every) return;
        LastSeen[key] = now;
        Warn(message);
    }

    internal static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(UserProfileDir)) return text;
        return text.Replace(UserProfileDir, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
    }

    private static void Add(string level, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {level} [{Thread.CurrentThread.Name ?? Environment.CurrentManagedThreadId.ToString()}] {Sanitize(message)}";
        Queue.TryAdd(line); // file pleine : on perd la ligne plutôt que de bloquer
    }

    /// <summary>Attend que les lignes en attente soient écrites (avant de quitter).</summary>
    public static void Flush(int timeoutMs = 1000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Queue.Count > 0 && sw.ElapsedMilliseconds < timeoutMs) Thread.Sleep(20);
    }

    private static void Write()
    {
        var sb = new StringBuilder();
        foreach (var first in Queue.GetConsumingEnumerable())
        {
            sb.Clear().AppendLine(first);
            while (sb.Length < 64 * 1024 && Queue.TryTake(out var more)) sb.AppendLine(more);
            try
            {
                var file = CurrentFile;
                if (File.Exists(file) && new FileInfo(file).Length > MaxBytesPerDay) continue;
                File.AppendAllText(file, sb.ToString(), Encoding.UTF8);
            }
            catch { /* disque plein, droits… : on continue sans journal */ }
        }
    }
}
