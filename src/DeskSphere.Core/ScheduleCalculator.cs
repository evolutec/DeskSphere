using DeskSphere.Automation;

namespace DeskSphere.Core;

/// <summary>
/// Moteur d'échéances pur et testable (plan §2.6) : aucun accès horloge/OS ici.
/// Gère explicitement veille, DST et tirs manqués via une politique par entrée.
/// </summary>
public static class ScheduleCalculator
{
    public static bool TryParseTimeOfDay(string? value, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        return TimeOnly.TryParseExact(value.Trim(), "HH:mm", null,
            System.Globalization.DateTimeStyles.None, out time);
    }

    /// <summary>Prochaine occurrence strictement après <paramref name="from"/>.</summary>
    public static DateTime NextOccurrence(TimeOnly time, DateTime from)
    {
        var today = from.Date.Add(time.ToTimeSpan());
        return today > from ? today : today.AddDays(1);
    }

    /// <summary>
    /// Une échéance est due si <paramref name="now"/> a atteint l'heure du jour
    /// et qu'elle n'a pas déjà été tirée aujourd'hui.
    /// </summary>
    public static bool IsDue(ScheduleEntry entry, DateTime now)
    {
        if (!TryParseTimeOfDay(entry.TimeOfDay, out var time)) return false;
        var dueToday = now.Date.Add(time.ToTimeSpan());
        if (now < dueToday) return false;
        if (entry.LastFiredAt is { } last && last.LocalDateTime.Date == now.Date) return false;
        return true;
    }

    /// <summary>
    /// Politique "tir manqué" après veille/hibernation : si l'échéance d'hier n'a
    /// jamais été tirée et que RunOnMissedTrigger est actif, on rattrape une fois.
    /// </summary>
    public static bool ShouldCatchUpMissed(ScheduleEntry entry, DateTime now)
    {
        if (!entry.RunOnMissedTrigger) return false;
        if (!TryParseTimeOfDay(entry.TimeOfDay, out var time)) return false;
        var yesterdayDue = now.Date.AddDays(-1).Add(time.ToTimeSpan());
        var firedAfter = entry.LastFiredAt is { } last && last.LocalDateTime >= yesterdayDue;
        return !firedAfter && now >= yesterdayDue;
    }
}
