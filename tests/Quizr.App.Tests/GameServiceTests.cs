using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Quizr.App.Data;
using Quizr.App.Services;
using Quizr.Domain;
using Quizr.Domain.Entities;
using Quizr.Domain.Extensions;

namespace Quizr.App.Tests;

[ClassDataSource<PostgresFixture>(Shared = SharedType.PerClass)]
public class GameServiceTests
{
    private readonly PostgresFixture _fixture;

    public GameServiceTests(PostgresFixture fixture) => _fixture = fixture;

    [Test]
    public void NextCandidateDatesOnlyReturnsDaysTheScheduleRuns()
    {
        var schedule = new Dictionary<DayOfWeek, TimeOnly>
        {
            [DayOfWeek.Monday] = new TimeOnly(19, 0),
            [DayOfWeek.Thursday] = new TimeOnly(19, 0),
        };
        // 2026-08-31 is a Monday.
        var from = new DateOnly(2026, 8, 31);

        var dates = GameService.NextCandidateDates(from, schedule, 4);

        dates
            .Should()
            .Equal(
                new DateOnly(2026, 8, 31),
                new DateOnly(2026, 9, 3),
                new DateOnly(2026, 9, 7),
                new DateOnly(2026, 9, 10)
            );
    }

    // Regression: an empty schedule used to loop until DateOnly overflowed, since no day of
    // the week could ever match.
    [Test]
    public void NextCandidateDatesReturnsNoneForAnEmptySchedule()
    {
        var dates = GameService.NextCandidateDates(new DateOnly(2026, 8, 31), new Dictionary<DayOfWeek, TimeOnly>(), 8);

        dates.Should().BeEmpty();
    }

    [Test]
    public async Task PreviewFranchiseTitleAsyncNumbersSequentially()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var (team, franchise, captain) = await SeedFranchiseAsync(db, chatId: 6101, ct);
        var service = new GameService(db, captain.Guard, new FakeTimeProvider());

        (await service.PreviewFranchiseTitleAsync(franchise, ct)).Should().Be($"{franchise.Name} #1");

        await service.CreateFromFranchiseAsync(
            team,
            captain.Actor,
            franchise,
            $"{franchise.Name} #1",
            new DateOnly(2026, 9, 7),
            franchise.Schedule[DayOfWeek.Monday],
            franchise.DefaultVenue!,
            franchise.DefaultCapacity!.Value,
            franchise.DefaultPrice,
            null,
            [],
            ct
        );

