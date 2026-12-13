using System.Globalization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Quizr.App.Calendar;
using Quizr.App.Data;
using Quizr.App.Localization;
using Quizr.App.Services;
using Quizr.App.Telegram;
using Quizr.App.Time;
using Quizr.Domain;
using Quizr.Domain.Entities;
using Telegram.Bot;
using Telegram.Bot.Types;
using Game = Quizr.Domain.Entities.Game;

namespace Quizr.App.Tests;

[ClassDataSource<PostgresFixture>(Shared = SharedType.PerClass)]
public class UpdateRouterSignupLoopTests
{
    private static readonly TimeSpan WindowPastDebounce = TimeSpan.FromSeconds(2);

    private readonly PostgresFixture _fixture;

    public UpdateRouterSignupLoopTests(PostgresFixture fixture) => _fixture = fixture;

    [Test]
    public async Task JoiningRewritesTheAnnouncementWithThePlayersName()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7001, capacity: 5, ct);
        var (router, bot, clock) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(
                7001,
                7001,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await FlushDebouncedEditsAsync(bot, clock, ct);

        bot.EditedTexts()
            .Should()
            .ContainSingle(text => text != null && text.Contains("Alice", StringComparison.Ordinal));
        (await db.Signups.AsNoTracking().CountAsync(s => s.GameId == game.Id && s.CancelledAt == null, ct))
            .Should()
            .Be(1);
    }

    [Test]
    public async Task JoiningTwiceIsRejectedWithAnAlert()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7002, capacity: 5, ct);
        var (router, bot, _) = CreateRouter(db);
        var joinData = CallbackData.Format(CallbackData.Join, game.Id);

        await router.RouteAsync(CallbackUpdate(7002, 7002, "Alice", joinData, announcementMessageId: 1), ct);
        await router.RouteAsync(CallbackUpdate(7002, 7002, "Alice", joinData, announcementMessageId: 1), ct);

        (await db.Signups.AsNoTracking().CountAsync(s => s.GameId == game.Id && s.CancelledAt == null, ct))
            .Should()
            .Be(1);
        bot.AnsweredCallbackAlerts().Should().ContainSingle();
    }

    [Test]
    public async Task BringingAGuestStartsANamingDialogThatANamedReplyResolves()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7003, capacity: 5, ct);
        var (router, bot, clock) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(
                7003,
                7003,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7003,
                7003,
                "Alice",
                CallbackData.Format(CallbackData.Guest, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        var dialog = await db.DialogStates.SingleAsync(d => d.ChatId == new TelegramChatId(7003), ct);
        dialog.Kind.Should().Be(DialogKinds.NameGuest);

        await router.RouteAsync(MessageUpdate(7003, 7003, "Alice", "Sasha"), ct);
        await FlushDebouncedEditsAsync(bot, clock, ct);

        // Scoped to this chat — PostgresFixture shares one database across every test in the
        // class, so an unscoped count picks up other tests' dialogs too.
        (await db.DialogStates.CountAsync(d => d.ChatId == new TelegramChatId(7003), ct)).Should().Be(0);
        var guest = await db.Signups.AsNoTracking().SingleAsync(s => s.GameId == game.Id && s.PlayerId == null, ct);
        guest.GuestName.Should().Be("Sasha");
        bot.EditedTexts()
            .Should()
            .ContainSingle(text => text != null && text.Contains("Sasha", StringComparison.Ordinal));
    }

    [Test]
    public async Task SkippingTheGuestNamePromptLeavesTheGuestAnonymous()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7004, capacity: 5, ct);
        var (router, _, _) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(
                7004,
                7004,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7004,
                7004,
                "Alice",
                CallbackData.Format(CallbackData.Guest, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        var guest = await db.Signups.AsNoTracking().SingleAsync(s => s.GameId == game.Id && s.PlayerId == null, ct);

        await router.RouteAsync(
            CallbackUpdate(
                7004,
                7004,
                "Alice",
                CallbackData.Format(CallbackData.SkipGuestName, guest.Id),
                announcementMessageId: 2
            ),
            ct
        );

        (await db.DialogStates.CountAsync(d => d.ChatId == new TelegramChatId(7004), ct)).Should().Be(0);
        (await db.Signups.AsNoTracking().SingleAsync(s => s.Id == guest.Id, ct)).GuestName.Should().BeNull();
    }

    [Test]
    public async Task DroppingRequiresConfirmationBeforeCancellingTheSignup()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7005, capacity: 5, ct);
        var (router, _, clock) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(
                7005,
                7005,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        await router.RouteAsync(
            CallbackUpdate(
                7005,
                7005,
                "Alice",
                CallbackData.Format(CallbackData.Drop, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        // The first tap only asks for a second — the signup must still be live.
        (await db.Signups.AsNoTracking().CountAsync(s => s.GameId == game.Id && s.CancelledAt == null, ct))
            .Should()
            .Be(1);

        clock.Advance(TapConfirmationService.MinimumGap);
        await router.RouteAsync(
            CallbackUpdate(7005, 7005, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1),
            ct
        );

        (await db.Signups.AsNoTracking().CountAsync(s => s.GameId == game.Id && s.CancelledAt == null, ct))
            .Should()
            .Be(0);
    }

    // The confirmation used to be a private message, which Telegram Android loses when the
    // announcement is far up the chat (issue #23) — leaving no way to drop out at all. The
    // answer to a tap shows wherever the person is scrolled.
    [Test]
    public async Task TheFirstDropTapAsksForASecondWithoutSendingAMessage()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7060, capacity: 5, ct);
        var (router, bot, _) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(7060, 7060, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );

        await router.RouteAsync(
            CallbackUpdate(7060, 7060, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1),
            ct
        );

        bot.AnsweredCallbackAlerts().Should().ContainSingle().Which.Should().Contain("❌ I'm out");
        bot.EphemeralTexts().Should().BeEmpty();
        bot.SentTexts(7060).Should().BeEmpty();
    }

    // A fast double tap can arrive as two callbacks before the first alert is on screen —
    // exactly the mis-tap the confirmation exists to stop. The first tap's time stands, so
    // the next deliberate tap still confirms.
    [Test]
    public async Task ADoubleTapWithinTheMinimumGapDoesNotDrop()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7061, capacity: 5, ct);
        var (router, _, clock) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(7061, 7061, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );
        var drop = CallbackUpdate(7061, 7061, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1);

        await router.RouteAsync(drop, ct);
        await router.RouteAsync(drop, ct);
        (await db.Signups.AsNoTracking().CountAsync(s => s.GameId == game.Id && s.CancelledAt == null, ct))
            .Should()
            .Be(1);

        clock.Advance(TapConfirmationService.MinimumGap);
        await router.RouteAsync(drop, ct);
        (await db.Signups.AsNoTracking().CountAsync(s => s.GameId == game.Id && s.CancelledAt == null, ct))
            .Should()
            .Be(0);
    }

    [Test]
    public async Task ASecondDropTapAfterTheWindowOnlyAsksAgain()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7006, capacity: 5, ct);
        var (router, bot, clock) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(7006, 7006, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );
        var drop = CallbackUpdate(7006, 7006, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1);

        await router.RouteAsync(drop, ct);
        clock.Advance(TapConfirmationService.Window + TimeSpan.FromSeconds(1));
        await router.RouteAsync(drop, ct);

        (await db.Signups.AsNoTracking().CountAsync(s => s.GameId == game.Id && s.CancelledAt == null, ct))
            .Should()
            .Be(1);
        bot.AnsweredCallbackAlerts().Should().HaveCount(2);
    }

    // A guest-name prompt nobody saw must not turn the inviter's next ordinary message into
    // the guest's name, and delete it from the chat.
    [Test]
    public async Task AMessageLongAfterBringingAGuestIsNotTakenAsTheirName()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7062, capacity: 5, ct);
        var (router, bot, clock) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(7062, 7062, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(7062, 7062, "Alice", CallbackData.Format(CallbackData.Guest, game.Id), 1),
            ct
        );

        clock.Advance(DialogService.GuestNameReplyWindow + TimeSpan.FromSeconds(1));
        await router.RouteAsync(MessageUpdate(7062, 7062, "Alice", "See you all on Thursday"), ct);

        (await db.Signups.AsNoTracking().SingleAsync(s => s.GameId == game.Id && s.PlayerId == null, ct))
            .GuestName.Should()
            .BeNull();
        bot.DeletedMessageIds().Should().BeEmpty();
    }

    [Test]
    public async Task ConfirmingADropPromotesTheReserveAndSendsAPromotionMessage()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7007, capacity: 1, ct);
        var (router, bot, clock) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(
                7007,
                7007,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7007,
                7008,
                "Bob",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        await TapTwiceAsync(
            router,
            clock,
            CallbackUpdate(7007, 7007, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1),
            ct
        );

        bot.SentTexts().Should().Contain(text => text.Contains("Bob", StringComparison.Ordinal));
    }

    // A capacity increase can promote several reserves at once — this is what makes that a
    // single "🎉 X, Y moved up!" message rather than one send per person.
    [Test]
    public async Task IncreasingCapacityPromotesMultipleReservesInOneMessage()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7050, capacity: 1, ct);
        var captainId = 7050 * 1000;
        db.Memberships.Add(
            new Membership
            {
                TeamId = game.TeamId,
                PlayerId = game.CreatedByPlayerId,
                IsCaptain = true,
                JoinedAt = DateTimeOffset.UtcNow,
            }
        );
        await db.SaveChangesAsync(ct);
        var (router, bot, _) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(
                7050,
                70501,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7050,
                70502,
                "Bob",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7050,
                70503,
                "Carol",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        await router.RouteAsync(MessageUpdate(7050, captainId, "Creator", "/editgame"), ct);
        await router.RouteAsync(
            CallbackUpdate(
                7050,
                captainId,
                "Creator",
                CallbackData.Format(CallbackData.PickGameToEdit, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7050,
                captainId,
                "Creator",
                CallbackData.Format(CallbackData.EditField, EditGameDialogData.Capacity),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(MessageUpdate(7050, captainId, "Creator", "3"), ct);

        var promotionMessages = bot.SentTexts(7050)
            .Where(text => text.Contains("moved up", StringComparison.Ordinal))
            .ToList();
        promotionMessages.Should().ContainSingle();
        promotionMessages[0].Should().Contain("Bob").And.Contain("Carol");
    }

    // The Date field: a new day at the same local time, the queue untouched, the Board
    // re-sorted straight away, and everyone who asked to hear about this team's games told
    // with a reply hanging off the announcement.
    [Test]
    public async Task EditingTheDateMovesTheGameKeepsTheQueueAndTellsThePlayers()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7067, capacity: 5, ct);
        var captainId = 7067 * 1000;
        await MakeCreatorCaptainAsync(db, game, ct);
        var (router, bot, _) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(7067, 70671, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );
        var alice = await db.Players.SingleAsync(p => p.TelegramUserId == new TelegramUserId(70671), ct);
        var membership = await db.Memberships.SingleAsync(m => m.PlayerId == alice.Id, ct);
        membership.EveningBefore = ReminderChannel.Group;
        await db.SaveChangesAsync(ct);
        var signupBefore = await db.Signups.AsNoTracking().SingleAsync(s => s.GameId == game.Id, ct);
        // Read back rather than taken from the seeded entity: Postgres keeps microseconds, and
        // the router works from what it stored.
        var stored = await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct);
        var local = TeamTime.ConvertToLocal(stored.StartsAt, "Europe/Berlin");
        var newDate = DateOnly.FromDateTime(local.DateTime).AddDays(7);

        await OpenEditFieldAsync(router, 7067, captainId, game, EditGameDialogData.Date, ct);
        await router.RouteAsync(
            MessageUpdate(7067, captainId, "Creator", newDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ct
        );

        var moved = await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct);
        moved
            .StartsAt.Should()
            .Be(TeamTime.ConvertToUtc(newDate, TimeOnly.FromDateTime(local.DateTime), "Europe/Berlin"));
        (await db.Signups.AsNoTracking().SingleAsync(s => s.GameId == game.Id, ct))
            .Should()
            .BeEquivalentTo(signupBefore);
        var notice = bot.SentReplies(7067)
            .Should()
            .ContainSingle(r => r.Text.Contains("has moved", StringComparison.Ordinal))
            .Subject;
        notice.ReplyToMessageId.Should().Be(1);
        notice.Text.Should().Contain("Alice");
    }

    [Test]
    public async Task ADateThatHasAlreadyPassedIsRefusedAndNobodyIsTold()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7068, capacity: 5, ct);
        var captainId = 7068 * 1000;
        await MakeCreatorCaptainAsync(db, game, ct);
        var (router, bot, _) = CreateRouter(db);
        var original = (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct)).StartsAt;

        await OpenEditFieldAsync(router, 7068, captainId, game, EditGameDialogData.Date, ct);
        // The router's fake clock starts in 2000, so this is the past as far as it knows.
        await router.RouteAsync(MessageUpdate(7068, captainId, "Creator", "1999-12-31"), ct);

        (await db.Games.AsNoTracking().SingleAsync(g => g.Id == game.Id, ct)).StartsAt.Should().Be(original);
        bot.EphemeralTexts().Should().Contain(e => e.Text.Contains("in the past", StringComparison.Ordinal));
        bot.SentTexts(7068).Should().BeEmpty();
    }

    private static async Task MakeCreatorCaptainAsync(QuizrDb db, Game game, CancellationToken ct)
    {
        db.Memberships.Add(
            new Membership
            {
                TeamId = game.TeamId,
                PlayerId = game.CreatedByPlayerId,
                IsCaptain = true,
                JoinedAt = DateTimeOffset.UtcNow,
            }
        );
        await db.SaveChangesAsync(ct);
    }

    private static async Task OpenEditFieldAsync(
        UpdateRouter router,
        long chatId,
        long captainId,
        Game game,
        int fieldIndex,
        CancellationToken ct
    )
    {
        await router.RouteAsync(MessageUpdate(chatId, captainId, "Creator", "/editgame"), ct);
        await router.RouteAsync(
            CallbackUpdate(chatId, captainId, "Creator", CallbackData.Format(CallbackData.PickGameToEdit, game.Id), 1),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(chatId, captainId, "Creator", CallbackData.Format(CallbackData.EditField, fieldIndex), 1),
            ct
        );
    }

    // RenderEditGameFieldPicker had no Done button at all — unlike the analogous Franchise
    // field picker, there was no way to dismiss it once shown.
    [Test]
    public async Task DoneClearsTheEditGameFieldPickerKeyboard()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7053, capacity: 5, ct);
        var captainId = 7053 * 1000;
        db.Memberships.Add(
            new Membership
            {
                TeamId = game.TeamId,
                PlayerId = game.CreatedByPlayerId,
                IsCaptain = true,
                JoinedAt = DateTimeOffset.UtcNow,
            }
        );
        await db.SaveChangesAsync(ct);
        var (router, bot, _) = CreateRouter(db);

        await router.RouteAsync(MessageUpdate(7053, captainId, "Creator", "/editgame"), ct);
        await router.RouteAsync(
            CallbackUpdate(
                7053,
                captainId,
                "Creator",
                CallbackData.Format(CallbackData.PickGameToEdit, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        await router.RouteAsync(
            CallbackUpdate(
                7053,
                captainId,
                "Creator",
                CallbackData.Format(CallbackData.CloseView, 0L),
                announcementMessageId: 2
            ),
            ct
        );

        bot.ClearedKeyboards().Should().ContainSingle(r => r.MessageId == 2);
        (await db.DialogStates.CountAsync(d => d.ChatId == new TelegramChatId(7053), ct)).Should().Be(0);
    }

    // A promoted signup can be an anonymous guest (invariant 5 only requires a live inviter,
    // not a name) — there is no name to print, so the notice identifies them the way the
    // roster does, by whoever brought them.
    [Test]
    public async Task PromotingAnAnonymousGuestIdentifiesThemByTheirInviter()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        // Capacity 2: Alice and Bob both play, so Bob's guest lands in reserve — when Alice
        // drops, the guest is next in queue order ahead of Bob, who's already playing.
        var game = await SeedGameAsync(db, chatId: 7051, capacity: 2, ct);
        var (router, bot, clock) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(
                7051,
                70511,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7051,
                70512,
                "Bob",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7051,
                70512,
                "Bob",
                CallbackData.Format(CallbackData.Guest, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        await router.RouteAsync(
            CallbackUpdate(
                7051,
                70511,
                "Alice",
                CallbackData.Format(CallbackData.Drop, game.Id),
                announcementMessageId: 2
            ),
            ct
        );
        clock.Advance(TapConfirmationService.MinimumGap);
        await router.RouteAsync(
            CallbackUpdate(7051, 70511, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1),
            ct
        );

        var promotionMessages = bot.SentTexts(7051)
            .Where(text => text.Contains("moved up", StringComparison.Ordinal))
            .ToList();
        promotionMessages.Should().ContainSingle();
        promotionMessages[0].Should().Contain("""<a href="tg://user?id=70512">Bob</a>'s guest""");
    }

    // A promotion asks something of the person named, so a promoted member is a real mention —
    // the same tg://user link the announcement's own roster uses, which reaches them even with
    // the group muted.
    [Test]
    public async Task PromotingAMemberMentionsThem()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7057, capacity: 1, ct);
        var (router, bot, clock) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(7057, 70571, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(7057, 70572, "Bob", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );

        await TapTwiceAsync(
            router,
            clock,
            CallbackUpdate(7057, 70571, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1),
            ct
        );

        var promotionMessages = bot.SentTexts(7057)
            .Where(text => text.Contains("moved up", StringComparison.Ordinal))
            .ToList();
        promotionMessages.Should().ContainSingle();
        promotionMessages[0].Should().Contain("""<a href="tg://user?id=70572">Bob</a>""");
    }

    // A guest has no Telegram account to notify, so the notice mentions whoever invited them —
    // they are the one who has to act on the seat.
    [Test]
    public async Task PromotingAGuestMentionsTheirInviter()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7054, capacity: 2, ct);
        var (router, bot, clock) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(7054, 70541, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(7054, 70542, "Bob", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(7054, 70542, "Bob", CallbackData.Format(CallbackData.Guest, game.Id), 1),
            ct
        );
        await router.RouteAsync(MessageUpdate(7054, 70542, "Bob", "Sasha"), ct);

        await TapTwiceAsync(
            router,
            clock,
            CallbackUpdate(7054, 70541, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1),
            ct
        );

        var promotionMessages = bot.SentTexts(7054)
            .Where(text => text.Contains("moved up", StringComparison.Ordinal))
            .ToList();
        promotionMessages.Should().ContainSingle();
        promotionMessages[0].Should().Contain("Sasha").And.Contain("""<a href="tg://user?id=70542">Bob</a>""");
    }

    // A team guest has no inviter at all, so there is nobody to mention — the branch that
    // would throw if it read the navigation instead of the id.
    [Test]
    public async Task PromotingATeamGuestNamesThemWithoutAMention()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7055, capacity: 1, ct);
        var (router, bot, clock) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(7055, 70551, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );
        db.Signups.Add(
            new Signup
            {
                GameId = game.Id,
                GuestName = "Sasha",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(1),
            }
        );
        await db.SaveChangesAsync(ct);

        await TapTwiceAsync(
            router,
            clock,
            CallbackUpdate(7055, 70551, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1),
            ct
        );

        var promotionMessages = bot.SentTexts(7055)
            .Where(text => text.Contains("moved up", StringComparison.Ordinal))
            .ToList();
        promotionMessages.Should().ContainSingle();
        promotionMessages[0].Should().Contain("Sasha").And.NotContain("tg://user");
    }

    // A chat carries several open games at once, so "X moved up to Playing" only says which
    // roster changed if it hangs off that game's announcement.
    [Test]
    public async Task ThePromotionNoticeRepliesToTheAnnouncement()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7056, capacity: 1, ct);
        var (router, bot, clock) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(7056, 70561, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(7056, 70562, "Bob", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );

        await TapTwiceAsync(
            router,
            clock,
            CallbackUpdate(7056, 70561, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1),
            ct
        );

        bot.SentReplies(7056)
            .Should()
            .ContainSingle(sent => sent.Text.Contains("moved up", StringComparison.Ordinal))
            .Which.ReplyToMessageId.Should()
            .Be((int)game.AnnouncementMessageId!.Value.Value);
    }

    [Test]
    public async Task ConfirmingADropSurfacesANamedGuestChoiceThatCanBeKept()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7009, capacity: 5, ct);
        var (router, _, clock) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(
                7009,
                7009,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7009,
                7009,
                "Alice",
                CallbackData.Format(CallbackData.Guest, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        var guest = await db.Signups.AsNoTracking().SingleAsync(s => s.GameId == game.Id && s.PlayerId == null, ct);
        await router.RouteAsync(MessageUpdate(7009, 7009, "Alice", "Sasha"), ct);

        await TapTwiceAsync(
            router,
            clock,
            CallbackUpdate(7009, 7009, "Alice", CallbackData.Format(CallbackData.Drop, game.Id), 1),
            ct
        );

        (await db.Signups.AsNoTracking().SingleAsync(s => s.Id == guest.Id, ct)).CancelledAt.Should().BeNull();

        await router.RouteAsync(
            CallbackUpdate(
                7009,
                7009,
                "Alice",
                CallbackData.Format(CallbackData.KeepGuest, guest.Id),
                announcementMessageId: 3
            ),
            ct
        );

        var kept = await db.Signups.AsNoTracking().SingleAsync(s => s.Id == guest.Id, ct);
        kept.CancelledAt.Should().BeNull();
        kept.InvitedByPlayerId.Should().BeNull();
    }

    [Test]
    public async Task AGuestCanBeRemovedWithoutDroppingTheInviter()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7010, capacity: 5, ct);
        var (router, bot, _) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(
                7010,
                7010,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7010,
                7010,
                "Alice",
                CallbackData.Format(CallbackData.Guest, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        var guest = await db.Signups.AsNoTracking().SingleAsync(s => s.GameId == game.Id && s.PlayerId == null, ct);

        await router.RouteAsync(
            CallbackUpdate(
                7010,
                7010,
                "Alice",
                CallbackData.Format(CallbackData.MyGuests, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        // Your own guest list is private to you now.
        bot.EphemeralTexts().Should().Contain(e => e.Text.Contains("Your guests", StringComparison.Ordinal));

        await router.RouteAsync(
            CallbackUpdate(
                7010,
                7010,
                "Alice",
                CallbackData.Format(CallbackData.RemoveGuest, guest.Id),
                announcementMessageId: 3
            ),
            ct
        );

        (await db.Signups.AsNoTracking().SingleAsync(s => s.Id == guest.Id, ct)).CancelledAt.Should().NotBeNull();
        (await db.Signups.AsNoTracking().SingleAsync(s => s.GameId == game.Id && s.PlayerId != null, ct))
            .CancelledAt.Should()
            .BeNull();
    }

    // The Manage guests view previously had no way to end the interaction — removing a guest
    // just re-rendered the same "remove one, or add another" menu forever.
    [Test]
    public async Task DoneClearsTheMyGuestsKeyboardWithoutTouchingTheMessageText()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7052, capacity: 5, ct);
        var (router, bot, _) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(
                7052,
                7052,
                "Alice",
                CallbackData.Format(CallbackData.MyGuests, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        await router.RouteAsync(
            CallbackUpdate(
                7052,
                7052,
                "Alice",
                CallbackData.Format(CallbackData.CloseView, 0L),
                announcementMessageId: 2
            ),
            ct
        );

        bot.ClearedKeyboards().Should().ContainSingle(r => r.MessageId == 2);
        (await db.DialogStates.CountAsync(d => d.ChatId == new TelegramChatId(7052), ct)).Should().Be(0);
    }

    [Test]
    public async Task AddingASecondGuestFromTheMyGuestsViewWorksJustLikeTheAnnouncementButton()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7011, capacity: 5, ct);
        var (router, _, _) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(
                7011,
                7011,
                "Alice",
                CallbackData.Format(CallbackData.Join, game.Id),
                announcementMessageId: 1
            ),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(
                7011,
                7011,
                "Alice",
                CallbackData.Format(CallbackData.Guest, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        // The "Add another guest" button on the My guests view reuses the same Guest verb.
        await router.RouteAsync(
            CallbackUpdate(
                7011,
                7011,
                "Alice",
                CallbackData.Format(CallbackData.Guest, game.Id),
                announcementMessageId: 1
            ),
            ct
        );

        (await db.Signups.AsNoTracking().CountAsync(s => s.GameId == game.Id && s.PlayerId == null, ct)).Should().Be(2);
    }

    // Joining is never refused for a clash — but the second seat that evening earns a private
    // heads-up naming the first, since the Board shows the games and not who holds seats in
    // both. The first join, with nothing else that day, says nothing beyond its toast.
    [Test]
    public async Task JoiningASecondGameTheSameEveningPrivatelyListsTheFirst()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var first = await SeedGameAsync(db, chatId: 7065, capacity: 5, ct);
        var second = await SeedSameDayGameAsync(db, first, "Late show", ct);
        var (router, bot, _) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(7065, 7065, "Alice", CallbackData.Format(CallbackData.Join, first.Id), 1),
            ct
        );
        bot.EphemeralTexts(7065).Should().BeEmpty();

        await router.RouteAsync(
            CallbackUpdate(7065, 7065, "Alice", CallbackData.Format(CallbackData.Join, second.Id), 2),
            ct
        );

        var notice = bot.EphemeralTexts().Should().ContainSingle().Subject;
        notice.ReceiverUserId.Should().Be(7065);
        notice.Text.Should().Contain("also signed up that day");
        notice.Text.Should().Contain("Quiz Night");
        notice.Text.Should().NotContain("Late show");
        (await db.Signups.AsNoTracking().CountAsync(s => s.GameId == second.Id && s.CancelledAt == null, ct))
            .Should()
            .Be(1);
    }

    [Test]
    public async Task JoiningWithAGameOnAnotherDaySaysNothingExtra()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var first = await SeedGameAsync(db, chatId: 7066, capacity: 5, ct);
        var nextWeek = await SeedSameDayGameAsync(db, first, "Next week", ct, daysLater: 7);
        var (router, bot, _) = CreateRouter(db);

        await router.RouteAsync(
            CallbackUpdate(7066, 7066, "Alice", CallbackData.Format(CallbackData.Join, first.Id), 1),
            ct
        );
        await router.RouteAsync(
            CallbackUpdate(7066, 7066, "Alice", CallbackData.Format(CallbackData.Join, nextWeek.Id), 2),
            ct
        );

        bot.EphemeralTexts(7066).Should().BeEmpty();
    }

    // Dropping out takes two taps on the same button, spaced past TapConfirmationService's
    // MinimumGap.
    private static async Task TapTwiceAsync(
        UpdateRouter router,
        FakeTimeProvider clock,
        Update tap,
        CancellationToken ct
    )
    {
        await router.RouteAsync(tap, ct);
        clock.Advance(TapConfirmationService.MinimumGap);
        await router.RouteAsync(tap, ct);
    }

    private static (UpdateRouter Router, ITelegramBotClient Bot, FakeTimeProvider Clock) CreateRouter(QuizrDb db)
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
        var strings = new Strings();
        var teamBootstrap = new TeamBootstrapService(db, sender, strings, clock);
        var playerBootstrap = new PlayerBootstrapService(db, clock);
        var teamGuard = new TeamGuard(db, bot);
        var teams = new TeamService(db, teamGuard, clock);
        var dialogs = new DialogService(db, teamGuard, clock);
        var signups = new SignupService(db, teamGuard, clock);
        var franchises = new FranchiseService(db, teamGuard, clock);
        var games = new GameService(db, teamGuard, clock);
        var participations = new ParticipationService(db, teamGuard, clock);
        var announcements = new AnnouncementService(db, sender, strings);
        var board = new BoardService(db, sender, bot, strings, NullLogger<BoardService>.Instance);
        var mySchedule = new MyScheduleService(db);
        var calendars = new CalendarSubscriptionService(db, clock);
        var calendarUrls = new CalendarUrls("https://quizr.test");

        var router = new UpdateRouter(
            db,
            sender,
            bot,
            strings,
            teamBootstrap,
            playerBootstrap,
            teams,
            dialogs,
            new TapConfirmationService(db, clock),
            signups,
            franchises,
            games,
            participations,
            announcements,
            board,
            new GameMoveNotifier(db, sender, strings, playerBootstrap, NullLogger<GameMoveNotifier>.Instance),
            mySchedule,
            calendars,
            calendarUrls,
            clock,
            NullLogger<UpdateRouter>.Instance
        );

        return (router, bot, clock);
    }

    // The announcement edit goes through MessageEditDebouncer's fire-and-forget flush —
    // advance the fake clock past the debounce window, then poll until it lands, mirroring
    // MessageEditDebouncerTests.
    private static async Task FlushDebouncedEditsAsync(
        ITelegramBotClient bot,
        FakeTimeProvider clock,
        CancellationToken ct
    )
    {
        clock.Advance(WindowPastDebounce);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (bot.EditedTexts().Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, ct);
        }
    }

    private static async Task<Game> SeedGameAsync(QuizrDb db, long chatId, int capacity, CancellationToken ct)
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

        var creator = new Player
        {
            TelegramUserId = new TelegramUserId(chatId * 1000),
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
            StartsAt = DateTimeOffset.UtcNow.AddDays(1),
            Capacity = capacity,
            AnnouncementMessageId = new TelegramMessageId(1),
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedByPlayerId = creator.Id,
        };
        db.Games.Add(game);
        await db.SaveChangesAsync(ct);

        return game;
    }

    // A second game in the same team at the very same time (or that many days on), so a test
    // can hold seats in two games of one evening. The same instant rather than an hour later:
    // the sibling starts at "now plus a day", and an hour added to that crosses local midnight
    // whenever the suite happens to run late in the evening.
    private static async Task<Game> SeedSameDayGameAsync(
        QuizrDb db,
        Game sibling,
        string title,
        CancellationToken ct,
        int daysLater = 0
    )
    {
        var game = new Game
        {
            TeamId = sibling.TeamId,
            Title = title,
            Venue = "The Other Pub",
            StartsAt = sibling.StartsAt.AddDays(daysLater),
            Capacity = sibling.Capacity,
            AnnouncementMessageId = new TelegramMessageId(2),
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedByPlayerId = sibling.CreatedByPlayerId,
        };
        db.Games.Add(game);
        await db.SaveChangesAsync(ct);

        return game;
    }

    // Bringing a guest is between you and the bot until the guest appears on the announcement:
    // the team sees the roster change, not the conversation about what to call them.
    [Test]
    public async Task NamingAGuestIsPrivateFromEndToEnd()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var db = _fixture.CreateContext();
        var game = await SeedGameAsync(db, chatId: 7064, capacity: 5, ct);
        var (router, bot, _) = CreateRouter(db);
        await router.RouteAsync(
            CallbackUpdate(7064, 7064, "Alice", CallbackData.Format(CallbackData.Join, game.Id), 1),
            ct
        );

        await router.RouteAsync(
            CallbackUpdate(7064, 7064, "Alice", CallbackData.Format(CallbackData.Guest, game.Id), 1),
            ct
        );
        await router.RouteAsync(MessageUpdate(7064, 7064, "Alice", "Sasha"), ct);

        // The prompt and the confirmation both went to Alice alone.
        bot.EphemeralTexts().Should().HaveCountGreaterThanOrEqualTo(2);
        bot.EphemeralTexts().Should().OnlyContain(e => e.ReceiverUserId == 7064);
        bot.SentTexts(7064).Should().BeEmpty();

        var guest = await db.Signups.AsNoTracking().SingleAsync(s => s.GameId == game.Id && s.PlayerId == null, ct);
        guest.GuestName.Should().Be("Sasha");
    }

    private static Update CallbackUpdate(
        long chatId,
        long telegramUserId,
        string firstName,
        string data,
        int announcementMessageId
    ) =>
        new()
        {
            Id = 1,
            CallbackQuery = new CallbackQuery
            {
                Id = "cq1",
                From = new User { Id = telegramUserId, FirstName = firstName },
                Data = data,
                Message = new Message
                {
                    Id = announcementMessageId,
                    Chat = new Chat { Id = chatId },
                    Date = DateTime.UtcNow,
                },
            },
        };

    private static Update MessageUpdate(long chatId, long telegramUserId, string firstName, string text) =>
        new()
        {
            Id = 1,
            Message = new Message
            {
                Id = 1,
                Chat = new Chat { Id = chatId },
                From = new User { Id = telegramUserId, FirstName = firstName },
                Text = text,
                Date = DateTime.UtcNow,
            },
        };
}
