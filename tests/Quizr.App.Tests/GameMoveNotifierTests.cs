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
using Game = Quizr.Domain.Entities.Game;

namespace Quizr.App.Tests;

[ClassDataSource<PostgresFixture>(Shared = SharedType.PerClass)]
public class GameMoveNotifierTests
{
    // Wed 25 Nov 2026, 19:00 Berlin; it used to be Mon 23 Nov, 19:00.
    private static readonly DateTimeOffset StartsAt = new(2026, 11, 25, 18, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Was = new(2026, 11, 23, 18, 0, 0, TimeSpan.Zero);

    private readonly PostgresFixture _fixture;

    public GameMoveNotifierTests(PostgresFixture fixture) => _fixture = fixture;

    [Test]
    public void ADmIsPreferredWhenOneWasChosenForAnyReminderAndTheBotCanReachThem()
    {
        var membership = Membership(ReminderChannel.Group, ReminderChannel.Dm, ReminderChannel.Off);

        GameMoveNotifier.ChannelFor(membership, Player(dmEnabled: true)).Should().Be(ReminderChannel.Dm);
    }

    [Test]
    public void AnUnreachableDmFallsBackToTheGroupIfTheyChoseItForAnotherReminder()
    {
        var membership = Membership(ReminderChannel.Group, ReminderChannel.Dm, ReminderChannel.Off);

        GameMoveNotifier.ChannelFor(membership, Player(dmEnabled: false)).Should().Be(ReminderChannel.Group);
    }

    // Turning up on the old date costs an evening, which outweighs having muted reminders.
    [Test]
    public void SomeoneWithEveryReminderOffIsStillTaggedInTheGroup()
    {
        var membership = Membership(ReminderChannel.Off, ReminderChannel.Off, ReminderChannel.Off);

        GameMoveNotifier.ChannelFor(membership, Player(dmEnabled: true)).Should().Be(ReminderChannel.Group);
    }

    [Test]
    public void SomeoneWithNoMembershipYetIsTaggedInTheGroup()
    {
        GameMoveNotifier.ChannelFor(null, Player(dmEnabled: true)).Should().Be(ReminderChannel.Group);
    }

    [Test]
    public async Task TheGroupGetsOneReplyToTheAnnouncementTaggingEveryoneNotReachedByDm()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var (team, game) = await SeedGameAsync(db, chatId: 9101, capacity: 1, ct);
        var playing = await SeedMemberSignupAsync(db, team, game, 91011, "Alice", ReminderChannel.Group, ct);
        // Over capacity, and never asked for reserve reminders: told anyway.
        var reserve = await SeedMemberSignupAsync(db, team, game, 91012, "Bob", ReminderChannel.Group, ct);
        var quiet = await SeedMemberSignupAsync(db, team, game, 91013, "Carol", ReminderChannel.Off, ct);
        var direct = await SeedMemberSignupAsync(db, team, game, 91014, "Dave", ReminderChannel.Dm, ct);
        await SeedGuestAsync(db, game, playing, ct);
        var (notifier, bot) = CreateNotifier(db);

        await notifier.NotifyAsync(team, game, Was, ct);

        var replies = bot.SentReplies(9101);
        replies.Should().ContainSingle();
        var (text, replyTo) = replies.Single();
        replyTo.Should().Be(1);
        text.Should().Contain("Alice").And.Contain("Bob").And.Contain("Carol").And.NotContain("Dave");
        text.Should().Contain("Wed, 25 Nov, 19:00").And.Contain("Mon, 23 Nov, 19:00");
        bot.SentTexts(quiet.TelegramUserId.Value).Should().BeEmpty();
        bot.SentTexts(reserve.TelegramUserId.Value).Should().BeEmpty();
        bot.SentTexts(direct.TelegramUserId.Value).Should().ContainSingle();
    }

    [Test]
    public async Task ADmNamesTheTeamAndLinksTheAnnouncementInASupergroup()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var (team, game) = await SeedGameAsync(db, chatId: -1009102, capacity: 5, ct);
        var alice = await SeedMemberSignupAsync(db, team, game, 91021, "Alice", ReminderChannel.Dm, ct);
        var (notifier, bot) = CreateNotifier(db);

        await notifier.NotifyAsync(team, game, Was, ct);