        (await service.PreviewFranchiseTitleAsync(franchise, ct)).Should().Be($"{franchise.Name} #2");
    }

    [Test]
    public async Task CreateFromFranchiseAsyncComputesStartsAtFromTheScheduleTime()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var (team, franchise, captain) = await SeedFranchiseAsync(db, chatId: 6102, ct);
        var service = new GameService(db, captain.Guard, new FakeTimeProvider());

        // 2026-09-07 is a Monday — franchise plays Mondays at 19:00 Europe/Berlin (CEST, +2).
        var game = (
            await service.CreateFromFranchiseAsync(
                team,
                captain.Actor,
                franchise,
                "Квиз, плиз! #1",
                new DateOnly(2026, 9, 7),
                franchise.Schedule[DayOfWeek.Monday],
                franchise.DefaultVenue!,
                franchise.DefaultCapacity!.Value,
                franchise.DefaultPrice,
                null,
                [],
                ct
            )
        ).Value;

        game.FranchiseId.Should().Be(franchise.Id);
        game.StartsAt.Should().Be(new DateTimeOffset(2026, 9, 7, 17, 0, 0, TimeSpan.Zero));
    }

    // Regression: CreateFromFranchiseAsync used to look the time up from the franchise's own
    // schedule by day of week, which threw for any custom date/time a captain typed in that
    // the schedule doesn't cover (invariant: an absent day is one the franchise doesn't run).
    [Test]
    public async Task CreateFromFranchiseAsyncAcceptsATimeTheScheduleDoesNotCover()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var (team, franchise, captain) = await SeedFranchiseAsync(db, chatId: 6111, ct);
        var service = new GameService(db, captain.Guard, new FakeTimeProvider());

        // 2026-09-08 is a Tuesday — the franchise only plays Mondays.
        var game = (
            await service.CreateFromFranchiseAsync(
                team,
                captain.Actor,
                franchise,
                "Special Tuesday edition",
                new DateOnly(2026, 9, 8),
                new TimeOnly(20, 30),
                franchise.DefaultVenue!,
                franchise.DefaultCapacity!.Value,
                franchise.DefaultPrice,
                null,
                [],
                ct
            )
        ).Value;

        game.StartsAt.Should().Be(new DateTimeOffset(2026, 9, 8, 18, 30, 0, TimeSpan.Zero));
    }

    [Test]
    public async Task CreateOneOffAsyncLeavesFranchiseIdNull()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6103, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6103, ct);
        var service = new GameService(db, captain.Guard, new FakeTimeProvider());

        var game = (
            await service.CreateOneOffAsync(
                team,
                captain.Actor,
                "One-off quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                10,
                null,
                ct
            )
        ).Value;

        game.FranchiseId.Should().BeNull();
        game.Title.Should().Be("One-off quiz");
    }

    [Test]
    public async Task SetCapacityAsyncPromotesAReserveAndRecordsANotification()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6104, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6104, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                1,
                null,
                ct
            )
        ).Value;

        var signups = new SignupService(db, captain.Guard, new FakeTimeProvider());
        var playing = await SeedPlayerAsync(db, telegramUserId: 61041, ct);
        var reserve = await SeedPlayerAsync(db, telegramUserId: 61042, ct);
        await signups.JoinAsync(game, playing.Id, ct);
        var reserveSignup = (await signups.JoinAsync(game, reserve.Id, ct)).Value;

        var promoted = (await gameService.SetCapacityAsync(game, team, captain.Actor, 2, ct)).Value;

        promoted.Select(s => s.Id).Should().ContainSingle(id => id == reserveSignup.Id);
        game.Capacity.Should().Be(2);
        (await db.Notifications.CountAsync(n => n.SignupId == reserveSignup.Id, ct)).Should().Be(1);
    }

    // Nudge's target list: CLAUDE.md/VISION.md says it pings people who signed up and are
    // late, not people who never signed up — so a member with no signup at all must never
    // appear, and neither should someone bumped to the reserve (invariant 2's derived split):
    // they aren't confirmed to play, so "late" doesn't apply to them either.
    [Test]
    public async Task LoadPlayingMembersAsyncIncludesOnlyThePlayingRoster()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6105, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6105, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                1,
                null,
                ct
            )
        ).Value;

        var playing = await SeedMemberAsync(db, team.Id, telegramUserId: 61051, ct);
        var reserve = await SeedMemberAsync(db, team.Id, telegramUserId: 61052, ct);
        var neverSignedUp = await SeedMemberAsync(db, team.Id, telegramUserId: 61053, ct);
        var signups = new SignupService(db, captain.Guard, new FakeTimeProvider());
        await signups.JoinAsync(game, playing.Id, ct);
        await signups.JoinAsync(game, reserve.Id, ct);

        var playingMembers = await gameService.LoadPlayingMembersAsync(game, ct);

        playingMembers.Select(m => m.PlayerId).Should().Equal(playing.Id);
        playingMembers.Select(m => m.PlayerId).Should().NotContain(reserve.Id);
        playingMembers.Select(m => m.PlayerId).Should().NotContain(neverSignedUp.Id);
    }

    [Test]
    public async Task TryNudgeAsyncStampsLastNudgedAtOnFirstCallAndBlocksASecondWithinTheCooldown()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6106, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6106, ct);
        var clock = new FakeTimeProvider();
        var gameService = new GameService(db, captain.Guard, clock);
        var game = (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                10,
                null,
                ct
            )
        ).Value;

        var first = await gameService.TryNudgeAsync(game, ct);
        first.IsSuccess.Should().BeTrue();
        game.LastNudgedAt.Should().Be(clock.GetUtcNow());

        var second = await gameService.TryNudgeAsync(game, ct);
        second.IsSuccess.Should().BeFalse();
        second.Error.Should().BeOfType<BusinessError.NudgeOnCooldown>();

        clock.Advance(TimeSpan.FromMinutes(5));
        var third = await gameService.TryNudgeAsync(game, ct);
        third.IsSuccess.Should().BeTrue();
    }

    [Test]
    public async Task DeclineAsyncStampsDeclinedAtAndRecordsAnAuditEntry()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6107, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6107, ct);
        var clock = new FakeTimeProvider();
        var gameService = new GameService(db, captain.Guard, clock);
        var game = (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                10,
                null,
                ct
            )
        ).Value;

        await gameService.DeclineAsync(game, team, captain.Actor, ct);

        game.DeclinedAt.Should().Be(clock.GetUtcNow());
        var entry = await db.AuditEntries.SingleAsync(e => e.GameId == game.Id, ct);
        entry.Action.Should().Be(AuditActions.GameDeclined);
        entry.ActorPlayerId.Should().Be(captain.PlayerId);
        entry.TeamId.Should().Be(team.Id);
    }

    [Test]
    public async Task FinishAsyncMaterializesParticipationAndRecordsAnAuditEntry()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6108, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6108, ct);
        var clock = new FakeTimeProvider();
        var gameService = new GameService(db, captain.Guard, clock);
        var game = (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                1,
                null,
                ct
            )
        ).Value;

        var signups = new SignupService(db, captain.Guard, clock);
        var playing = await SeedPlayerAsync(db, telegramUserId: 61081, ct);
        var reserve = await SeedPlayerAsync(db, telegramUserId: 61082, ct);
        await signups.JoinAsync(game, playing.Id, ct);
        await signups.JoinAsync(game, reserve.Id, ct);

        // A captain finishing the game manually — the actor is set, unlike the scheduler's own
        // auto-finish call which passes null and so skips the captain check too.
        await gameService.FinishAsync(game, team, captain.Actor, ct);

        game.FinishedAt.Should().Be(clock.GetUtcNow());
        var participations = await db.Participations.Where(p => p.GameId == game.Id).ToListAsync(ct);
        participations.Should().HaveCount(2);
        participations.Single(p => p.PlayerId == playing.Id).Played.Should().BeTrue();
        participations.Single(p => p.PlayerId == reserve.Id).Played.Should().BeFalse();

        var entry = await db.AuditEntries.SingleAsync(e => e.GameId == game.Id, ct);
        entry.Action.Should().Be(AuditActions.GameFinished);
        entry.ActorPlayerId.Should().Be(captain.PlayerId);
    }

    [Test]
    public async Task ReopenAsyncUndoesADeclineAndRecordsAnAuditEntry()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6113, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6113, ct);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 12, 10, 0, 0, TimeSpan.Zero));
        var gameService = new GameService(db, captain.Guard, clock);
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        await gameService.DeclineAsync(game, team, captain.Actor, ct);

        var result = await gameService.ReopenAsync(game, team, captain.Actor, ct);

        result.IsSuccess.Should().BeTrue();
        game.DeclinedAt.Should().BeNull();
        var entry = await db.AuditEntries.SingleAsync(
            e => e.GameId == game.Id && e.Action == AuditActions.GameReopened,
            ct
        );
        entry.ActorPlayerId.Should().Be(captain.PlayerId);
    }

    // A mistaken finish leaves no trace in participation: its rows go, and the real finish
    // writes its own batch from the signups as they stand then — so a player who joined in
    // between is counted, and nobody is counted twice.
    [Test]
    public async Task ReopenAsyncRemovesTheParticipationRowsAndTheNextFinishWritesAFreshBatch()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6114, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6114, ct);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 12, 10, 0, 0, TimeSpan.Zero));
        var gameService = new GameService(db, captain.Guard, clock);
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        var signups = new SignupService(db, captain.Guard, clock);
        var early = await SeedPlayerAsync(db, telegramUserId: 61141, ct);
        var late = await SeedPlayerAsync(db, telegramUserId: 61142, ct);
        await signups.JoinAsync(game, early.Id, ct);
        await gameService.FinishAsync(game, team, captain.Actor, ct);

        var reopened = await gameService.ReopenAsync(game, team, captain.Actor, ct);
        reopened.IsSuccess.Should().BeTrue();
        game.FinishedAt.Should().BeNull();
        (await db.Participations.AsNoTracking().AnyAsync(p => p.GameId == game.Id, ct)).Should().BeFalse();

        clock.Advance(TimeSpan.FromMinutes(1));
        await signups.JoinAsync(game, late.Id, ct);
        await gameService.FinishAsync(game, team, captain.Actor, ct);

        var rows = await db.Participations.AsNoTracking().Where(p => p.GameId == game.Id).ToListAsync(ct);
        rows.Select(p => p.PlayerId).Should().BeEquivalentTo([early.Id, late.Id]);
    }

    [Test]
    public async Task ReopenAsyncRefusesOnceTheGamesTimeHasPassed()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6115, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6115, ct);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 12, 10, 0, 0, TimeSpan.Zero));
        var gameService = new GameService(db, captain.Guard, clock);
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        await gameService.DeclineAsync(game, team, captain.Actor, ct);

        // 19:00 Berlin plus the three hours a game lasts — the moment the scheduler would
        // have finished it, and the moment reopening stops making sense.
        clock.SetUtcNow(game.EndsAt);
        var result = await gameService.ReopenAsync(game, team, captain.Actor, ct);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().BeOfType<BusinessError.GameOver>();
        game.DeclinedAt.Should().NotBeNull();
        (await db.AuditEntries.AnyAsync(e => e.GameId == game.Id && e.Action == AuditActions.GameReopened, ct))
            .Should()
            .BeFalse();
    }

    [Test]
    public async Task ReopenAsyncRefusesAGameThatIsAlreadyLive()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6116, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6116, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);

        var result = await gameService.ReopenAsync(game, team, captain.Actor, ct);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().BeOfType<BusinessError.GameAlreadyLive>();
    }

    private static async Task<Game> CreateGameAsync(
        GameService gameService,
        Team team,
        TestCaptain captain,
        int capacity,
        CancellationToken ct
    ) =>
        (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                capacity,
                null,
                ct
            )
        ).Value;

    [Test]
    public async Task SetTagsAsyncReplacesTheTagList()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6109, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6109, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                10,
                null,
                ct
            )
        ).Value;

        await gameService.SetTagsAsync(game, team, captain.Actor, ["music", "detective"], ct);

        game.Tags.Should().Equal("music", "detective");
    }

    [Test]
    public async Task LoadMemberStatusesAsyncReflectsWhoIsSignedUp()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6110, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6110, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                10,
                null,
                ct
            )
        ).Value;

        var signedUp = await SeedMemberAsync(db, team.Id, telegramUserId: 61101, ct);
        var notSignedUp = await SeedMemberAsync(db, team.Id, telegramUserId: 61102, ct);
        var signups = new SignupService(db, captain.Guard, new FakeTimeProvider());
        await signups.JoinAsync(game, signedUp.Id, ct);

        var statuses = (await gameService.LoadMemberStatusesAsync(game, team, captain.Actor, ct)).Value;

        statuses.Single(s => s.Membership.PlayerId == signedUp.Id).IsSignedUp.Should().BeTrue();
        statuses.Single(s => s.Membership.PlayerId == notSignedUp.Id).IsSignedUp.Should().BeFalse();
    }

    private static async Task<(Team Team, Franchise Franchise, TestCaptain Captain)> SeedFranchiseAsync(
        QuizrDb db,
        long chatId,
        CancellationToken ct
    )
    {
        var team = await SeedTeamAsync(db, chatId, ct);
        var creator = await SeedPlayerAsync(db, telegramUserId: chatId, ct);
        var franchise = new Franchise
        {
            TeamId = team.Id,
            Name = "Квиз, плиз!",
            DefaultVenue = "The Pub",
            DefaultCapacity = 20,
            DefaultPrice = 5m,
            Schedule = new Dictionary<DayOfWeek, TimeOnly> { [DayOfWeek.Monday] = new TimeOnly(19, 0) },
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Franchises.Add(franchise);
        await db.SaveChangesAsync(ct);
        return (team, franchise, await TestCaptain.PromoteAsync(db, team, creator, ct));
    }

    private static async Task<Team> SeedTeamAsync(QuizrDb db, long chatId, CancellationToken ct)
    {
        var team = new Team
        {
            ChatId = new TelegramChatId(chatId),
            Name = "Test team",
            TimeZoneId = "Europe/Berlin",
            Locale = "en",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Teams.Add(team);
        await db.SaveChangesAsync(ct);
        return team;
    }

    [Test]
    public async Task MarkTeamRegisteredAsyncStampsTheGameAndIsIdempotent()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6180, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6180, ct);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 10, 10, 0, 0, TimeSpan.Zero));
        var gameService = new GameService(db, captain.Guard, clock);
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);

        var first = await gameService.MarkTeamRegisteredAsync(game, team, captain.Actor, ct);
        clock.Advance(TimeSpan.FromHours(1));
        var second = await gameService.MarkTeamRegisteredAsync(game, team, captain.Actor, ct);

        first.IsSuccess.Should().BeTrue();
        second.IsSuccess.Should().BeTrue();
        var stored = await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct);
        stored.TeamRegisteredAt.Should().Be(new DateTimeOffset(2026, 9, 10, 10, 0, 0, TimeSpan.Zero));
    }

    [Test]
    public async Task MarkTeamRegisteredAsyncRefusesSomeoneWhoIsNotACaptain()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6181, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6181, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        var outsider = await SeedMemberAsync(db, team.Id, telegramUserId: 61811, ct);

        var result = await gameService.MarkTeamRegisteredAsync(
            game,
            team,
            new Actor(outsider.Id, new TelegramUserId(61811)),
            ct
        );

        result.Error.Should().BeOfType<BusinessError.NotCaptain>();
        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct)).TeamRegisteredAt.Should().BeNull();
    }

    [Test]
    public async Task MarkTeamRegisteredAsyncRefusesAFinishedOrDeclinedGame()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6182, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6182, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var finished = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        var declined = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        await gameService.FinishAsync(finished, team, captain.Actor, ct);
        await gameService.DeclineAsync(declined, team, captain.Actor, ct);

        var onFinished = await gameService.MarkTeamRegisteredAsync(finished, team, captain.Actor, ct);
        var onDeclined = await gameService.MarkTeamRegisteredAsync(declined, team, captain.Actor, ct);

        onFinished.Error.Should().BeOfType<BusinessError.GameAlreadyFinished>();
        onDeclined.Error.Should().BeOfType<BusinessError.RegistrationClosed>();
    }

    [Test]
    public async Task ClearTeamRegisteredAsyncTakesTheMarkBackAndLeavesTheReminderSpent()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6183, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6183, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        game.RegistrationReminderSentAt = DateTimeOffset.UtcNow;
        await gameService.MarkTeamRegisteredAsync(game, team, captain.Actor, ct);

        var result = await gameService.ClearTeamRegisteredAsync(game, team, captain.Actor, ct);

        result.IsSuccess.Should().BeTrue();
        var stored = await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct);
        stored.TeamRegisteredAt.Should().BeNull();
        stored.RegistrationReminderSentAt.Should().NotBeNull();
    }

    [Test]
    public async Task ClearTeamRegisteredAsyncRefusesANonCaptainAndAGameThatIsOver()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6184, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6184, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        await gameService.MarkTeamRegisteredAsync(game, team, captain.Actor, ct);
        var outsider = await SeedMemberAsync(db, team.Id, telegramUserId: 61841, ct);

        var refused = await gameService.ClearTeamRegisteredAsync(
            game,
            team,
            new Actor(outsider.Id, new TelegramUserId(61841)),
            ct
        );
        await gameService.FinishAsync(game, team, captain.Actor, ct);
        var finished = await gameService.ClearTeamRegisteredAsync(game, team, captain.Actor, ct);

        refused.Error.Should().BeOfType<BusinessError.NotCaptain>();
        finished.Error.Should().BeOfType<BusinessError.GameAlreadyFinished>();
        game.TeamRegisteredAt.Should().NotBeNull();
    }

    [Test]
    public async Task SetRegistrationThresholdAsyncOverridesAndRestoresTheDefault()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6185, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6185, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);

        await gameService.SetRegistrationThresholdAsync(game, team, captain.Actor, 6, ct);
        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct)).RegistrationThreshold.Should().Be(6);

        await gameService.SetRegistrationThresholdAsync(game, team, captain.Actor, null, ct);
        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct)).RegistrationThreshold.Should().BeNull();
    }

    [Test]
    public async Task SetRegistrationThresholdAsyncRefusesANonCaptain()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6186, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6186, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        var outsider = await SeedMemberAsync(db, team.Id, telegramUserId: 61861, ct);

        var result = await gameService.SetRegistrationThresholdAsync(
            game,
            team,
            new Actor(outsider.Id, new TelegramUserId(61861)),
            9,
            ct
        );

        result.Error.Should().BeOfType<BusinessError.NotCaptain>();
        game.RegistrationThreshold.Should().BeNull();
    }

    // A franchise is a template, not a live reference: the game gets its own copy, so editing
    // the franchise later never rewrites a game already posted.
    [Test]
    public async Task AGameCreatedFromAFranchiseCopiesItsRegistrationThreshold()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var (team, franchise, captain) = await SeedFranchiseAsync(db, chatId: 6187, ct);
        franchise.DefaultRegistrationThreshold = 7;
        await db.SaveChangesAsync(ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());

        var game = (
            await gameService.CreateFromFranchiseAsync(
                team,
                captain.Actor,
                franchise,
                $"{franchise.Name} #1",
                new DateOnly(2026, 9, 7),
                new TimeOnly(19, 0),
                "The Pub",
                20,
                null,
                null,
                [],
                ct
            )
        ).Value;
        franchise.DefaultRegistrationThreshold = 3;
        await db.SaveChangesAsync(ct);

        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct)).RegistrationThreshold.Should().Be(7);
    }

    // Editing a live game is captain-only, and the check belongs to the operation rather than
    // to whichever screen reached it (STYLE.md) — a stale keyboard, or phase 2's HTTP endpoint,
    // must hit the same refusal the update router does.
    [Test]
    public async Task SettersRejectSomeoneWhoIsNotACaptain()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6112, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6112, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 9, 12),
                new TimeOnly(19, 0),
                10,
                null,
                ct
            )
        ).Value;

        // TelegramBotClientTestHelper's default GetChatMember response is a plain member, so
        // this actor is neither an explicit grant nor a chat admin.
        var outsider = await SeedMemberAsync(db, team.Id, telegramUserId: 61121, ct);
        var outsiderActor = new Actor(outsider.Id, new TelegramUserId(61121));

        var renamed = await gameService.SetTitleAsync(game, team, outsiderActor, "Hijacked", ct);
        var resized = await gameService.SetCapacityAsync(game, team, outsiderActor, 99, ct);
        var moved = await gameService.SetStartTimeAsync(game, team, outsiderActor, new TimeOnly(9, 0), ct);
        var redated = await gameService.SetDateAsync(game, team, outsiderActor, new DateOnly(2026, 9, 19), ct);

        renamed.Error.Should().BeOfType<BusinessError.NotCaptain>();
        resized.Error.Should().BeOfType<BusinessError.NotCaptain>();
        moved.Error.Should().BeOfType<BusinessError.NotCaptain>();
        redated.Error.Should().BeOfType<BusinessError.NotCaptain>();

        var unchanged = await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct);
        unchanged.Title.Should().Be("Quiz");
        unchanged.Capacity.Should().Be(10);
        unchanged.StartsAt.Should().Be(game.StartsAt);
    }

    // Computed fresh from the picked date, never by adding days to the old instant: 2026-03-20
    // is still CET (UTC+1) in Berlin and 2026-04-03 is CEST (UTC+2), so seven-times-24-hours
    // arithmetic would land the game at 20:00.
    [Test]
    public async Task SetDateAsyncKeepsTheLocalStartTimeAcrossADaylightSavingChange()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6188, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6188, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = (
            await gameService.CreateOneOffAsync(
                team,
                captain.Actor,
                "Quiz",
                "The Pub",
                new DateOnly(2026, 3, 20),
                new TimeOnly(19, 0),
                10,
                null,
                ct
            )
        ).Value;

        var result = await gameService.SetDateAsync(game, team, captain.Actor, new DateOnly(2026, 4, 3), ct);

        result.IsSuccess.Should().BeTrue();
        var stored = await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct);
        stored.StartsAt.Should().Be(new DateTimeOffset(2026, 4, 3, 17, 0, 0, TimeSpan.Zero));
    }

    // The point of moving rather than declining and recreating: the queue survives.
    [Test]
    public async Task SetDateAsyncLeavesTheSignupsAndTheirOrderAlone()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6189, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6189, ct);
        var gameService = new GameService(db, captain.Guard, new FakeTimeProvider());
        var game = await CreateGameAsync(gameService, team, captain, capacity: 1, ct);
        var signups = new SignupService(db, captain.Guard, new FakeTimeProvider());
        var first = await SeedPlayerAsync(db, telegramUserId: 61891, ct);
        var second = await SeedPlayerAsync(db, telegramUserId: 61892, ct);
        await signups.JoinAsync(game, first.Id, ct);
        await signups.JoinAsync(game, second.Id, ct);
        var before = await db
            .Signups.AsNoTracking()
            .Where(s => s.GameId == game.Id)
            .OrderBy(s => s.CreatedAt)
            .ToListAsync(ct);

        await gameService.SetDateAsync(game, team, captain.Actor, new DateOnly(2026, 9, 19), ct);

        var after = await db
            .Signups.AsNoTracking()
            .Where(s => s.GameId == game.Id)
            .OrderBy(s => s.CreatedAt)
            .ToListAsync(ct);
        after.Should().BeEquivalentTo(before, options => options.WithStrictOrdering());
        after.Select(s => s.PlayerId).Should().Equal(first.Id, second.Id);
    }

    [Test]
    public async Task MovingAGameToAStartThatHasAlreadyPassedIsRefused()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamAsync(db, chatId: 6190, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6190, ct);
        // 12:00 Berlin on the day of a 19:00 game.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 12, 10, 0, 0, TimeSpan.Zero));
        var gameService = new GameService(db, captain.Guard, clock);
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        var original = game.StartsAt;

        var earlierToday = await gameService.SetStartTimeAsync(game, team, captain.Actor, new TimeOnly(9, 0), ct);
        var yesterday = await gameService.SetDateAsync(game, team, captain.Actor, new DateOnly(2026, 9, 11), ct);

        earlierToday.Error.Should().BeOfType<BusinessError.StartInPast>();
        yesterday.Error.Should().BeOfType<BusinessError.StartInPast>();
        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct)).StartsAt.Should().Be(original);
    }

    // Moved from 19:00 to 21:00 on its own day, at 14:00: the evening-before and morning-of
    // slots are behind us either way, so what was sent for them stays sent — only the
    // before-start reminder has a new time still to come. A promotion record has nothing to do
    // with the time and is never touched.
    [Test]
    public async Task MovingAGameRearmsOnlyTheRemindersWhoseNewTimeIsStillAhead()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamWithRemindersAsync(db, chatId: 6191, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6191, ct);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 12, 12, 0, 0, TimeSpan.Zero));
        var gameService = new GameService(db, captain.Guard, clock);
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        var signup = await SeedSignupWithEveryNotificationAsync(db, game, telegramUserId: 61911, clock, ct);

        await gameService.SetStartTimeAsync(game, team, captain.Actor, new TimeOnly(21, 0), ct);

        (await NotificationKindsAsync(db, signup, ct))
            .Should()
            .BeEquivalentTo([
                NotificationKind.ReservePromotion,
                NotificationKind.ReminderEveningBefore,
                NotificationKind.ReminderMorningOf,
            ]);
    }

    [Test]
    public async Task MovingAGameToAnotherWeekRearmsEveryReminder()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamWithRemindersAsync(db, chatId: 6192, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6192, ct);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 12, 12, 0, 0, TimeSpan.Zero));
        var gameService = new GameService(db, captain.Guard, clock);
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        var signup = await SeedSignupWithEveryNotificationAsync(db, game, telegramUserId: 61921, clock, ct);

        await gameService.SetDateAsync(game, team, captain.Actor, new DateOnly(2026, 9, 19), ct);

        (await NotificationKindsAsync(db, signup, ct)).Should().Equal(NotificationKind.ReservePromotion);
    }

    // Re-entering the time the game already has is not a move: nothing to re-arm, and the
    // router compares instants to decide whether anyone is told.
    [Test]
    public async Task SettingTheTimeAGameAlreadyHasChangesNothing()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var team = await SeedTeamWithRemindersAsync(db, chatId: 6193, ct);
        var captain = await TestCaptain.SeedAsync(db, team, telegramUserId: 6193, ct);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 5, 12, 0, 0, TimeSpan.Zero));
        var gameService = new GameService(db, captain.Guard, clock);
        var game = await CreateGameAsync(gameService, team, captain, capacity: 10, ct);
        var original = game.StartsAt;
        var signup = await SeedSignupWithEveryNotificationAsync(db, game, telegramUserId: 61931, clock, ct);

        var result = await gameService.SetStartTimeAsync(game, team, captain.Actor, new TimeOnly(19, 0), ct);

        result.IsSuccess.Should().BeTrue();
        game.StartsAt.Should().Be(original);
        (await NotificationKindsAsync(db, signup, ct)).Should().HaveCount(4);
    }

    private static async Task<Team> SeedTeamWithRemindersAsync(QuizrDb db, long chatId, CancellationToken ct)
    {
        var team = await SeedTeamAsync(db, chatId, ct);
        team.EveningBeforeAt = new TimeOnly(20, 0);
        team.MorningOfAt = new TimeOnly(9, 0);
        team.BeforeStartLead = TimeSpan.FromHours(2);
        await db.SaveChangesAsync(ct);
        return team;
    }

    private static async Task<Signup> SeedSignupWithEveryNotificationAsync(
        QuizrDb db,
        Game game,
        long telegramUserId,
        TimeProvider clock,
        CancellationToken ct
    )
    {
        var player = await SeedPlayerAsync(db, telegramUserId, ct);
        var signup = new Signup
        {
            GameId = game.Id,
            PlayerId = player.Id,
            CreatedAt = clock.GetUtcNow().AddDays(-3),
        };
        db.Signups.Add(signup);
        await db.SaveChangesAsync(ct);

        foreach (var kind in Enum.GetValues<NotificationKind>())
        {
            await NotificationRecorder.TryRecordAsync(db, signup.Id, kind, clock, ct);
        }

        return signup;
    }

    private static async Task<List<NotificationKind>> NotificationKindsAsync(
        QuizrDb db,
        Signup signup,
        CancellationToken ct
    ) => await db.Notifications.AsNoTracking().Where(n => n.SignupId == signup.Id).Select(n => n.Kind).ToListAsync(ct);

    private static async Task<Player> SeedPlayerAsync(QuizrDb db, long telegramUserId, CancellationToken ct)
    {
        var player = new Player
        {
            TelegramUserId = new TelegramUserId(telegramUserId),
            DisplayName = $"Player {telegramUserId}",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Players.Add(player);
        await db.SaveChangesAsync(ct);
        return player;
    }

    private static async Task<Player> SeedMemberAsync(
        QuizrDb db,
        TeamId teamId,
        long telegramUserId,
        CancellationToken ct
    )
    {
        var player = await SeedPlayerAsync(db, telegramUserId, ct);
        db.Memberships.Add(
            new Membership
            {
                TeamId = teamId,
                PlayerId = player.Id,
                JoinedAt = DateTimeOffset.UtcNow,
            }
        );
        await db.SaveChangesAsync(ct);
        return player;
    }
}
