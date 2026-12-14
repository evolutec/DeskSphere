namespace DeskSphere.Core.Configuration;

/// <summary>
/// Réglages applicatifs DeskSphere (1.2), bindés depuis appsettings.json (+ variables
/// d'environnement préfixées DESKSPHERE_) via <see cref="DeskSphereOptionsLoader"/>.
/// Les données de profil restent en base SQLite (DeskStore) ; les préférences UI durables
/// (thème, accent…) restent dans la table META et priment au site d'appel (GetMeta(...) ?? options).
/// </summary>
public sealed class DeskSphereOptions
{
    public const string SectionName = "DeskSphere";

    public LoggingOptions Logging { get; set; } = new();
    public UiOptions Ui { get; set; } = new();
    public ServiceOptions Service { get; set; } = new();
    public PathsOptions Paths { get; set; } = new();
}

public sealed class LoggingOptions
{
    /// <summary>Rétention des journaux locaux (jours). Défaut 7, valeurs &lt; 1 ramenées à 7.</summary>
    public int RetentionDays { get; set; } = 7;
}

public sealed class UiOptions
{
    public string Theme { get; set; } = "Dark";
    public string Accent { get; set; } = "#6366F1";
    public string Bundle { get; set; } = "Classique";

    /// <summary>Langue d'interface par défaut (vide = détecter depuis Windows). Code : fr, en, es, zh-Hans, ar.
    /// La préférence enregistrée dans l'UI (META « ui.language ») prime sur cette valeur.</summary>
    public string Language { get; set; } = "";
}

public sealed class ServiceOptions
{
    /// <summary>Named pipe du service Windows (Session 0). Doit rester identique entre agent et service.</summary>
    public string PipeName { get; set; } = "DeskSphere.Service";
}

public sealed class PathsOptions
{
    /// <summary>Fichier SQLite explicite (surcharge). Null = DeskPaths.ConfigDb (%LOCALAPPDATA%\DeskSphere\Database\config.db).</summary>
    public string? DatabaseFile { get; set; }
}
