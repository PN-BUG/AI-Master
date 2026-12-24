using AIMaster.Models;

namespace AIMaster.Services;

/// <summary>Decides whether an observed quota recovery restores usable quota worth alerting about.</summary>
internal static class QuotaRecoveryPolicy
{
    private const int WeeklyMinMinutes = 6 * 24 * 60;
    private const int WeeklyMaxMinutes = 8 * 24 * 60;

    public static bool IsWeeklyWindow(AiLimitWindow limit) =>
        limit.WindowDurationMinutes is >= WeeklyMinMinutes and <= WeeklyMaxMinutes;

    /// <summary>
    /// A short window reset only restores usable quota when the same account bucket still has weekly quota.
    /// The weekly reset itself is always meaningful. Missing or malformed weekly data never suppresses alerts.
    /// </summary>
    public static bool IsMeaningfulRecovery(AiLimitWindow recovered, IEnumerable<AiLimitWindow> current)
    {
        if (IsWeeklyWindow(recovered)) return true;
        var weekly = current.Where(item =>
            string.Equals(item.LimitId, recovered.LimitId, StringComparison.OrdinalIgnoreCase) &&
            IsWeeklyWindow(item) && IsValidPercent(item.UsedPercent)).ToArray();
        return weekly.Length == 0 || weekly.Any(item => item.UsedPercent < 100);
    }

    /// <summary>True only when current account data reports weekly quota and every weekly reading is exhausted.</summary>
    public static bool IsWeeklyExhausted(IEnumerable<AiLimitWindow> current)
    {
        var weekly = current.Where(item => IsWeeklyWindow(item) && IsValidPercent(item.UsedPercent)).ToArray();
        return weekly.Length > 0 && weekly.All(item => item.UsedPercent >= 100);
    }

    private static bool IsValidPercent(double value) => double.IsFinite(value) && value is >= 0 and <= 100;
}
