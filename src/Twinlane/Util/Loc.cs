using System;
using System.Globalization;
using System.Windows.Markup;
using Microsoft.Win32;

namespace Twinlane.Util;

/// <summary>
/// Langue de l'interface : français ou anglais, choisie au démarrage.
/// Les textes sont écrits par paires directement là où ils servent : <c>T("Hors ligne", "Offline")</c>.
/// Les journaux restent en français.
/// </summary>
public static class Loc
{
    public static bool English { get; private set; }

    /// <summary>"fr", "en", ou "" (langue de l'installateur, sinon celle de Windows).</summary>
    public static void Init(string? setting)
    {
        var lang = setting;
        if (string.IsNullOrEmpty(lang))
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Twinlane")
                           ?? Registry.CurrentUser.OpenSubKey(@"Software\FenixLink");
                lang = k?.GetValue("InstallerLanguage") as string;
            }
            catch { /* ignoré */ }
        }
        if (string.IsNullOrEmpty(lang)) lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        English = !lang.Equals("fr", StringComparison.OrdinalIgnoreCase);
    }

    public static string T(string fr, string en) => English ? en : fr;
}

/// <summary>Texte traduit dans le XAML : <c>{l:Tr 'Hors ligne', 'Offline'}</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension(string fr, string en) { Fr = fr; En = en; }

    [ConstructorArgument("fr")] public string Fr { get; set; }
    [ConstructorArgument("en")] public string En { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Fr, En);
}
