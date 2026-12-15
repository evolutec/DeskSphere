namespace DeskSphere.Core;

/// <summary>Un profil de bureau DeskSphere (DEV, PRO, IA, PERSONNEL…).</summary>
public sealed class DesktopProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Slug stable (ASCII) dérivé du nom, utilisé dans les chemins.</summary>
    public string Slug { get; set; } = "";
    public string? WallpaperPath { get; set; }
    public string? DesktopFolderPath { get; set; }
    /// <summary>GUID du bureau virtuel Windows associé, si l'adaptateur interne l'a résolu. Nullable : l'API publique ne le donne pas.</summary>
    public Guid? VirtualDesktopGuid { get; set; }
    /// <summary>Chemins des éléments épinglés à la barre des tâches pour ce profil (.lnk, .exe, .msc, .cpl, dossier, AUMID UWP…).</summary>
    public List<string> PinnedTaskbarItems { get; set; } = new();
    public string SettingsJson { get; set; } = "{}";
    public int SortOrder { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }

    public override string ToString() => Name;
}

/// <summary>Position relative à l'écran si MonitorId commence par « monitor: », sinon coordonnées ListView héritées.</summary>
public sealed record IconLayoutItem(
    string ItemName,
    string MonitorId,
    int Dpi,
    int PosX,
    int PosY);

// TriggerType, ActionType, AutomationRule et ScheduleEntry vivent dans DeskSphere.Automation
// (projet DeskSphere.Automation.Abstractions, contrat public d'automatisation).

public enum FeatureState
{
    Supported,
    Degraded,
    Unsupported,
}

/// <summary>État de détection d'une capacité plateforme (matrice de dégradation, plan §6).</summary>
public sealed record FeatureStatus(string Name, FeatureState State, string Detail);
