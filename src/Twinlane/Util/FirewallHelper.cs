using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Win32;
using static Twinlane.Util.Loc;

namespace Twinlane.Util;

/// <summary>
/// Vérifie et autorise les ports UDP locaux de Twinlane (47810–47812 et 47816) dans le pare-feu Windows Defender
/// sur les profils Privé, Public et Domaine (une seule élévation UAC à la demande).
/// </summary>
public static class FirewallHelper
{
    public const string RuleName = "Twinlane (LAN UDP)";
    private const string RulesKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    /// <summary>True si la règle entrante UDP 47810–47812, 47816 est présente et active (lecture sans droits admin).</summary>
    public static bool IsRuleInstalled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(RulesKey, writable: false);
            if (key == null) return false;
            string needle = $"Name={RuleName}|";
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is not string val) continue;
                if (val.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                    val.Contains("Active=TRUE", StringComparison.OrdinalIgnoreCase) &&
                    val.Contains("Action=Allow", StringComparison.OrdinalIgnoreCase) &&
                    val.Contains("Dir=In", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Clé inaccessible : on laisse le bouton disponible.
        }
        return false;
    }

    /// <summary>Ajoute (ou met à jour) la règle entrante Pare-feu Windows via UAC. Retourne false si l'utilisateur annule UAC.</summary>
    public static Task<bool> EnsureRulesAsync() => Task.Run(() =>
    {
        string cmd =
            $"/c netsh advfirewall firewall delete rule name=\"{RuleName}\" >nul 2>&1" +
            $" & netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=UDP localport=47810-47812,47816 profile=any enable=yes";

        var psi = new ProcessStartInfo("cmd.exe", cmd)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        try
        {
            using var p = Process.Start(psi)
                ?? throw new InvalidOperationException(T("Impossible de lancer la configuration du pare-feu.", "Could not start firewall configuration."));
            p.WaitForExit(30_000);
            if (p.ExitCode != 0)
                throw new InvalidOperationException(T("La configuration du pare-feu Windows a échoué.", "Windows Firewall configuration failed."));

            Log.Info("Pare-feu Windows configuré : " + RuleName + " (UDP 47810-47812, 47816, tous profils)");
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // L'utilisateur a annulé la fenêtre UAC.
            return false;
        }
    });
}
