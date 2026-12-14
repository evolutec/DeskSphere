using System;
using System.ComponentModel;
using System.Globalization;
using System.Resources;
using System.Threading;
using DeskSphere.Core.Localization;

namespace DeskSphere.App.Localization;

/// <summary>
/// Accès aux chaînes traduites (fichiers Strings*.resx, satellites de culture).
/// Le fichier neutre (Strings.resx) est l'anglais ; fr/es/zh-Hans/ar sont des satellites.
/// En cas de clé absente dans la culture courante, ResourceManager retombe sur le neutre,
/// puis <see cref="Get"/> retombe sur la clé elle-même (visible en test, journalisée).
/// </summary>
public static class Loc
{
    private static readonly ResourceManager ResourceManager =
        new("DeskSphere.App.Localization.Strings", typeof(Loc).Assembly);

    /// <summary>Code de langue courant (fr, en, es, zh-Hans, ar).</summary>
    public static string Current { get; private set; } = AppCulture.English;

    /// <summary>Déclenché après chaque changement de langue (les bindings XAML se rafraîchissent via <see cref="LocStrings"/>).</summary>
    public static event EventHandler? LanguageChanged;

    public static bool IsRightToLeft => AppCulture.IsRightToLeft(Current);

    /// <summary>Applique une langue : cultures du thread courant + par défaut, notification des bindings.</summary>
    public static void SetLanguage(string? cultureCode)
    {
        string code = AppCulture.Normalize(cultureCode) ?? AppCulture.English;
        var culture = new CultureInfo(code);
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        bool changed = !string.Equals(Current, code, StringComparison.Ordinal);
        Current = code;
        LocStrings.Instance.RefreshAll();
        if (changed) LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string Get(string key)
    {
        string? value = ResourceManager.GetString(key, CultureInfo.CurrentUICulture);
        if (value is not null) return value;
        // Dernier filet : la culture d'origine de l'application (français historique).
        if (!string.Equals(Current, AppCulture.French, StringComparison.Ordinal))
            value = ResourceManager.GetString(key, new CultureInfo(AppCulture.French));
        if (value is not null) return value;
        DeskSphere.Core.FileLog.Write("i18n", $"Clé de traduction absente : {key} (culture {Current})");
        return key;
    }

    /// <summary>Chaîne formatée avec la culture courante ({0}, {1}…). En cas d'erreur de format, renvoie le patron brut.</summary>
    public static string Format(string key, params object?[] args)
    {
        string pattern = Get(key);
        try { return string.Format(CultureInfo.CurrentCulture, pattern, args); }
        catch (FormatException) { return pattern; }
    }
}

/// <summary>
/// Source de binding XAML ({loc:Loc Key=...}). Indexeur + notification « tous » :
/// à chaque changement de langue, <see cref="RefreshAll"/> invalide l'ensemble des bindings.
/// </summary>
public sealed class LocStrings : INotifyPropertyChanged
{
    public static LocStrings Instance { get; } = new();

    public string this[string key] => Loc.Get(key);

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RefreshAll()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
