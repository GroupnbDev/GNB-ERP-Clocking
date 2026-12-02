using System.Globalization;
using Gnb.Clocking.Domain.Clocking;

namespace Gnb.Clocking.Application.Clocking;

/// <summary>
/// Screen wording that follows the server's decision (<c>next_action</c>, <c>extra_hint</c>, rolled-over shift).
/// Every input may be missing: an older server sends none of them and the kiosk falls back to its own logic.
/// </summary>
public static class KioskActionText
{
    /// <summary>Title for a <c>next_action</c> value, or null when it is missing or not one this build knows.</summary>
    public static string? ActionTitle(string? nextAction) => nextAction?.Trim().ToLowerInvariant() switch
    {
        "clock_in" => "Clock in",
        "clock_out" => "Clock out",
        "extra_in" => "Extra time",
        "extra_out" => "End extra time",
        _ => null,
    };

    /// <summary>
    /// Info line shown under a saved punch: the unclosed earlier shift first, then the server's extra-time
    /// hint. Empty when there is nothing to say.
    /// </summary>
    public static string Note(ClockEvent saved)
    {
        List<string> lines = new();
        if (!string.IsNullOrWhiteSpace(saved.RolledOverReferenceDate))
        {
            lines.Add(
                $"Your shift on {FormatDate(saved.RolledOverReferenceDate)} had no clock-out. Your supervisor will review it.");
        }

        if (!string.IsNullOrWhiteSpace(saved.ExtraHint))
            lines.Add(saved.ExtraHint.Trim());

        return string.Join(" ", lines);
    }

    private static string FormatDate(string referenceDate) =>
        DateTime.TryParseExact(
            referenceDate.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out DateTime date)
            ? date.ToString("MMM d", CultureInfo.InvariantCulture)
            : referenceDate.Trim();
}
