using System;

namespace DeskSphere.Automation;

/// <summary>Déclencheur d'une règle d'automatisation.</summary>
public enum TriggerType
{
    DesktopSwitch,
    Schedule,
    ProcessStart,
    ProcessStop,
    UserLogon,
}

/// <summary>Action exécutée par une règle d'automatisation.</summary>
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

/// <summary>Échéance quotidienne (« HH:mm ») associée à un profil.</summary>
public sealed class ScheduleEntry
{
    public int Id { get; set; }
    public string? DesktopId { get; set; }
    /// <summary>"HH:mm" au MVP (pas de cron tant que le moteur pur n'est pas testé contre DST).</summary>
    public string TimeOfDay { get; set; } = "08:00";
    public bool RunOnMissedTrigger { get; set; }
    public DateTimeOffset? LastFiredAt { get; set; }
}
