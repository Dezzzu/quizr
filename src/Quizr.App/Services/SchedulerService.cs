using System.Net;
using Microsoft.EntityFrameworkCore;
using Quizr.App.Data;
using Quizr.App.Localization;
using Quizr.App.Telegram;
using Quizr.App.Telemetry;
using Quizr.App.Time;
using Quizr.Domain;
using Quizr.Domain.Entities;
using Quizr.Domain.Extensions;
using Telegram.Bot.Exceptions;

namespace Quizr.App.Services;

// One scheduler tick's worth of work for every active team: send whatever reminders are due,
// auto-finish games whose window has elapsed, and keep the Board correct. Deliberately a
// query — "what's due now" — not a job queue (STACK.md): idempotent, and a restart just asks
// again, which is what gives M6's "catch up on start" for free.
public sealed class SchedulerService
{
    // Long enough that a captain distracted mid-wizard isn't cut off, short enough that a
    // dialog abandoned entirely doesn't sit around swallowing an unrelated message for hours.
    private static readonly TimeSpan DialogExpiryAfter = TimeSpan.FromMinutes(20);

    private readonly QuizrDb _db;
    private readonly IMessageSender _sender;
    private readonly IStrings _strings;
    private readonly IGameService _games;
    private readonly AnnouncementService _announcements;
    private readonly BoardService _board;
    private readonly RegistrationReminderService _registrationReminders;
    private readonly TimeProvider _clock;
    private readonly QuizrMetrics _metrics;
    private readonly ILogger<SchedulerService> _logger;

    public SchedulerService(
        QuizrDb db,
        IMessageSender sender,
        IStrings strings,
        IGameService games,
        AnnouncementService announcements,
        BoardService board,
        RegistrationReminderService registrationReminders,
        TimeProvider clock,
        QuizrMetrics metrics,
        ILogger<SchedulerService> logger
    )
    {
        _db = db;
        _sender = sender;
        _strings = strings;
        _games = games;
        _announcements = announcements;
        _board = board;
        _registrationReminders = registrationReminders;
        _clock = clock;
        _metrics = metrics;
        _logger = logger;
    }

    // tickNumber only picks which announcement this tick verifies (see
    // VerifyOneAnnouncementAsync). SchedulerHostedService owns the counter because it owns the
    // loop; SchedulerService is resolved fresh per tick and has nowhere to keep one. Defaulted
    // so a test that doesn't care about the round-robin doesn't have to say so.
    public async Task RunTickAsync(CancellationToken ct, long tickNumber = 0)
    {
        try
        {
            // Team-agnostic (a dialog can exist before a team even sets a timezone), and kept
            // out of the per-team loop below so a failure here can never block reminders or
            // auto-finish for every team's tick.
            await ExpireAbandonedFlowsAsync(ct);
        }
        catch (Exception ex)
        {
            _metrics.RecordException(ex, QuizrMetrics.SchedulerDialogsSource);
            _logger.LogError(ex, "Scheduler failed to expire stale dialogs");
        }

        // A timezone is required for every reminder/finish calculation below, and a team
        // can't have games without one (CLAUDE.md's Team bootstrap) — nothing to do here yet.
        var teams = await _db.Teams.Where(t => t.DeactivatedAt == null && t.TimeZoneId != null).ToListAsync(ct);

        foreach (var team in teams)
        {
            try
            {
                await ProcessTeamAsync(team, tickNumber, ct);
            }
            catch (ApiRequestException ex) when (ex.Parameters?.MigrateToChatId is { } newChatId)
            {
                // The scheduler's own reactive half of TeamChatMigration — see that file.
                // UpdateRouter's proactive half usually catches this first, from the migrate
                // system message; this is the backstop for whenever it doesn't.
                await TeamChatMigration.ApplyAsync(_db, team, new TelegramChatId(newChatId), _clock, _logger, ct);
            }
            catch (ApiRequestException ex) when (ex.Message.Contains("kicked", StringComparison.OrdinalIgnoreCase))
            {
                // The scheduler's own reactive half of TeamBootstrapService.HandleRemovedAsync
                // — the proactive my_chat_member "removed" event usually catches this first,
                // but if that update is missed or delayed, every send against this team keeps
                // returning this same 403 forever without it. Deactivating here, the same way
                // that handler does, is what stops the retry loop rather than logging this
                // same error every tick until someone notices.
                team.DeactivatedAt = _clock.GetUtcNow();
                await _db.SaveChangesAsync(ct);
                _logger.LogWarning("Team {TeamId} was kicked from its chat — deactivating reactively", team.Id.Value);
            }
            catch (Exception ex)
            {
                _metrics.RecordException(ex, QuizrMetrics.SchedulerTeamSource);
                _logger.LogError(ex, "Scheduler tick failed for team {TeamId}", team.Id);
            }
        }
    }

