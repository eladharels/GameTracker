using System.Globalization;

namespace GameTracker.Agent.Automation;

/// <summary>What the scheduler decided for one heartbeat.</summary>
/// <param name="Due">Run the scheduled backup now.</param>
/// <param name="ResetLast">When set, the last run is in the future (the clock went back):
/// the period starts again from this time instead.</param>
public sealed record ScheduleDecision(bool Due, DateTimeOffset? ResetLast);

/// <summary>
/// The scheduled-backup setting (AG-6): off, or every 1, 6, 12 or 24 hours. Stored in
/// settings.json as text ("off", "1", "6", "12", "24"), and anything else, including a value
/// a person typed by hand or a later version wrote, reads as the default, daily.
/// </summary>
public static class BackupSchedule
{
    public const string Off = "off";
    public const int DefaultHours = 24;

    /// <summary>The choices, in the order the window lists them. Null hours: off.</summary>
    public static readonly IReadOnlyList<int?> Choices = [null, 1, 6, 12, 24];

    /// <summary>How far in the future a recorded run may be before it counts as a clock that
    /// went back, not as the ordinary skew between two reads of the clock.</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);

    /// <summary>The setting's hours, or null for off. Unknown or damaged: the default.</summary>
    public static int? Hours(string? stored)
    {
        var s = stored?.Trim();
        if (string.Equals(s, Off, StringComparison.OrdinalIgnoreCase)) return null;
        if (s is not null && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var h) && Choices.Contains(h)) return h;
        return DefaultHours;
    }

    /// <summary>The text stored for a choice. Throws for anything but the five choices.</summary>
    public static string Store(int? hours)
    {
        if (!Choices.Contains(hours)) throw new ArgumentException("A schedule is off, or every 1, 6, 12 or 24 hours.", nameof(hours));
        return hours is { } h ? h.ToString(CultureInfo.InvariantCulture) : Off;
    }

    /// <summary>Parses what a person types (the CLI): off, or one of the hours.</summary>
    public static int? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var s = text.Trim();
        if (string.Equals(s, Off, StringComparison.OrdinalIgnoreCase)) return null;
        if (int.TryParse(s.TrimEnd('h', 'H'), NumberStyles.None, CultureInfo.InvariantCulture, out var h) && Choices.Contains(h)) return h;
        throw new ArgumentException("A schedule is off, 1, 6, 12 or 24 (hours).");
    }

    /// <summary>on/yes/true or off/no/false, any case; null for anything else.</summary>
    public static bool? TryParseOnOff(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "on" or "yes" or "true" => true,
        "off" or "no" or "false" => false,
        _ => null,
    };

    /// <summary>What a person types for an on/off setting (the CLI). Throws for anything else.</summary>
    public static bool ParseOnOff(string text, string option) =>
        TryParseOnOff(text) ?? throw new ArgumentException($"{option} is on or off.");

    /// <summary>
    /// Is a scheduled backup due? Never run: yes (the first one runs after the first scan).
    /// The clock moved FORWARD (a sleep, a correction): one run, never one per missed period.
    /// The clock moved BACK past the last run: not due, and the period restarts from now, so a
    /// last run recorded "tomorrow" cannot hold every backup off until tomorrow.
    /// </summary>
    public static ScheduleDecision Evaluate(DateTimeOffset? lastRun, int? hours, DateTimeOffset now)
    {
        if (hours is not { } h) return new ScheduleDecision(false, null);
        if (lastRun is not { } last) return new ScheduleDecision(true, null);
        if (last > now + ClockTolerance) return new ScheduleDecision(false, now);
        return new ScheduleDecision(now - last >= TimeSpan.FromHours(h), null);
    }

    /// <summary>When the next one is due, for the window; null when off.</summary>
    public static DateTimeOffset? NextDue(DateTimeOffset? lastRun, int? hours, DateTimeOffset now)
    {
        if (hours is not { } h) return null;
        if (lastRun is not { } last || last > now + ClockTolerance) return lastRun is null ? now : now + TimeSpan.FromHours(h);
        var next = last + TimeSpan.FromHours(h);
        return next < now ? now : next;
    }
}
