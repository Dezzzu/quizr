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

    // Everyone signed up is told, whatever their reminder settings: someone who turns up on the
    // old date has lost an evening, and that outweighs a mute. The nudge is mandatory for the
    // same kind of reason. Reserves too, since a move decides whether they can come at all.
    // Guests have nobody to tell; their inviter is told about their own signup.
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
        foreach (var player in signups.Select(s => s.Player!))
        {
            // A refused DM falls back to the group rather than leaving them untold.
            if (
                ChannelFor(player.Memberships.SingleOrDefault(), player) == ReminderChannel.Group
                || !await TrySendDmAsync(player, team, game, was, ct)
            )
            {
                group.Add(player);
            }
        }

        if (group.Count > 0)
        {
            await SendToGroupAsync(team, game, was, group, ct);
        }

        _logger.LogInformation("Told {Count} player(s) that game {GameId} moved", signups.Count, game.Id.Value);
    }

    // A DM for whoever chose one for any reminder and has started the bot; a tag in the group
    // for everyone else, since that is the one channel that reaches anybody (CLAUDE.md). Never
    // Off. No membership row yet means no preference to read, which is the group too.
    internal static ReminderChannel ChannelFor(Membership? membership, Player player)
    {
        ReminderChannel[] chosen = membership is null
            ? []
            : [membership.EveningBefore, membership.MorningOf, membership.BeforeStart];

        return player.DmEnabled && chosen.Contains(ReminderChannel.Dm) ? ReminderChannel.Dm : ReminderChannel.Group;
    }

    // One message tagging everyone not reached by DM, never one each (CLAUDE.md), sent as a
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
    // repairs the flag, and the caller tags them in the group instead.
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
