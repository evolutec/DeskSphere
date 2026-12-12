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

public enum TriggerType
{
    DesktopSwitch,
    Schedule,
    ProcessStart,
    ProcessStop,
    UserLogon,
}

public enum ActionType
{
    StartProcess,
    KillProcess,
    PowerShellFile,
    Webhook,
    SetWallpaper,
    SwitchDesktop,
    Notify,
}

/// <summary>
/// Règle d'automatisation. ParamsJson est typé par ActionType :
/// start-process {"fileName": "...", "arguments": "..."}
/// powershell-file {"filePath": "..."} (hash approuvé requis, voir AutomationValidator)
/// webhook {"url": "https://...", "bodyJson": "...", "allowPrivateHost": false}
/// set-wallpaper {"path": "..."} ; notify {"title": "...", "message": "..."}
/// </summary>
public sealed class AutomationRule
{
    public int Id { get; set; }
    public string? DesktopId { get; set; }
    public TriggerType TriggerType { get; set; }
    public ActionType ActionType { get; set; }
    public string ParamsJson { get; set; } = "{}";
    public bool Enabled { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 30;
}

public sealed class ScheduleEntry
{
    public int Id { get; set; }
    public string? DesktopId { get; set; }
    /// <summary>"HH:mm" au MVP (pas de cron tant que le moteur pur n'est pas testé contre DST).</summary>
    public string TimeOfDay { get; set; } = "08:00";
    public bool RunOnMissedTrigger { get; set; }
    public DateTimeOffset? LastFiredAt { get; set; }
}

public enum FeatureState
{
    Supported,
    Degraded,
    Unsupported,
}

/// <summary>État de détection d'une capacité plateforme (matrice de dégradation, plan §6).</summary>
public sealed record FeatureStatus(string Name, FeatureState State, string Detail);
