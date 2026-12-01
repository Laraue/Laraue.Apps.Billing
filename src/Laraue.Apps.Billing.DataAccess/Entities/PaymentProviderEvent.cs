using System.ComponentModel.DataAnnotations;

namespace Laraue.Apps.Billing.DataAccess.Entities;

/// <summary>
/// An event a payment provider sent us (e.g. a Paddle webhook), recorded once per provider event id so a
/// repeated delivery is never applied twice. Only what identifies the event is kept, never its body, which
/// carries customer data.
/// </summary>
public class PaymentProviderEvent
{
    public Guid Id { get; set; }

    /// <summary>
    /// Code of the provider, as in <see cref="Payment.Provider"/>.
    /// </summary>
    [MaxLength(32)]
    public required string Provider { get; set; }

    /// <summary>
    /// The provider's id of the event. Unique per <see cref="Provider"/>.
    /// </summary>
    [MaxLength(128)]
    public required string EventId { get; set; }

    /// <summary>
    /// The provider's name of the event type, e.g. <c>transaction.completed</c>.
    /// </summary>
    [MaxLength(64)]
    public required string EventType { get; set; }

    /// <summary>
    /// When the provider says the event happened.
    /// </summary>
    public DateTime OccurredAt { get; set; }

    public DateTime ReceivedAt { get; set; }

    public PaymentProviderEventOutcome Outcome { get; set; }

    /// <summary>
    /// Our payment the event was about, when it was about one.
    /// </summary>
    public Guid? PaymentId { get; set; }
}

public enum PaymentProviderEventOutcome
{
    /// <summary>
    /// Billing acted on the event.
    /// </summary>
    Handled,

    /// <summary>
    /// Verified and acknowledged, but Billing does not act on this kind of event (yet).
    /// </summary>
    NotHandled,
}
