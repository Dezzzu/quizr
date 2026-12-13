using System.Net;
using Microsoft.EntityFrameworkCore;
using Quizr.App.Data;
using Quizr.App.Localization;
using Quizr.App.Rendering;
using Quizr.App.Telegram;
using Quizr.App.Time;
using Quizr.Domain;
using Quizr.Domain.Entities;
using Telegram.Bot.Exceptions;

namespace Quizr.App.Services;

// Tells the people signed up for a game that a captain moved it. Without this nobody would
// know: the announcement is rewritten in place, and an edit doesn't notify (see Mention).
//
// Not recorded in Notifications. That table allows one row per signup and kind, which would
// silence the second move of a game, and this doesn't need its protection anyway: each notice
// follows from exactly one captain edit, not from a roster diff two racing changes could both
// work out.
public sealed class GameMoveNotifier
{
    private readonly QuizrDb _db;
    private readonly IMessageSender _sender;
    private readonly IStrings _strings;
    private readonly PlayerBootstrapService _playerBootstrap;
    private readonly ILogger<GameMoveNotifier> _logger;

    public GameMoveNotifier(
        QuizrDb db,
        IMessageSender sender,
        IStrings strings,
        PlayerBootstrapService playerBootstrap,
        ILogger<GameMoveNotifier> logger
    )
    {
        _db = db;
        _sender = sender;
        _strings = strings;
        _playerBootstrap = playerBootstrap;
        _logger = logger;
    }

    // Reserves are told as well, whether or not they asked for reminders while on the reserve:
    // that setting is about a game they may not play, and a move decides whether they can be
    // there at all. Guests have nobody to tell. Their inviter is told about their own signup.
    public async Task NotifyAsync(Team team, Game game, DateTimeOffset was, CancellationToken ct)
    {
        // Tracked, unlike most reads: a refused DM clears the player's DmEnabled, and that write
        // goes nowhere on an entity the change tracker never saw.
        var signups = await _db
            .Signups.Include(s => s.Player!)
                .ThenInclude(p => p.Memberships.Where(m => m.TeamId == team.Id))
            .Where(s => s.GameId == game.Id && s.CancelledAt == null && s.PlayerId != null)
            .OrderBy(s => s.CreatedAt)
            .ToListAsync(ct);

        var group = new List<Player>();
        var direct = new List<Player>();
        foreach (var player in signups.Select(s => s.Player!))
        {
            if (player.Memberships.SingleOrDefault() is not { } membership)
            {
                continue;
            }

            switch (ChannelFor(membership, player))
            {
                case ReminderChannel.Group:
                    group.Add(player);
                    break;
                case ReminderChannel.Dm:
                    direct.Add(player);
                    break;
            }
        }

        if (group.Count > 0)
        {
            await SendToGroupAsync(team, game, was, group, ct);
        }

        var delivered = group.Count;
        foreach (var player in direct)
        {
            if (await TrySendDmAsync(player, team, game, was, ct))
            {
                delivered++;
            }
        }

        _logger.LogInformation("Told {Delivered} player(s) that game {GameId} moved", delivered, game.Id.Value);
    }

    // There is no setting of its own for this: it goes wherever the person already asked to
    // hear about this team's games, preferring a DM when they chose one for any reminder and
    // the bot can reach them. Someone with every reminder off asked not to be pinged, and still
    // has the rewritten announcement.
    internal static ReminderChannel ChannelFor(Membership membership, Player player)
    {
        ReminderChannel[] chosen = [membership.EveningBefore, membership.MorningOf, membership.BeforeStart];

        if (player.DmEnabled && chosen.Contains(ReminderChannel.Dm))
        {
            return ReminderChannel.Dm;
        }

        return chosen.Contains(ReminderChannel.Group) ? ReminderChannel.Group : ReminderChannel.Off;
    }

    // One message tagging everyone who chose the group, never one each (CLAUDE.md), sent as a
    // reply to the announcement so a tap on the quote jumps to it. That works in a basic group
    // too, which has no message links at all.
    private async Task SendToGroupAsync(
        Team team,
        Game game,
        DateTimeOffset was,
        IReadOnlyList<Player> players,
        CancellationToken ct
    )
    {
        var strings = _strings.For(team.Locale);
        var text = strings.Text(
            "GameMoved.Group",
            new
            {
                Mentions = string.Join(", ", players.Select(Mention.Of)),
                Title = WebUtility.HtmlEncode(game.Title),
                When = TeamTime.ConvertToLocal(game.StartsAt, team.TimeZoneId!),
                Was = TeamTime.ConvertToLocal(was, team.TimeZoneId!),
            }
        );

        await _sender.SendReplyAsync(team.ChatId, game.AnnouncementMessageId, text, null, ct);
    }

    // In the person's own language, naming the team because one person can play for several.
    // The title links to the announcement, so someone who can't make the new time is a tap away
    // from dropping out, where the chat has message links at all (AnnouncementLink).
    //
    // DmEnabled is a best guess that can be stale, so a refusal is an ordinary outcome: it
    // repairs the flag and moves on to the next person.
    private async Task<bool> TrySendDmAsync(
        Player player,
        Team team,
        Game game,
        DateTimeOffset was,
        CancellationToken ct
    )
    {
        var strings = _strings.For(player.Locale ?? team.Locale);
        var text = strings.Text(
            "GameMoved.Dm",
            new
            {
                Team = WebUtility.HtmlEncode(team.Name),
                Title = AnnouncementLink.Wrap(
                    WebUtility.HtmlEncode(game.Title),
                    team.ChatId,
                    game.AnnouncementMessageId
                ),
                When = TeamTime.ConvertToLocal(game.StartsAt, team.TimeZoneId!),
                Was = TeamTime.ConvertToLocal(was, team.TimeZoneId!),
            }
        );

        try
        {
            await _sender.SendAsync(new TelegramChatId(player.TelegramUserId.Value), text, null, ct);
            return true;
        }
        catch (ApiRequestException ex)
        {
            _logger.LogInformation(ex, "Could not DM the move of a game to player {PlayerId}", player.Id.Value);
            await _playerBootstrap.SetDmEnabledAsync(player, false, ct);
            return false;
        }
    }
}