    // Silent — no message to the captain who abandoned it. The failure mode this replaces
    // (a stale dialog swallowing whatever that captain sends next, forever) was already
    // confusing with no explanation either; this just bounds how long it can happen for.
    private async Task ExpireAbandonedFlowsAsync(CancellationToken ct)
    {
        var cutoff = _clock.GetUtcNow() - DialogExpiryAfter;
        await _db.DialogStates.Where(d => d.UpdatedAt < cutoff).ExecuteDeleteAsync(ct);

        // A first tap nobody followed up. Harmless to keep, since the next tap re-arms it,
        // but nothing reads it once its window has closed.
        var tapCutoff = _clock.GetUtcNow() - TapConfirmationService.Window;
        await _db.TapConfirmations.Where(t => t.ArmedAt < tapCutoff).ExecuteDeleteAsync(ct);
    }

    private async Task ProcessTeamAsync(Team team, long tickNumber, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        // Ordered so VerifyOneAnnouncementAsync's round-robin actually goes round: without it
        // Postgres is free to hand back a different order each tick, and indexing into an
        // unstable list would revisit some games and never reach others.
        var games = await _db
            .Games.Where(g => g.TeamId == team.Id && g.FinishedAt == null && g.DeclinedAt == null)
            .OrderBy(g => g.Id)
            .ToListAsync(ct);

        foreach (var game in games)
        {
            try
            {
                if (now >= game.EndsAt)
                {
                    await FinishGameAsync(team, game, ct);
                }
                else
                {
                    await SendDueRemindersAsync(team, game, now, ct);
                    await _registrationReminders.SendIfDueAsync(team, game, now, ct);
                }
            }
            catch (Exception ex)
            {
                // "One broken game must not stop reminders for everyone else" — STYLE.md.
                _metrics.RecordException(ex, QuizrMetrics.SchedulerGameSource);
                _logger.LogError(ex, "Scheduler failed to process game {GameId}", game.Id);
            }
        }

        // Verifies the pin and reposts from the database if the message is gone (invariant
        // 12) as a side effect — called every tick regardless of whether a game changed, since
        // that's what makes an unpin-by-hand heal without anyone acting.
        await _board.RefreshAsync(team, ct);

        await VerifyOneAnnouncementAsync(team, games, tickNumber, ct);
    }

