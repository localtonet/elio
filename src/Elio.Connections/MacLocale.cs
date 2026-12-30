using System.Globalization;

namespace Elio.Connections;

/// <summary>
/// The language a shell on a Mac is told. An app that was opened from the Dock is told none itself, and a shell started
/// like that takes each letter outside ASCII for a few that mean nothing: bash leaves them out of what is typed. The
/// terminal that comes with macOS fills this in as well.
/// </summary>
internal static class MacLocale
{
    private const string Folder = "/usr/share/locale/";

    /// <summary>Whether one of these says a language.</summary>
    public static bool Said(IReadOnlyDictionary<string, string> variables) =>
        new[] { "LC_ALL", "LC_CTYPE", "LANG" }.Any(name => variables.GetValueOrDefault(name) is { Length: > 0 });

    /// <summary>The variable to add to these. Null if they already say a language.</summary>
    public static (string Name, string Value)? Missing(IReadOnlyDictionary<string, string> variables) =>
        Missing(variables, CultureInfo.CurrentCulture, locale => Directory.Exists(Folder + locale));

    /// <param name="known">Whether macOS has this locale.</param>
    internal static (string Name, string Value)? Missing(IReadOnlyDictionary<string, string> variables, CultureInfo culture, Func<string, bool> known)
    {
        if (Said(variables)) return null;

        if (culture.Name.Length > 0)
        {
            // A Mac can be set to English in Turkey, which it has no locale for. The country the language is most used in
            // then stands in: a server the user goes on to is told the same, and more of them know that than a bare UTF-8.
            string language = culture.TwoLetterISOLanguageName;
            foreach (string name in (string[])[culture.Name, CultureInfo.CreateSpecificCulture(language).Name])
            {
                string locale = $"{language}_{name[(name.LastIndexOf('-') + 1)..]}.UTF-8";
                if (known(locale)) return ("LANG", locale);
            }
        }

        return ("LC_CTYPE", "UTF-8");
    }
}
