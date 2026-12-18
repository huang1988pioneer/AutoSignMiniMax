using System.Globalization;

namespace MiniMaxFlow;

internal sealed record CheckInSchedule(bool Paused, DateTime NextTrigger)
{
    // checkin-schedule.yml ignores result/streaks.json before the first retry.
    internal static readonly DateOnly FirstRetry = new(2027, 1, 1);
    private static readonly TimeOnly[] Slots =
    [
        new(5, 0), new(8, 0), new(8, 18), new(9, 19), new(11, 0), new(13, 0), new(21, 0)
    ];

    internal static DateTime TaipeiNow(DateTimeOffset instant) =>
        instant.ToOffset(TimeSpan.FromHours(8)).DateTime;

    internal static CheckInSchedule Calculate(DateTimeOffset instant, string? resumeOn)
    {
        var now = TaipeiNow(instant);
        var today = DateOnly.FromDateTime(now);
        var resume = today < FirstRetry || string.IsNullOrEmpty(resumeOn)
            ? FirstRetry
            : DateOnly.ParseExact(resumeOn, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (resume > today) return new(true, resume.ToDateTime(Slots[0]));

        foreach (var slot in Slots)
        {
            var trigger = today.ToDateTime(slot);
            if (trigger > now) return new(false, trigger);
        }
        return new(false, today.AddDays(1).ToDateTime(Slots[0]));
    }
}
