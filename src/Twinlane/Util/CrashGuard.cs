using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Twinlane.Util;

/// <summary>
/// Pendant un direct, un second processus Twinlane attend la fin du premier. Si celui-ci plante (pilote graphique, le plus souvent),
/// il le relance et le direct reprend. La relance intégrée à Windows ne convient pas : elle dépend du signalement d'erreurs,
/// souvent désactivé sur les PC de jeu.
/// </summary>
internal static class CrashGuard
{
    public const string Argument = "--guard";
    /// <summary>Un Twinlane qui plante dès le départ n'est pas relancé, sinon il planterait en boucle.</summary>
    private static readonly TimeSpan MinUptime = TimeSpan.FromSeconds(60);

    private const uint Synchronize = 0x00100000, QueryLimited = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr handle, out uint code);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr handle, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);

    private static readonly object Gate = new();
    private static Process? _guard;

    /// <summary>Lance ou arrête le gardien selon qu'un direct est en cours.</summary>
    public static void Set(bool streaming)
    {
        lock (Gate)
        {
            try
            {
                if (streaming)
                {
                    if (_guard is { HasExited: false } || Environment.ProcessPath is not { } exe) return;
                    _guard?.Dispose();
                    _guard = Process.Start(new ProcessStartInfo(exe, $"{Argument} {Environment.ProcessId}") { UseShellExecute = false, CreateNoWindow = true });
                }
                else if (_guard != null)
                {
                    if (!_guard.HasExited) _guard.Kill();
                    _guard.Dispose();
                    _guard = null;
                }
            }
            catch (Exception ex) { Log.WarnThrottled("guard", "Relance automatique indisponible : " + ex.Message, TimeSpan.FromMinutes(10)); }
        }
    }

    /// <summary>Code de fin d'un plantage (exception Windows ou .NET) ; une fermeture normale ou forcée par l'utilisateur donne 0 ou 1.</summary>
    internal static bool IsCrash(uint exitCode, TimeSpan uptime) => exitCode >= 0x80000000 && uptime >= MinUptime;

    /// <summary>Processus gardien : attend la fin de Twinlane et le relance s'il a planté.</summary>
    public static int Watch(string pidText)
    {
        if (!int.TryParse(pidText, out int pid) || Environment.ProcessPath is not { } exe) return 2;
        var handle = OpenProcess(Synchronize | QueryLimited, false, pid);
        if (handle == IntPtr.Zero) return 3;
        SetProcessWorkingSetSize(new IntPtr(-1), -1, -1); // il ne fait plus qu'attendre : la mémoire revient au jeu
        WaitForSingleObject(handle, 0xFFFFFFFF);
        if (!GetExitCodeProcess(handle, out uint code) || !GetProcessTimes(handle, out long created, out long exited, out _, out _)) return 4;
        if (!IsCrash(code, TimeSpan.FromTicks(exited - created))) return 0;
        Process.Start(new ProcessStartInfo(exe, $"--recover 0x{code:X8}") { UseShellExecute = false });
        return 1;
    }
}
