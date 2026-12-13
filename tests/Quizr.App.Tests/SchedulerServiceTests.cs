using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quizr.App.Data;
using Quizr.App.Localization;
using Quizr.App.Services;
using Quizr.App.Telegram;
using Quizr.Domain;
using Quizr.Domain.Entities;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;
using Game = Quizr.Domain.Entities.Game;

namespace Quizr.App.Tests;

// SchedulerService.RunTickAsync processes every team in the database, not just the one a
// test seeded — TUnit runs tests within a class in parallel by default, unlike xUnit, so two
// tests' tick calls could otherwise race over each other's teams and steal each other's
// notifications. NotInParallel restores the sequential-within-class execution these tests
// were written against.
[ClassDataSource<PostgresFixture>(Shared = SharedType.PerClass)]
[NotInParallel]
public class SchedulerServiceTests
{
    private static readonly TimeOnly EveningBeforeAt = new(20, 0);
    private static readonly TimeOnly MorningOfAt = new(9, 0);
    private static readonly TimeSpan BeforeStartLead = TimeSpan.FromHours(2);

    private readonly PostgresFixture _fixture;

    public SchedulerServiceTests(PostgresFixture fixture) => _fixture = fixture;

    [Test]
    public async Task AGameLeftAloneFinishesItselfOnceItsThreeHoursHaveElapsed()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9001, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 1, ct);
        var playing = await SeedPlayerAsync(db, 9001, ct);
        var reserve = await SeedPlayerAsync(db, 9002, ct);
        await SeedSignupAsync(db, game, playing, startsAt.AddMinutes(-100), ct);
        await SeedSignupAsync(db, game, reserve, startsAt.AddMinutes(-90), ct);
        var (scheduler, _) = CreateScheduler(db, startsAt.AddHours(3).AddMinutes(1));

        await scheduler.RunTickAsync(ct);

        var refreshed = await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct);
        refreshed.FinishedAt.Should().NotBeNull();

        var participations = await db.Participations.AsNoTracking().Where(p => p.GameId == game.Id).ToListAsync(ct);
        participations.Should().HaveCount(2);
        participations.Single(p => p.PlayerId == playing.Id).Played.Should().BeTrue();
        participations.Single(p => p.PlayerId == reserve.Id).Played.Should().BeFalse();
    }

    [Test]
    public async Task AGameAMinuteShortOfItsEndIsLeftAlone()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9003, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var (scheduler, _) = CreateScheduler(db, startsAt.AddHours(3).AddMinutes(-1));

        await scheduler.RunTickAsync(ct);

        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct)).FinishedAt.Should().BeNull();
    }

    [Test]
    public async Task FinishingRemovesTheJoinButtonsFromTheAnnouncement()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9004, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        game.AnnouncementMessageId = new TelegramMessageId(1);
        await db.SaveChangesAsync(ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddHours(5));

        await scheduler.RunTickAsync(ct);
        await WaitUntilAsync(() => bot.EditedTexts(9004).Count > 0, ct);

        bot.EditedTexts(9004)
            .Should()
            .ContainSingle(text => text != null && text.Contains("Finished", StringComparison.Ordinal));
    }

    [Test]
    public async Task AGroupReminderBatchesEveryOptedInPlayerIntoOneMessage()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9005, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var alice = await SeedPlayerAsync(db, 9005, ct, displayName: "Alice");
        var bob = await SeedPlayerAsync(db, 9006, ct, displayName: "Bob");
        await SeedSignupAsync(db, game, alice, startsAt.AddDays(-3), ct);
        await SeedSignupAsync(db, game, bob, startsAt.AddDays(-3).AddMinutes(1), ct);
        await SeedMembershipAsync(db, team, alice, ReminderChannel.Group, ct);
        await SeedMembershipAsync(db, team, bob, ReminderChannel.Group, ct);
        // Evening-before due instant: 2026-03-05 20:00 Berlin = 19:00 UTC.
        var (scheduler, bot) = CreateScheduler(db, new DateTimeOffset(2026, 3, 5, 19, 0, 0, TimeSpan.Zero));

        await scheduler.RunTickAsync(ct);

        var reminders = bot.SentTexts(9005).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).ToList();
        reminders.Should().ContainSingle();
        reminders.Single().Should().Contain("Alice").And.Contain("Bob");
    }

    [Test]
    public async Task ARunningTheSameTickTwiceDoesNotSendTheReminderTwice()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9007, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var alice = await SeedPlayerAsync(db, 9007, ct);
        await SeedSignupAsync(db, game, alice, startsAt.AddDays(-3), ct);
        await SeedMembershipAsync(db, team, alice, ReminderChannel.Group, ct);
        var (scheduler, bot) = CreateScheduler(db, new DateTimeOffset(2026, 3, 5, 19, 0, 0, TimeSpan.Zero));

        await scheduler.RunTickAsync(ct);
        await scheduler.RunTickAsync(ct);

        bot.SentTexts(9007).Count(t => t.Contains("Reminder", StringComparison.Ordinal)).Should().Be(1);
    }

    [Test]
    public async Task ADmReminderIsSentOnlyWhenTheRecipientHasStartedTheBot()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9008, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var noDm = await SeedPlayerAsync(db, 90080, ct, dmEnabled: false);
        var withDm = await SeedPlayerAsync(db, 90090, ct, dmEnabled: true);
        await SeedSignupAsync(db, game, noDm, startsAt.AddDays(-3), ct);
        await SeedSignupAsync(db, game, withDm, startsAt.AddDays(-3).AddMinutes(1), ct);
        await SeedMembershipAsync(db, team, noDm, ReminderChannel.Dm, ct);
        await SeedMembershipAsync(db, team, withDm, ReminderChannel.Dm, ct);
        var (scheduler, bot) = CreateScheduler(db, new DateTimeOffset(2026, 3, 5, 19, 0, 0, TimeSpan.Zero));

        await scheduler.RunTickAsync(ct);

        var reminders = bot.SentTexts(withDm.TelegramUserId.Value)
            .Where(t => t.Contains("Reminder", StringComparison.Ordinal))
            .ToList();
        reminders.Should().ContainSingle();
        bot.SentTexts(noDm.TelegramUserId.Value).Should().BeEmpty();
        var notified = await db.Notifications.AsNoTracking().ToListAsync(ct);
        var withDmSignup = await db.Signups.AsNoTracking().SingleAsync(s => s.PlayerId == withDm.Id, ct);
        notified.Should().ContainSingle(n => n.SignupId == withDmSignup.Id);
    }

    [Test]
    public async Task AReserveIsSkippedUnlessTheyOptedInToReserveReminders()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9010, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 1, ct);
        var playing = await SeedPlayerAsync(db, 9010, ct, displayName: "Playing Alice");
        var reserve = await SeedPlayerAsync(db, 9011, ct, displayName: "Reserve Bob");
        await SeedSignupAsync(db, game, playing, startsAt.AddDays(-3), ct);
        await SeedSignupAsync(db, game, reserve, startsAt.AddDays(-3).AddMinutes(1), ct);
        await SeedMembershipAsync(db, team, playing, ReminderChannel.Group, ct);
        await SeedMembershipAsync(db, team, reserve, ReminderChannel.Group, ct, remindWhenReserve: false);
        var (scheduler, bot) = CreateScheduler(db, new DateTimeOffset(2026, 3, 5, 19, 0, 0, TimeSpan.Zero));

        await scheduler.RunTickAsync(ct);

        var reminders = bot.SentTexts(9010).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).ToList();
        reminders.Should().ContainSingle();
        reminders.Single().Should().Contain("Playing Alice");
        reminders.Single().Should().NotContain("Reserve Bob");
    }

    [Test]
    public async Task AReserveWhoOptedInIsIncluded()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9012, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 1, ct);
        var playing = await SeedPlayerAsync(db, 9013, ct);
        var reserve = await SeedPlayerAsync(db, 9014, ct);
        await SeedSignupAsync(db, game, playing, startsAt.AddDays(-3), ct);
        await SeedSignupAsync(db, game, reserve, startsAt.AddDays(-3).AddMinutes(1), ct);
        await SeedMembershipAsync(db, team, playing, ReminderChannel.Off, ct);
        await SeedMembershipAsync(db, team, reserve, ReminderChannel.Group, ct, remindWhenReserve: true);
        var (scheduler, _) = CreateScheduler(db, new DateTimeOffset(2026, 3, 5, 19, 0, 0, TimeSpan.Zero));

        await scheduler.RunTickAsync(ct);

        var notified = await db.Notifications.AsNoTracking().ToListAsync(ct);
        var reserveSignup = await db.Signups.AsNoTracking().SingleAsync(s => s.PlayerId == reserve.Id, ct);
        notified.Should().ContainSingle(n => n.SignupId == reserveSignup.Id);
    }

    [Test]
    public async Task TheBeforeStartReminderFiresRelativeToTheGamesStartTime()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9015, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var alice = await SeedPlayerAsync(db, 9015, ct);
        await SeedSignupAsync(db, game, alice, startsAt.AddDays(-3), ct);
        await SeedMembershipAsync(db, team, alice, ReminderChannel.Off, ct, beforeStart: ReminderChannel.Group);
        // Before too early: BeforeStartLead is 2h, so 3h before start must not fire yet.
        var (tooEarly, botTooEarly) = CreateScheduler(db, startsAt.AddHours(-3));
        await tooEarly.RunTickAsync(ct);
        botTooEarly.SentTexts(9015).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).Should().BeEmpty();

        var (dueNow, botDueNow) = CreateScheduler(db, startsAt.AddHours(-1));
        await dueNow.RunTickAsync(ct);

        botDueNow.SentTexts(9015).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).Should().ContainSingle();
    }

    [Test]
    public async Task ARestartMidWindowStillSendsAReminderThatCameDueWhileItWasDown()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9016, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var alice = await SeedPlayerAsync(db, 9016, ct);
        await SeedSignupAsync(db, game, alice, startsAt.AddDays(-3), ct);
        await SeedMembershipAsync(
            db,
            team,
            alice,
            ReminderChannel.Group,
            ct,
            morningOf: ReminderChannel.Off,
            beforeStart: ReminderChannel.Off
        );
        // "Process restarted" after the evening-before slot came due (2026-03-05 19:00 UTC)
        // but before the morning-of slot (2026-03-06 08:00 UTC) — only the missed one fires.
        var (scheduler, bot) = CreateScheduler(db, new DateTimeOffset(2026, 3, 6, 0, 0, 0, TimeSpan.Zero));

        await scheduler.RunTickAsync(ct);

        bot.SentTexts(9016).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).Should().ContainSingle();
    }

    // A bot that was down from before the evening-before slot until past the morning one: by
    // then "…is tomorrow" would be wrong. The window closes once the morning slot opens.
    [Test]
    public async Task AnEveningBeforeReminderIsNotCaughtUpOnTheDayOfTheGame()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9058, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var alice = await SeedPlayerAsync(db, 9058, ct);
        await SeedSignupAsync(db, game, alice, startsAt.AddDays(-3), ct);
        await SeedMembershipAsync(
            db,
            team,
            alice,
            ReminderChannel.Group,
            ct,
            morningOf: ReminderChannel.Off,
            beforeStart: ReminderChannel.Off
        );
        // 13:00 Berlin on the game's day — past the 09:00 morning slot.
        var (scheduler, bot) = CreateScheduler(db, new DateTimeOffset(2026, 3, 6, 12, 0, 0, TimeSpan.Zero));

        await scheduler.RunTickAsync(ct);

        bot.SentTexts(9058).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).Should().BeEmpty();
        var signup = await db.Signups.AsNoTracking().SingleAsync(s => s.PlayerId == alice.Id, ct);
        (await db.Notifications.AsNoTracking().AnyAsync(n => n.SignupId == signup.Id, ct)).Should().BeFalse();
    }

    [Test]
    public async Task NoReminderGoesOutOnceTheGameHasStarted()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9059, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var alice = await SeedPlayerAsync(db, 9059, ct);
        await SeedSignupAsync(db, game, alice, startsAt.AddDays(-3), ct);
        await SeedMembershipAsync(db, team, alice, ReminderChannel.Group, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddMinutes(30));

        await scheduler.RunTickAsync(ct);

        bot.SentTexts(9059).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).Should().BeEmpty();
    }

    // The issue this guards: a game moved after its evening-before reminder went out used to
    // stay "already reminded" for good, leaving a reminder for the wrong day and none for the
    // right one.
    [Test]
    public async Task AGameMovedToAnotherDayIsRemindedAgainBeforeItsNewDate()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9060, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var alice = await SeedPlayerAsync(db, 9060, ct);
        await SeedSignupAsync(db, game, alice, startsAt.AddDays(-3), ct);
        await SeedMembershipAsync(
            db,
            team,
            alice,
            ReminderChannel.Group,
            ct,
            morningOf: ReminderChannel.Off,
            beforeStart: ReminderChannel.Off
        );
        var eveningBefore = new DateTimeOffset(2026, 3, 5, 19, 0, 0, TimeSpan.Zero);
        var (firstTick, firstBot) = CreateScheduler(db, eveningBefore);
        await firstTick.RunTickAsync(ct);
        firstBot.SentTexts(9060).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).Should().ContainSingle();

        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 906001, ct);
        var games = new GameService(db, captain.Guard, new FakeTimeProvider(eveningBefore.AddHours(1)));
        (await games.SetDateAsync(game, team, captain.Actor, new DateOnly(2026, 3, 13), ct))
            .IsSuccess.Should()
            .BeTrue();

        var (secondTick, secondBot) = CreateScheduler(db, eveningBefore.AddDays(7));
        await secondTick.RunTickAsync(ct);

        secondBot.SentTexts(9060).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).Should().ContainSingle();
    }

    // Someone who joins after a slot's time already knows what it would tell them. Alice joins
    // half an hour before kickoff and gets nothing; Bob joined that afternoon, after the morning
    // slot but before the before-start one, so that is the only one he gets.
    [Test]
    public async Task ASignupMadeAfterASlotCameDueIsNotRemindedOfIt()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9061, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        var alice = await SeedPlayerAsync(db, 90611, ct, displayName: "Alice");
        var bob = await SeedPlayerAsync(db, 90612, ct, displayName: "Bob");
        await SeedSignupAsync(db, game, bob, startsAt.AddHours(-3), ct);
        await SeedSignupAsync(db, game, alice, startsAt.AddMinutes(-30), ct);
        await SeedMembershipAsync(db, team, alice, ReminderChannel.Group, ct);
        await SeedMembershipAsync(db, team, bob, ReminderChannel.Group, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddMinutes(-29));

        await scheduler.RunTickAsync(ct);

        var reminders = bot.SentTexts(9061).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).ToList();
        reminders.Should().ContainSingle().Which.Should().Contain("starts soon").And.Contain("Bob");
        reminders.Single().Should().NotContain("Alice");
    }

    // The rule is about when you signed up, not when you started playing: Bob was on the reserve
    // when the slot came due and moved up after it, and being promoted is news worth reminding
    // him of.
    [Test]
    public async Task AReservePromotedAfterTheSlotIsStillReminded()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9062, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 1, ct);
        var alice = await SeedPlayerAsync(db, 90621, ct, displayName: "Alice");
        var bob = await SeedPlayerAsync(db, 90622, ct, displayName: "Bob");
        await SeedSignupAsync(db, game, alice, startsAt.AddDays(-3), ct);
        await SeedSignupAsync(db, game, bob, startsAt.AddDays(-3).AddMinutes(1), ct);
        await SeedMembershipAsync(db, team, alice, ReminderChannel.Off, ct);
        await SeedMembershipAsync(
            db,
            team,
            bob,
            ReminderChannel.Group,
            ct,
            morningOf: ReminderChannel.Off,
            beforeStart: ReminderChannel.Off
        );
        // Evening-before is due at 19:00 UTC; Alice drops at 21:00, which moves Bob up.
        var dropAt = new DateTimeOffset(2026, 3, 5, 21, 0, 0, TimeSpan.Zero);
        var aliceSignup = await db.Signups.SingleAsync(s => s.PlayerId == alice.Id, ct);
        aliceSignup.CancelledAt = dropAt;
        await db.SaveChangesAsync(ct);
        var (scheduler, bot) = CreateScheduler(db, dropAt.AddMinutes(1));

        await scheduler.RunTickAsync(ct);

        bot.SentTexts(9062)
            .Where(t => t.Contains("Reminder", StringComparison.Ordinal))
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("Bob");
    }

    [Test]
    public async Task ADeclinedGameNeverFiresAReminder()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9017, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        game.DeclinedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        var alice = await SeedPlayerAsync(db, 9017, ct);
        await SeedSignupAsync(db, game, alice, startsAt.AddDays(-3), ct);
        await SeedMembershipAsync(db, team, alice, ReminderChannel.Group, ct);
        var (scheduler, bot) = CreateScheduler(db, new DateTimeOffset(2026, 3, 5, 19, 0, 0, TimeSpan.Zero));

        await scheduler.RunTickAsync(ct);

        bot.SentTexts(9017).Where(t => t.Contains("Reminder", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Test]
    public async Task EveryTickRefreshesTheBoardEvenWithNoGames()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        _ = await SeedTeamAsync(db, chatId: 9018, ct);
        var (scheduler, bot) = CreateScheduler(db, DateTimeOffset.UtcNow);

        await scheduler.RunTickAsync(ct);

        bot.SentTexts(9018).Should().ContainSingle(t => t.Contains("No upcoming games yet", StringComparison.Ordinal));
    }

    [Test]
    public async Task ADialogUntouchedForTwentyMinutesIsExpired()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 9021, ct);
        var player = await SeedPlayerAsync(db, telegramUserId: 9021, ct);
        var now = DateTimeOffset.UtcNow;
        db.DialogStates.Add(
            new DialogState
            {
                TeamId = team.Id,
                PlayerId = player.Id,
                ChatId = team.ChatId,
                Kind = DialogKinds.NewFranchise,
                Step = "",
                Data = "{}",
                CreatedAt = now.AddMinutes(-25),
                UpdatedAt = now.AddMinutes(-21),
            }
        );
        await db.SaveChangesAsync(ct);
        var (scheduler, _) = CreateScheduler(db, now);

        await scheduler.RunTickAsync(ct);

        (await db.DialogStates.CountAsync(d => d.TeamId == team.Id, ct)).Should().Be(0);
    }

    [Test]
    public async Task ADialogUpdatedRecentlySurvivesTheTick()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 9022, ct);
        var player = await SeedPlayerAsync(db, telegramUserId: 9022, ct);
        var now = DateTimeOffset.UtcNow;
        db.DialogStates.Add(
            new DialogState
            {
                TeamId = team.Id,
                PlayerId = player.Id,
                ChatId = team.ChatId,
                Kind = DialogKinds.NewFranchise,
                Step = "",
                Data = "{}",
                CreatedAt = now.AddMinutes(-5),
                UpdatedAt = now.AddMinutes(-5),
            }
        );
        await db.SaveChangesAsync(ct);
        var (scheduler, _) = CreateScheduler(db, now);

        await scheduler.RunTickAsync(ct);

        (await db.DialogStates.CountAsync(d => d.TeamId == team.Id, ct)).Should().Be(1);
    }

    // Telegram permanently invalidates a group's chat id the moment it's upgraded to a
    // supergroup — every send against the old id then fails with exactly this, forever, with
    // no way to recover on its own unless the stored id gets corrected.
    [Test]
    public async Task ATeamsMigratedChatIdIsUpdatedInsteadOfFailingForever()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 9019, ct);
        var (scheduler, bot) = CreateScheduler(db, DateTimeOffset.UtcNow);
        bot.SendRequest(Arg.Any<SendMessageRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(
                new ApiRequestException(
                    "Bad Request: group chat was upgraded to a supergroup chat",
                    400,
                    new ResponseParameters { MigrateToChatId = -1009999999999 }
                )
            );

        await scheduler.RunTickAsync(ct);

        (await db.Teams.AsNoTracking().SingleAsync(t => t.Id == team.Id, ct))
            .ChatId.Should()
            .Be(new TelegramChatId(-1009999999999));
    }

    // The real failure mode observed in practice: Telegram's own my_chat_member "added"
    // event for the new chat id arrives and bootstraps a fresh team before this tick catches
    // up to the migration — Team.ChatId's unique index means a blind overwrite would just
    // fail a different way forever instead. That fresh team is never actually configured
    // (SeedTeamAsync here sets a timezone but never a BoardMessageId — nobody's run
    // /myreminders or seen a Board from it), so it's the one that retires; the real team
    // takes over the new chat id it should have had all along, keeping its history intact.
    [Test]
    public async Task ATeamIsRetiredRatherThanCollidingWhenAFreshTeamAlreadyOwnsTheMigratedChatId()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var realTeam = await SeedTeamAsync(db, chatId: 9020, ct);
        var bootstrapTeam = await SeedTeamAsync(db, chatId: -1009999999998, ct);
        var (scheduler, bot) = CreateScheduler(db, DateTimeOffset.UtcNow);
        // Only the real team's own send fails this way — Telegram never returns this error
        // for a chat id that's already current, which is exactly what makes bootstrapTeam
        // fresh.
        bot.SendRequest(Arg.Is<SendMessageRequest>(r => r.ChatId!.Identifier == 9020), Arg.Any<CancellationToken>())
            .ThrowsAsync(
                new ApiRequestException(
                    "Bad Request: group chat was upgraded to a supergroup chat",
                    400,
                    new ResponseParameters { MigrateToChatId = -1009999999998 }
                )
            );

        await scheduler.RunTickAsync(ct);

        var refreshedReal = await db.Teams.AsNoTracking().SingleAsync(t => t.Id == realTeam.Id, ct);
        refreshedReal.ChatId.Should().Be(new TelegramChatId(-1009999999998));
        refreshedReal.DeactivatedAt.Should().BeNull();
        (await db.Teams.IgnoreQueryFilters().AsNoTracking().SingleAsync(t => t.Id == bootstrapTeam.Id, ct))
            .DeactivatedAt.Should()
            .NotBeNull();
    }

    // The reactive half of TeamBootstrapService.HandleRemovedAsync: if the proactive
    // my_chat_member "removed" event is ever missed or delayed, every send against a kicked
    // team keeps returning this same 403 forever unless the scheduler deactivates it itself.
    [Test]
    public async Task ATeamIsDeactivatedReactivelyWhenTheBotWasKicked()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 9023, ct);
        var (scheduler, bot) = CreateScheduler(db, DateTimeOffset.UtcNow);
        bot.SendRequest(Arg.Any<SendMessageRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ApiRequestException("Forbidden: bot was kicked from the supergroup chat", 403));

        await scheduler.RunTickAsync(ct);

        (await db.Teams.IgnoreQueryFilters().AsNoTracking().SingleAsync(t => t.Id == team.Id, ct))
            .DeactivatedAt.Should()
            .NotBeNull();
    }

    // Mirrors MessageEditDebouncerTests' pattern: the debouncer flushes on a real timer, so an
    // assertion on an edit has to poll for it rather than check immediately after the tick.
    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, ct);
        }
    }

    // The Board is verified every tick because there is one of it; announcements are verified
    // one per tick so that probing them can't cost an edit per game every 30 seconds. What
    // matters is that the cycle actually goes round rather than revisiting the same game.
    [Test]
    public async Task TheAnnouncementCheckVisitsADifferentGameOnEachTick()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9030, ct);
        var first = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        first.AnnouncementMessageId = new TelegramMessageId(501);
        var second = await SeedSecondGameAsync(db, team, first, startsAt.AddDays(1), ct);
        await db.SaveChangesAsync(ct);

        // Both announcements were deleted from the chat — the incident this exists for.
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddHours(-2));
        bot.SendRequest(
                Arg.Is<EditMessageTextRequest>(r => r.MessageId == 501 || r.MessageId == 502),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new ApiRequestException("Bad Request: message to edit not found", 400));

        await scheduler.RunTickAsync(ct, tickNumber: 0);

        var afterFirstTick = await db.Games.AsNoTracking().Where(g => g.TeamId == team.Id).ToListAsync(ct);
        afterFirstTick.Single(g => g.Id == first.Id).AnnouncementMessageId.Should().NotBe(new TelegramMessageId(501));
        afterFirstTick.Single(g => g.Id == second.Id).AnnouncementMessageId.Should().Be(new TelegramMessageId(502));

        await scheduler.RunTickAsync(ct, tickNumber: 1);

        var afterSecondTick = await db.Games.AsNoTracking().Where(g => g.TeamId == team.Id).ToListAsync(ct);
        afterSecondTick.Single(g => g.Id == second.Id).AnnouncementMessageId.Should().NotBe(new TelegramMessageId(502));
    }

    // An announcement that is still there is edited in place, not reposted — otherwise the
    // check would litter the chat with a duplicate every tick.
    [Test]
    public async Task TheAnnouncementCheckLeavesALiveAnnouncementWhereItIs()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9031, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 5, ct);
        game.AnnouncementMessageId = new TelegramMessageId(601);
        await db.SaveChangesAsync(ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddHours(-2));

        await scheduler.RunTickAsync(ct, tickNumber: 0);

        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct))
            .AnnouncementMessageId.Should()
            .Be(new TelegramMessageId(601));
        // The venue line is the announcement's own; the Board lists the same title, so matching
        // on that would find the Board this tick posted and prove nothing.
        bot.SentTexts(9031).Should().NotContain(t => t.Contains("📍 The Pub", StringComparison.Ordinal));
    }

    // SeedGameAsync derives its creator's Telegram id from the chat id, so a second game for
    // the same team has to reuse that creator rather than seed a colliding one.
    private static async Task<Game> SeedSecondGameAsync(
        QuizrDb db,
        Team team,
        Game first,
        DateTimeOffset startsAt,
        CancellationToken ct
    )
    {
        var game = new Game
        {
            TeamId = team.Id,
            Title = "Second Quiz Night",
            Venue = "The Pub",
            StartsAt = startsAt,
            Capacity = 5,
            AnnouncementMessageId = new TelegramMessageId(502),
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedByPlayerId = first.CreatedByPlayerId,
        };
        db.Games.Add(game);
        await db.SaveChangesAsync(ct);
        return game;
    }

    [Test]
    public async Task TheFourthSignupMakesTheScheduleAskACaptainToRegisterTheTeam()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9040, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var captain = await SeedCaptainAsync(db, team, 904001, ct);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904010, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        var dm = DmsTo(bot, captain).Should().ContainSingle().Subject;
        dm.Text.Should().Contain("Quiz Night").And.Contain("registered");
        var button = ((InlineKeyboardMarkup)dm.ReplyMarkup!).InlineKeyboard.Single().Single();
        button.CallbackData.Should().Be(CallbackData.Format(CallbackData.TeamRegistered, game.Id));
        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct))
            .RegistrationReminderSentAt.Should()
            .NotBeNull();
    }

    [Test]
    public async Task ThreeSignupsAskNobodyToRegister()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9041, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var captain = await SeedCaptainAsync(db, team, 904101, ct);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904110, count: 3, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, captain).Should().BeEmpty();
    }

    [Test]
    public async Task GuestsCountTowardsTheFour()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9042, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var captain = await SeedCaptainAsync(db, team, 904201, ct);
        var inviters = await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904210, count: 2, ct);
        db.Signups.AddRange(
            new Signup
            {
                GameId = game.Id,
                InvitedByPlayerId = inviters[0].Id,
                CreatedAt = startsAt.AddDays(-2),
            },
            new Signup
            {
                GameId = game.Id,
                GuestName = "Nina",
                CreatedAt = startsAt.AddDays(-2).AddMinutes(1),
            }
        );
        await db.SaveChangesAsync(ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, captain).Should().ContainSingle();
    }

    [Test]
    public async Task ASignupThatWasCancelledDoesNotCountTowardsTheFour()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9043, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var captain = await SeedCaptainAsync(db, team, 904301, ct);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904310, count: 4, ct);
        var dropped = await db.Signups.FirstAsync(s => s.GameId == game.Id, ct);
        dropped.CancelledAt = startsAt.AddDays(-2);
        await db.SaveChangesAsync(ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, captain).Should().BeEmpty();
    }

    [Test]
    public async Task TheCaptainIsAskedOncePerGameNotOncePerTick()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9044, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var captain = await SeedCaptainAsync(db, team, 904401, ct);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904410, count: 5, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);
        await scheduler.RunTickAsync(ct);

        DmsTo(bot, captain).Should().ContainSingle();
    }

    [Test]
    public async Task ACaptainWhoSaidTheTeamIsRegisteredIsNotAsked()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9045, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        game.TeamRegisteredAt = startsAt.AddDays(-3);
        await db.SaveChangesAsync(ct);
        var captain = await SeedCaptainAsync(db, team, 904501, ct);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904510, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, captain).Should().BeEmpty();
    }

    [Test]
    public async Task EveryCaptainIsAskedAndAMemberWhoIsNotOneIsNot()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9046, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var first = await SeedCaptainAsync(db, team, 904601, ct);
        var second = await SeedCaptainAsync(db, team, 904602, ct);
        var members = await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904610, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, first).Should().ContainSingle();
        DmsTo(bot, second).Should().ContainSingle();
        DmsTo(bot, members[0]).Should().BeEmpty();
    }

    [Test]
    public async Task AChatAdminWithNoExplicitGrantIsAskedIfTheyOptedIn()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9047, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var admin = await SeedCaptainAsync(db, team, 904701, ct, isCaptain: false);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904710, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));
        bot.SendRequest(Arg.Any<GetChatMemberRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                call.Arg<GetChatMemberRequest>().UserId == admin.TelegramUserId.Value
                    ? new ChatMemberAdministrator
                    {
                        User = new User { Id = admin.TelegramUserId.Value, FirstName = "A" },
                    }
                    : new ChatMemberMember
                    {
                        User = new User { Id = 0, FirstName = "" },
                    }
            );

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, admin).Should().ContainSingle();
    }

    [Test]
    public async Task SomeoneWhoOptedInAndIsNoLongerACaptainIsNotAsked()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9051, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var demoted = await SeedCaptainAsync(db, team, 905101, ct, isCaptain: false);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 905110, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, demoted).Should().BeEmpty();
    }

    [Test]
    public async Task NobodyIsAskedUntilTheyOptIn()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9052, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var captain = await SeedCaptainAsync(db, team, 905201, ct, registrationReminder: ReminderChannel.Off);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 905210, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, captain).Should().BeEmpty();
        // Nobody to ask means the once-only claim was not spent.
        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct))
            .RegistrationReminderSentAt.Should()
            .BeNull();
    }

    [Test]
    public async Task ACaptainWhoOptsInLaterIsStillAskedAboutAGameThatIsAlreadyFull()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9053, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var captain = await SeedCaptainAsync(db, team, 905301, ct, registrationReminder: ReminderChannel.Off);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 905310, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));
        await scheduler.RunTickAsync(ct);

        var membership = await db.Memberships.SingleAsync(m => m.PlayerId == captain.Id, ct);
        membership.RegistrationReminder = ReminderChannel.Dm;
        await db.SaveChangesAsync(ct);
        await scheduler.RunTickAsync(ct);

        DmsTo(bot, captain).Should().ContainSingle();
    }

    [Test]
    public async Task TheDmNamesTheTeamSoACaptainOfSeveralCanTellThemApart()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9054, ct);
        team.Name = "Brainy Badgers";
        await db.SaveChangesAsync(ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var captain = await SeedCaptainAsync(db, team, 905401, ct);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 905410, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, captain).Single().Text.Should().Contain("Brainy Badgers");
    }

    [Test]
    public async Task TheGroupChannelPostsOneMessageInTheTeamChatTaggingEveryoneWhoChoseIt()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9055, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        game.AnnouncementMessageId = new TelegramMessageId(77);
        await db.SaveChangesAsync(ct);
        var first = await SeedCaptainAsync(db, team, 905501, ct, registrationReminder: ReminderChannel.Group);
        var second = await SeedCaptainAsync(db, team, 905502, ct, registrationReminder: ReminderChannel.Group);
        var privateOne = await SeedCaptainAsync(db, team, 905503, ct, registrationReminder: ReminderChannel.Dm);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 905510, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        var posts = bot.SentReplies(9055).Where(r => r.Text.Contains("registered", StringComparison.Ordinal)).ToList();
        var post = posts.Should().ContainSingle().Subject;
        post.Text.Should().Contain("Player905501").And.Contain("Player905502").And.NotContain("Player905503");
        post.ReplyToMessageId.Should().Be(77);
        DmsTo(bot, first).Should().BeEmpty();
        DmsTo(bot, second).Should().BeEmpty();
        DmsTo(bot, privateOne).Should().ContainSingle();
    }

    [Test]
    public async Task AFailedGroupPostGivesTheClaimBackSoTheNextTickTriesAgain()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9056, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        await SeedCaptainAsync(db, team, 905601, ct, registrationReminder: ReminderChannel.Group);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 905610, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));
        bot.SendRequest(Arg.Is<SendMessageRequest>(r => r.ChatId!.Identifier == 9056), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ApiRequestException("Bad Request: chat not found", 400));

        await scheduler.RunTickAsync(ct);

        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct))
            .RegistrationReminderSentAt.Should()
            .BeNull();
    }

    [Test]
    public async Task AGamesOwnThresholdDecidesWhenItIsDue()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9057, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        game.RegistrationThreshold = 6;
        await db.SaveChangesAsync(ct);
        var captain = await SeedCaptainAsync(db, team, 905701, ct);
        var members = await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 905710, count: 5, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);
        DmsTo(bot, captain).Should().BeEmpty();

        var sixth = await SeedPlayerAsync(db, 905720, ct);
        await SeedSignupAsync(db, game, sixth, startsAt.AddDays(-3).AddMinutes(10), ct);
        await scheduler.RunTickAsync(ct);

        members.Should().HaveCount(5);
        DmsTo(bot, captain).Should().ContainSingle();
    }

    [Test]
    public async Task ACaptainWhoNeverStartedTheBotIsSkippedAndTheOthersAreStillAsked()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9048, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var silent = await SeedCaptainAsync(db, team, 904801, ct, dmEnabled: false);
        var reachable = await SeedCaptainAsync(db, team, 904802, ct);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904810, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, silent).Should().BeEmpty();
        DmsTo(bot, reachable).Should().ContainSingle();
    }

    [Test]
    public async Task ACaptainWhoBlockedTheBotLosesTheFlagAndDoesNotStopTheOthers()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9049, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var blocked = await SeedCaptainAsync(db, team, 904901, ct);
        var reachable = await SeedCaptainAsync(db, team, 904902, ct);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 904910, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddDays(-2));
        bot.SendRequest(Arg.Is<SendMessageRequest>(r => r.ChatId!.Identifier == 904901), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ApiRequestException("Forbidden: bot was blocked by the user", 403));

        await scheduler.RunTickAsync(ct);

        (await db.Players.AsNoTracking().SingleAsync(p => p.Id == blocked.Id, ct)).DmEnabled.Should().BeFalse();
        DmsTo(bot, reachable).Should().ContainSingle();
    }

    [Test]
    public async Task AGameThatHasAlreadyStartedIsNotAskedAbout()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var startsAt = new DateTimeOffset(2026, 3, 6, 19, 0, 0, TimeSpan.Zero);
        var team = await SeedTeamAsync(db, chatId: 9050, ct);
        var game = await SeedGameAsync(db, team, startsAt, capacity: 18, ct);
        var captain = await SeedCaptainAsync(db, team, 905001, ct);
        await SeedMemberSignupsAsync(db, game, startsAt, firstTelegramUserId: 905010, count: 4, ct);
        var (scheduler, bot) = CreateScheduler(db, startsAt.AddMinutes(30));

        await scheduler.RunTickAsync(ct);

        DmsTo(bot, captain).Should().BeEmpty();
    }

    private static List<SendMessageRequest> DmsTo(ITelegramBotClient bot, Player player) =>
        bot.ReceivedCalls()
            .Select(call => call.GetArguments()[0])
            .OfType<SendMessageRequest>()
            .Where(r =>
                r.EphemeralMessageParameters is null
                && r.ChatId!.Identifier == player.TelegramUserId.Value
                && r.Text.Contains("registered", StringComparison.Ordinal)
            )
            .ToList();

    // Opted in by default, because the reminder is opt-in and most of these tests are about what
    // happens to someone who asked for it.
    private static async Task<Player> SeedCaptainAsync(
        QuizrDb db,
        Team team,
        long telegramUserId,
        CancellationToken ct,
        bool dmEnabled = true,
        ReminderChannel registrationReminder = ReminderChannel.Dm,
        bool isCaptain = true
    )
    {
        var captain = await SeedPlayerAsync(db, telegramUserId, ct, dmEnabled);
        db.Memberships.Add(
            new Membership
            {
                TeamId = team.Id,
                PlayerId = captain.Id,
                IsCaptain = isCaptain,
                RegistrationReminder = registrationReminder,
                JoinedAt = DateTimeOffset.UtcNow,
            }
        );
        await db.SaveChangesAsync(ct);
        return captain;
    }

    private static async Task<List<Player>> SeedMemberSignupsAsync(
        QuizrDb db,
        Game game,
        DateTimeOffset startsAt,
        long firstTelegramUserId,
        int count,
        CancellationToken ct
    )
    {
        var players = new List<Player>();
        for (var i = 0; i < count; i++)
        {
            var player = await SeedPlayerAsync(db, firstTelegramUserId + i, ct);
            await SeedSignupAsync(db, game, player, startsAt.AddDays(-3).AddMinutes(i), ct);
            players.Add(player);
        }

        return players;
    }

    private static (SchedulerService Scheduler, ITelegramBotClient Bot) CreateScheduler(QuizrDb db, DateTimeOffset now)
    {
        var bot = TelegramBotClientTestHelper.Create();
        var clock = new FakeTimeProvider(now);
        // The debouncer runs on the real clock, not the fake business-time one, so an edit
        // (the Board, a finished announcement) actually flushes during the test instead of
        // waiting out a debounce window that never advances.
        var sender = new MessageSender(
            bot,
            new MessageEditDebouncer(
                bot,
                TimeProvider.System,
                TelegramBotClientTestHelper.NullScopeFactory(),
                NullLogger<MessageEditDebouncer>.Instance
            )
        );
        var strings = new Strings();
        var games = new GameService(db, new TeamGuard(db, bot), clock);
        var announcements = new AnnouncementService(db, sender, strings);
        var board = new BoardService(db, sender, bot, strings, NullLogger<BoardService>.Instance);
        var registrationReminders = new RegistrationReminderService(
            db,
            sender,
            new TeamGuard(db, bot),
            strings,
            new PlayerBootstrapService(db, clock),
            NullLogger<RegistrationReminderService>.Instance
        );

        var scheduler = new SchedulerService(
            db,
            sender,
            strings,
            games,
            announcements,
            board,
            registrationReminders,
            clock,
            TestMeterFactory.Metrics(),
            NullLogger<SchedulerService>.Instance
        );

        return (scheduler, bot);
    }

    private static async Task<Team> SeedTeamAsync(QuizrDb db, long chatId, CancellationToken ct)
    {
        var team = new Team
        {
            ChatId = new TelegramChatId(chatId),
            Name = "Test team",
            TimeZoneId = "Europe/Berlin",
            Locale = "en",
            EveningBeforeAt = EveningBeforeAt,
            MorningOfAt = MorningOfAt,
            BeforeStartLead = BeforeStartLead,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Teams.Add(team);
        await db.SaveChangesAsync(ct);
        return team;
    }

    private static async Task<Game> SeedGameAsync(
        QuizrDb db,
        Team team,
        DateTimeOffset startsAt,
        int capacity,
        CancellationToken ct
    )
    {
        var creator = new Player
        {
            TelegramUserId = new TelegramUserId(team.ChatId.Value * 1000),
            DisplayName = "Creator",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Players.Add(creator);
        await db.SaveChangesAsync(ct);

        var game = new Game
        {
            TeamId = team.Id,
            Title = "Quiz Night",
            Venue = "The Pub",
            StartsAt = startsAt,
            Capacity = capacity,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedByPlayerId = creator.Id,
        };
        db.Games.Add(game);
        await db.SaveChangesAsync(ct);
        return game;
    }

    private static async Task<Player> SeedPlayerAsync(
        QuizrDb db,
        long telegramUserId,
        CancellationToken ct,
        bool dmEnabled = true,
        string? displayName = null
    )
    {
        var player = new Player
        {
            TelegramUserId = new TelegramUserId(telegramUserId),
            DisplayName = displayName ?? $"Player{telegramUserId}",
            DmEnabled = dmEnabled,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Players.Add(player);
        await db.SaveChangesAsync(ct);
        return player;
    }

    private static async Task SeedSignupAsync(
        QuizrDb db,
        Game game,
        Player player,
        DateTimeOffset createdAt,
        CancellationToken ct
    )
    {
        db.Signups.Add(
            new Signup
            {
                GameId = game.Id,
                PlayerId = player.Id,
                CreatedAt = createdAt,
            }
        );
        await db.SaveChangesAsync(ct);
    }

    private static async Task SeedMembershipAsync(
        QuizrDb db,
        Team team,
        Player player,
        ReminderChannel eveningBefore,
        CancellationToken ct,
        ReminderChannel? morningOf = null,
        ReminderChannel? beforeStart = null,
        bool remindWhenReserve = false
    )
    {
        db.Memberships.Add(
            new Membership
            {
                TeamId = team.Id,
                PlayerId = player.Id,
                EveningBefore = eveningBefore,
                MorningOf = morningOf ?? eveningBefore,
                BeforeStart = beforeStart ?? eveningBefore,
                RemindWhenReserve = remindWhenReserve,
                JoinedAt = DateTimeOffset.UtcNow,
            }
        );
        await db.SaveChangesAsync(ct);
    }
}
