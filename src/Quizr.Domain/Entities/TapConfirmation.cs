namespace Quizr.Domain.Entities;

// A first tap on a button that has to be tapped twice — unique on (PlayerId, GameId, Action).
// The confirmation used to be a private message, which Telegram Android loses when the tap
// comes from far up the chat; the answer to a tap itself always shows. See
// TapConfirmationService.
public sealed class TapConfirmation
{
    public long Id { get; set; }
    public required PlayerId PlayerId { get; set; }
    public required GameId GameId { get; set; }
    public TappedAction Action { get; set; }
    public DateTimeOffset ArmedAt { get; set; }
}
