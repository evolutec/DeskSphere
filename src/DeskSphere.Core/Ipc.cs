using System.Text.Json;

namespace DeskSphere.Core;

/// <summary>
/// Contrat IPC agent/service (named pipe, plan §2.2).
/// Chaque message porte sa version de protocole ; le pipe est ACLé au SID de
/// l'utilisateur courant côté agent, le service ne reçoit que des ordres de
/// planification (jamais de contenu de profil).
/// </summary>
public sealed record IpcMessage(string Kind, string? PayloadJson = null)
{
    public const string CurrentProtocolVersion = "1";

    public string ProtocolVersion { get; init; } = CurrentProtocolVersion;
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    public static string Serialize(IpcMessage message) => JsonSerializer.Serialize(message);

    public static IpcMessage? TryDeserialize(string json)
    {
        try
        {
            var m = JsonSerializer.Deserialize<IpcMessage>(json);
            if (m is null || m.ProtocolVersion != CurrentProtocolVersion) return null;
            return m;
        }
        catch (JsonException) { return null; }
    }
}

public static class IpcKinds
{
    public const string Ping = "ping";
    public const string Pong = "pong";
    /// <summary>Service -> agent : une échéance planifiée doit être évaluée par l'agent de session.</summary>
    public const string ScheduleTick = "schedule.tick";
    /// <summary>Agent -> service : enregistrer/retirer les échéances connues (heures uniquement).</summary>
    public const string ScheduleRegister = "schedule.register";
    /// <summary>Agent -> service : heartbeat de présence de session.</summary>
    public const string SessionHeartbeat = "session.heartbeat";
}