    // The Board is verified every tick because there is exactly one of it. Announcements get
    // one per tick, round-robin, because there are many: probing all of them would be an edit
    // per game every 30 seconds, against CLAUDE.md's ~20 messages/minute per group. So a chat
    // whose history was wiped comes back over as many ticks as it has games — about half a
    // minute each — and /restoreannouncements is the lever for wanting it now.
    //
    // Reads the same list the loop above already loaded, minus anything that tick just
    // finished: a finished game's announcement is still edited by FinishGameAsync, and
    // reposting it here would fight that.
    private async Task VerifyOneAnnouncementAsync(Team team, List<Game> games, long tickNumber, CancellationToken ct)
    {
        var live = games.Where(g => g is { IsFinished: false, IsDeclined: false }).ToList();
        if (live.Count == 0)
        {
            return;
        }

        var game = live[(int)(tickNumber % live.Count)];
        try
        {
            await _announcements.RestoreAsync(game, team, ct);
        }
        catch (Exception ex)
        {
            // Same reasoning as the per-game catch above — one unrestorable announcement must
            // not cost this team its Board refresh or the next team's whole tick.
            _metrics.RecordException(ex, QuizrMetrics.SchedulerAnnouncementSource);
            _logger.LogError(ex, "Scheduler failed to verify the announcement for game {GameId}", game.Id);
        }
    }

    // The actor is always null here — the scheduler is the system, not a captain (invariant
    // 13), which is also why it passes no captain check. The manual Finish button shares this
    // same materialization through GameService.FinishAsync; only who called it differs.
    private async Task FinishGameAsync(Team team, Game game, CancellationToken ct)
    {
        _ = await _games.FinishAsync(game, team, actor: null, ct);
        await _announcements.RefreshAsync(game, team, ct);
    }

