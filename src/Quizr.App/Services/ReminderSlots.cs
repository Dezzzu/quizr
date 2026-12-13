using Quizr.App.Time;
using Quizr.Domain;
using Quizr.Domain.Entities;

namespace Quizr.App.Services;

// A reminder goes out from its due time until its window closes, and never outside it: a slot
// that only opens once its message has stopped being true ("…is tomorrow at 19:00" on the day
// itself, for a game created or moved late) is skipped rather than caught up.
internal readonly record struct ReminderSlot(NotificationKind Kind, DateTimeOffset DueAt, DateTimeOffset ClosesAt)
{
    public bool IsOpenAt(DateTimeOffset now) => now >= DueAt && now < ClosesAt;
}

// One definition of when each reminder is due, because two places need the same instants: the
// scheduler sending them, and GameService re-arming them when a game moves. Disagreeing would
// re-arm a slot the scheduler then never fires, or leave one it fires twice.
internal static class ReminderSlots
{
    public static IReadOnlyList<ReminderSlot> For(Game game, Team team)
    {
        var timeZoneId = team.TimeZoneId!;
        var gameDate = TeamTime.LocalDate(game.StartsAt, timeZoneId);
        var morningOf = TeamTime.ConvertToUtc(gameDate, team.MorningOfAt, timeZoneId);

        return
        [
            // Open overnight until the morning slot takes over, so a restart at 01:00 still
            // delivers last evening's reminder — "tomorrow" still reads naturally then.
            new(
                NotificationKind.ReminderEveningBefore,
                TeamTime.ConvertToUtc(gameDate.AddDays(-1), team.EveningBeforeAt, timeZoneId),
                Earliest(morningOf, game.StartsAt)
            ),
            new(NotificationKind.ReminderMorningOf, morningOf, game.StartsAt),
            new(NotificationKind.ReminderBeforeStart, game.StartsAt - team.BeforeStartLead, game.StartsAt),
        ];
    }

    private static DateTimeOffset Earliest(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
