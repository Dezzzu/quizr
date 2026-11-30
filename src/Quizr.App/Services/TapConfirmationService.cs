using Microsoft.EntityFrameworkCore;
using Npgsql;
using Quizr.App.Data;
using Quizr.Domain;
using Quizr.Domain.Entities;

namespace Quizr.App.Services;

// Confirms an action by a second tap on the same button. The first tap arms it and is answered
// with an alert saying to tap again; a second tap inside the window carries it out.
//
// This replaced a private Yes/No message. Telegram Android doesn't show an ephemeral message
// sent while the person is scrolled far up the chat (issue #23), and for these actions that
// message was the only way to finish: dropping out of a game announced days ago, or declining
// one from a Manage panel that had since scrolled away. The answer to a callback query shows
// wherever the person is in the chat.
public interface ITapConfirmationService
{
    // True when this tap confirms an earlier one, which it uses up. Otherwise it arms one and
    // returns false — including for a repeat inside MinimumGap, which keeps the first tap's
    // time rather than restarting the window.
    Task<bool> TapAsync(PlayerId playerId, GameId gameId, TappedAction action, CancellationToken ct);
}

public sealed class TapConfirmationService : ITapConfirmationService
{
    // Long enough to read the alert, dismiss it and tap again.
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    // Telegram can deliver a fast double tap as two callbacks before the first alert is on
    // screen. Without a floor that would confirm in one gesture, which is exactly the mis-tap
    // the confirmation exists to stop.
    public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(1);

    private readonly QuizrDb _db;
    private readonly TimeProvider _clock;

    public TapConfirmationService(QuizrDb db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    public async Task<bool> TapAsync(PlayerId playerId, GameId gameId, TappedAction action, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var windowOpens = now - Window;
        var gapEnds = now - MinimumGap;

        // A conditional delete is the confirmation: of two racing second taps, one deletes the
        // row and the other finds nothing, so the action runs once.
        var confirmed = await _db
            .TapConfirmations.Where(t =>
                t.PlayerId == playerId
                && t.GameId == gameId
                && t.Action == action
                && t.ArmedAt >= windowOpens
                && t.ArmedAt <= gapEnds
            )
            .ExecuteDeleteAsync(ct);
        if (confirmed > 0)
        {
            return true;
        }

        // Re-arms only a tap whose window has closed. One still inside it (a repeat within
        // MinimumGap) keeps its time, so the next tap after the gap still confirms.
        var rearmed = await _db
            .TapConfirmations.Where(t =>
                t.PlayerId == playerId && t.GameId == gameId && t.Action == action && t.ArmedAt < windowOpens
            )
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.ArmedAt, now), ct);
        if (rearmed > 0)
        {
            return false;
        }

        var tap = new TapConfirmation
        {
            PlayerId = playerId,
            GameId = gameId,
            Action = action,
            ArmedAt = now,
        };
        _db.TapConfirmations.Add(tap);

        // A unique violation means a tap still inside its window already holds the row — a
        // repeat within MinimumGap, or a racing first tap. Either way this one is already armed.
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.Entry(tap).State = EntityState.Detached;
        }

        return false;
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