    private async Task SendDueRemindersAsync(Team team, Game game, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var slot in ReminderSlots.For(game, team))
        {
            await ProcessReminderSlotAsync(team, game, slot, now, ct);
        }
    }

    private async Task ProcessReminderSlotAsync(
        Team team,
        Game game,
        ReminderSlot slot,
        DateTimeOffset now,
        CancellationToken ct
    )
    {
        if (!slot.IsOpenAt(now))
        {
            return;
        }

        var kind = slot.Kind;

        // Filtered ThenInclude: only the membership for this team comes back, so a signup's
        // Player.Memberships collection here is at most one row, not every team they're in.
        var liveSignups = await _db
            .Signups.AsNoTracking()
            .Include(s => s.Player!)
                .ThenInclude(p => p.Memberships.Where(m => m.TeamId == team.Id))
            .Where(s => s.GameId == game.Id && s.CancelledAt == null)
            .ToListAsync(ct);
        // A reminder brings back something agreed to earlier, so it is only for signups older
        // than the slot: someone who joins after its time already knows, and would otherwise
        // get it straight back. Age, not position — a reserve promoted after the slot signed up
        // before it, and being promoted is news worth the reminder.
        var memberSignups = liveSignups.Where(s => s.IsMember && s.CreatedAt < slot.DueAt).ToList();
        if (memberSignups.Count == 0)
        {
            return;
        }

        // Ask what has already been sent rather than finding out by failing to insert it. The
        // unique index on (SignupId, Kind) is still what makes two racing ticks safe — that
        // stays exactly as CLAUDE.md describes — but "is it due" stays true for as long as the
        // slot's window is open, which for the evening-before slot is the whole night, so
        // without this every tick re-attempted an insert for every signup and every
        // already-sent kind: thousands of rejected inserts per game, each one a rolled-back
        // transaction and an ERROR line in the Postgres log.
        var signupIds = memberSignups.Select(s => s.Id).ToList();
        var alreadySent = await _db
            .Notifications.AsNoTracking()
            .Where(n => signupIds.Contains(n.SignupId) && n.Kind == kind)
            .Select(n => n.SignupId)
            .ToListAsync(ct);
        if (alreadySent.Count == memberSignups.Count)
        {
            return;
        }

        var alreadySentIds = alreadySent.ToHashSet();
        var playingIds = Roster.Split(liveSignups, game.Capacity).Playing.Select(s => s.Id).ToHashSet();

        var groupRecipients = new List<Player>();

        foreach (var signup in memberSignups)
        {
            if (alreadySentIds.Contains(signup.Id))
            {
                continue;
            }

            var membership = signup.Player!.Memberships.SingleOrDefault();
            if (membership is null)
            {
                continue; // no membership yet — nothing to read a preference from
            }

            // Reserve without opting in stays unnotified for now, not forever: this is a
            // query, re-run every tick, so a later promotion naturally picks them up on
            // whichever tick still finds this slot's window open.
            if (!playingIds.Contains(signup.Id) && !membership.RemindWhenReserve)
            {
                continue;
            }

            var channel = ChannelFor(membership, kind);
            if (channel == ReminderChannel.Off)
            {
                continue;
            }

            var player = signup.Player;

            if (channel == ReminderChannel.Dm)
            {
                // A bot cannot message anyone who hasn't started it (CLAUDE.md) — same
                // retry-next-tick reasoning as the reserve case above.
                if (!player.DmEnabled)
                {
                    continue;
                }

                if (await NotificationRecorder.TryRecordAsync(_db, signup.Id, kind, _clock, ct))
                {
                    await SendDmReminderAsync(player, team, game, kind, ct);
                }
            }
            else if (await NotificationRecorder.TryRecordAsync(_db, signup.Id, kind, _clock, ct))
            {
                groupRecipients.Add(player);
            }
        }

        if (groupRecipients.Count > 0)
        {
            await SendGroupReminderAsync(team, game, kind, groupRecipients, ct);
        }
    }

    private async Task SendGroupReminderAsync(
        Team team,
        Game game,
        NotificationKind kind,
        IReadOnlyList<Player> recipients,
        CancellationToken ct
    )
    {
        var strings = _strings.For(team.Locale);
        var local = TeamTime.ConvertToLocal(game.StartsAt, team.TimeZoneId!);
        var mentions = string.Join(", ", recipients.Select(Mention));

        var text = strings.Text(
            ReminderMessageKey(kind, isGroup: true),
            new
            {
                Mentions = mentions,
                Title = WebUtility.HtmlEncode(game.Title),
                When = local,
            }
        );
        await _sender.SendAsync(team.ChatId, text, null, ct);
    }

    private async Task SendDmReminderAsync(
        Player player,
        Team team,
        Game game,
        NotificationKind kind,
        CancellationToken ct
    )
    {
        // DMs use the person's own language; null falls back to the team's (Player.Locale).
        var strings = _strings.For(player.Locale ?? team.Locale);
        var local = TeamTime.ConvertToLocal(game.StartsAt, team.TimeZoneId!);

        var text = strings.Text(
            ReminderMessageKey(kind, isGroup: false),
            new { Title = WebUtility.HtmlEncode(game.Title), When = local }
        );
        await _sender.SendAsync(new TelegramChatId(player.TelegramUserId.Value), text, null, ct);
    }

    private static string Mention(Player player) =>
        $"""<a href="tg://user?id={player.TelegramUserId.Value}">{WebUtility.HtmlEncode(player.DisplayName)}</a>""";

    private static ReminderChannel ChannelFor(Membership membership, NotificationKind kind) =>
        kind switch
        {
            NotificationKind.ReminderEveningBefore => membership.EveningBefore,
            NotificationKind.ReminderMorningOf => membership.MorningOf,
            NotificationKind.ReminderBeforeStart => membership.BeforeStart,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a reminder kind."),
        };

    private static string ReminderMessageKey(NotificationKind kind, bool isGroup) =>
        (kind, isGroup) switch
        {
            (NotificationKind.ReminderEveningBefore, true) => "Reminder.EveningBefore.Group",
            (NotificationKind.ReminderEveningBefore, false) => "Reminder.EveningBefore.Dm",
            (NotificationKind.ReminderMorningOf, true) => "Reminder.MorningOf.Group",
            (NotificationKind.ReminderMorningOf, false) => "Reminder.MorningOf.Dm",
            (NotificationKind.ReminderBeforeStart, true) => "Reminder.BeforeStart.Group",
            (NotificationKind.ReminderBeforeStart, false) => "Reminder.BeforeStart.Dm",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a reminder kind."),
        };
}