        var dm = bot.SentTexts(alice.TelegramUserId.Value).Should().ContainSingle().Subject;
        dm.Should().Contain("Pub Brains").And.Contain("""<a href="https://t.me/c/9102/1">Quiz Night</a>""");
        bot.SentTexts(-1009102).Should().BeEmpty();
    }

    // A basic group has no message-link scheme at all (AnnouncementLink), so the title stays
    // plain text rather than becoming a link that goes nowhere.
    [Test]
    public async Task ADmFromABasicGroupCarriesNoLink()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var (team, game) = await SeedGameAsync(db, chatId: -9103, capacity: 5, ct);
        var alice = await SeedMemberSignupAsync(db, team, game, 91031, "Alice", ReminderChannel.Dm, ct);
        var (notifier, bot) = CreateNotifier(db);

        await notifier.NotifyAsync(team, game, Was, ct);

        var dm = bot.SentTexts(alice.TelegramUserId.Value).Should().ContainSingle().Subject;
        dm.Should().Contain("Quiz Night").And.NotContain("<a ");
    }

    [Test]
    public async Task ARefusedDmClearsTheFlagAndTagsThemInTheGroupInstead()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var (team, game) = await SeedGameAsync(db, chatId: 9104, capacity: 5, ct);
        var blocked = await SeedMemberSignupAsync(db, team, game, 91041, "Alice", ReminderChannel.Dm, ct);
        var reachable = await SeedMemberSignupAsync(db, team, game, 91042, "Bob", ReminderChannel.Dm, ct);
        var (notifier, bot) = CreateNotifier(db);
        bot.SendRequest(Arg.Is<SendMessageRequest>(r => r.ChatId!.Identifier == 91041), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ApiRequestException("Forbidden: bot was blocked by the user", 403));

        await notifier.NotifyAsync(team, game, Was, ct);

        (await db.Players.AsNoTracking().SingleAsync(p => p.Id == blocked.Id, ct)).DmEnabled.Should().BeFalse();
        bot.SentTexts(reachable.TelegramUserId.Value).Should().ContainSingle();
        bot.SentReplies(9104).Should().ContainSingle().Which.Text.Should().Contain("Alice").And.NotContain("Bob");
    }

    // DMs are in the person's own language, the group post in the team's.
    [Test]
    public async Task ADmIsWrittenInTheRecipientsOwnLanguage()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var (team, game) = await SeedGameAsync(db, chatId: 9105, capacity: 5, ct);
        var lena = await SeedMemberSignupAsync(db, team, game, 91051, "Лена", ReminderChannel.Dm, ct);
        lena.Locale = "ru";
        await db.SaveChangesAsync(ct);
        var (notifier, bot) = CreateNotifier(db);

        await notifier.NotifyAsync(team, game, Was, ct);

        bot.SentTexts(lena.TelegramUserId.Value).Should().ContainSingle().Which.Should().Contain("переносится");
    }

    private static (GameMoveNotifier Notifier, ITelegramBotClient Bot) CreateNotifier(QuizrDb db)
    {
        var bot = TelegramBotClientTestHelper.Create();
        var clock = new FakeTimeProvider();
        var sender = new MessageSender(
            bot,
            new MessageEditDebouncer(
                bot,
                clock,
                TelegramBotClientTestHelper.NullScopeFactory(),
                NullLogger<MessageEditDebouncer>.Instance
            )
        );
        var notifier = new GameMoveNotifier(
            db,
            sender,
            new Strings(),
            new PlayerBootstrapService(db, clock),
            NullLogger<GameMoveNotifier>.Instance
        );
        return (notifier, bot);
    }

    private static Membership Membership(
        ReminderChannel eveningBefore,
        ReminderChannel morningOf,
        ReminderChannel beforeStart
    ) =>
        new()
        {
            TeamId = new TeamId(1),
            PlayerId = new PlayerId(1),
            EveningBefore = eveningBefore,
            MorningOf = morningOf,
            BeforeStart = beforeStart,
        };

    private static Player Player(bool dmEnabled) =>
        new()
        {
            TelegramUserId = new TelegramUserId(1),
            DisplayName = "Alice",
            DmEnabled = dmEnabled,
        };

    private static async Task<(Team Team, Game Game)> SeedGameAsync(
        QuizrDb db,
        long chatId,
        int capacity,
        CancellationToken ct
    )
    {
        var team = new Team
        {
            ChatId = new TelegramChatId(chatId),
            Name = "Pub Brains",
            TimeZoneId = "Europe/Berlin",
            Locale = "en",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Teams.Add(team);

        var creator = new Player
        {
            TelegramUserId = new TelegramUserId(Math.Abs(chatId) * 1000),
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
            StartsAt = StartsAt,
            Capacity = capacity,
            AnnouncementMessageId = new TelegramMessageId(1),
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedByPlayerId = creator.Id,
        };
        db.Games.Add(game);
        await db.SaveChangesAsync(ct);

        return (team, game);
    }

    // Every reminder on the one channel, which is all ChannelFor looks at; its own preference
    // order is covered by the pure tests above.
    private static async Task<Player> SeedMemberSignupAsync(
        QuizrDb db,
        Team team,
        Game game,
        long telegramUserId,
        string displayName,
        ReminderChannel channel,
        CancellationToken ct
    )
    {
        var player = new Player
        {
            TelegramUserId = new TelegramUserId(telegramUserId),
            DisplayName = displayName,
            DmEnabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Players.Add(player);
        await db.SaveChangesAsync(ct);

        db.Memberships.Add(
            new Membership
            {
                TeamId = team.Id,
                PlayerId = player.Id,
                EveningBefore = channel,
                MorningOf = channel,
                BeforeStart = channel,
                JoinedAt = DateTimeOffset.UtcNow,
            }
        );
        db.Signups.Add(
            new Signup
            {
                GameId = game.Id,
                PlayerId = player.Id,
                CreatedAt = DateTimeOffset.UtcNow,
            }
        );
        await db.SaveChangesAsync(ct);
        return player;
    }

    private static async Task SeedGuestAsync(QuizrDb db, Game game, Player inviter, CancellationToken ct)
    {
        db.Signups.Add(
            new Signup
            {
                GameId = game.Id,
                InvitedByPlayerId = inviter.Id,
                GuestName = "Sasha",
                CreatedAt = DateTimeOffset.UtcNow,
            }
        );
        await db.SaveChangesAsync(ct);
    }
}
