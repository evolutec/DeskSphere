using System.Globalization;

namespace DeskSphere.Core.Localization;

/// <summary>
/// Langues d'interface supportées par DeskSphere et résolution de la culture courante.
/// Ordre de priorité : préférence enregistrée (META « ui.language ») >
/// appsettings (« Ui:Language ») > culture d'interface Windows > anglais (repli neutre).
/// Les codes internes utilisés partout sont : fr, en, es, zh-Hans, ar.
/// </summary>
public static class AppCulture
{
    public const string French = "fr";
    public const string English = "en";
    public const string Spanish = "es";
    public const string ChineseSimplified = "zh-Hans";
    public const string Arabic = "ar";

    /// <summary>Langues proposées dans le sélecteur (code + nom natif, invariant quelle que soit la langue courante).</summary>
    public static readonly IReadOnlyList<(string Code, string NativeName)> Supported =
    [
        (French, "Français"),
        (English, "English"),
        (Spanish, "Español"),
        (ChineseSimplified, "简体中文"),
        (Arabic, "العربية"),
    ];

    /// <summary>Ramène un nom de culture quelconque (« fr-FR », « zh-CN », « ar-EG »…) au code supporté, ou null si non pris en charge.</summary>
    public static string? Normalize(string? cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName)) return null;
        string name = cultureName.Trim().Replace('_', '-');
        string main = name.Split('-')[0].ToLowerInvariant();
        return main switch
        {
            "fr" => French,
            "en" => English,
            "es" => Spanish,
            // Tout chinois (simplifié ou traditionnel) retombe sur le satellite zh-Hans :
            // c'est la seule traduction chinoise fournie.
            "zh" => ChineseSimplified,
            "ar" => Arabic,
            _ => null,
        };
    }

    /// <summary>Résout la langue courante selon la priorité documentée ; repli final : anglais.</summary>
    public static string Resolve(string? storedPreference, string? configured, string? systemCultureName)
        => Normalize(storedPreference)
           ?? Normalize(configured)
           ?? Normalize(systemCultureName)
           ?? English;

    public static string Resolve(string? storedPreference, string? configured)
        => Resolve(storedPreference, configured, CultureInfo.CurrentUICulture.Name);

    /// <summary>Vrai pour les cultures écrites de droite à gauche (arabe ; hébreu/persan si ajoutés un jour).</summary>
    public static bool IsRightToLeft(string? cultureCode)
        => Normalize(cultureCode) is Arabic;
}
