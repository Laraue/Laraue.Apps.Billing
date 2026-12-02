namespace Laraue.Apps.Billing.Services.Payments;

/// <summary>
/// A provider that notifies with events (e.g. Paddle's webhooks), not only "this payment was paid": events about
/// payments we did not start, subscriptions and refunds. Its notifications reach
/// <see cref="ICorePaymentService.HandleNotificationAsync"/> at the same address as any provider's; the core sees
/// the provider implements this and records each event once by its id, so a repeated delivery is acknowledged
/// without being applied again. <see cref="IPaymentProvider.ParseNotification"/> is not used for such a provider.
/// </summary>
public interface IPaymentEventProvider : IPaymentProvider
{
    /// <summary>
    /// Verifies the request (signature, timestamp) and turns it into a provider-neutral event. Throws a
    /// <see cref="Laraue.Core.Exceptions.Web.BadRequestException"/> for a request that cannot be trusted, like
    /// <see cref="IPaymentProvider.ParseNotification"/>.
    /// </summary>
    ProviderEvent ParseEvent(PaymentNotificationRequest request);
}

public sealed record ProviderEvent
{
    /// <summary>
    /// The provider's id of the event, unique per provider, used to apply it once.
    /// </summary>
    public required string EventId { get; init; }

    /// <summary>
    /// The provider's name of the event type, for the record and the logs only: the core acts on the neutral
    /// parts below, never on a provider's type name.
    /// </summary>
    public required string EventType { get; init; }

    public required DateTime OccurredAt { get; init; }

    /// <summary>
    /// Set when the event reports the outcome of a payment we created: it is handled exactly like a
    /// notification of <see cref="IPaymentProvider.ParseNotification"/>. Null for an event Billing does not act
    /// on yet; it is recorded and acknowledged.
    /// </summary>
    public PaymentNotification? Payment { get; init; }

    /// <summary>
    /// Set when the event reports a period the provider charged by itself for one of its subscriptions (a
    /// renewal we did not start).
    /// </summary>
    public ProviderRenewal? Renewal { get; init; }

    /// <summary>
    /// Set when the event reports a change of one of the provider's subscriptions that matters to Billing: it was
    /// created, or it will (or will no longer) renew by itself.
    /// </summary>
    public ProviderSubscriptionChange? Subscription { get; init; }

    /// <summary>
    /// Set when the event reports a charge of one of the provider's subscriptions that does not renew it, e.g. the
    /// prorated difference of an upgrade Billing asked for.
    /// </summary>
    public ProviderCharge? Charge { get; init; }

    /// <summary>
    /// Set when the event reports that money of one of our payments went back to the customer, or may: a refund or a
    /// chargeback.
    /// </summary>
    public ProviderPaymentReversal? Reversal { get; init; }
}

/// <summary>
/// A refund or a chargeback of a payment. The core decides whether it takes back what the payment bought: a full
/// refund that is final, or a chargeback.
/// </summary>
public sealed record ProviderPaymentReversal
{
    /// <summary>
    /// The provider's reference of the payment, as in <c>Payment.ProviderPaymentId</c>.
    /// </summary>
    public required string ProviderPaymentId { get; init; }

    /// <summary>
    /// The provider subscription the payment belongs to, when it is a plan's.
    /// </summary>
    public string? ProviderSubscriptionId { get; init; }

    public required ProviderPaymentReversalKind Kind { get; init; }

    /// <summary>
    /// The whole payment, not a part of it.
    /// </summary>
    public required bool IsFull { get; init; }

    /// <summary>
    /// The money goes back: an approved refund, or a chargeback. False for a refund still waiting for approval, or
    /// rejected.
    /// </summary>
    public required bool IsFinal { get; init; }
}

public enum ProviderPaymentReversalKind
{
    Refund,
    Chargeback,
}

/// <summary>
/// A charge of a provider subscription outside its renewals. What it pays for is already applied (Billing applied
/// the upgrade when the provider accepted it); the charge is only recorded.
/// </summary>
public sealed record ProviderCharge
{
    public required string ProviderSubscriptionId { get; init; }

    public required string ProviderPaymentId { get; init; }

    /// <summary>
    /// What the customer paid, tax included.
    /// </summary>
    public required long AmountMinorUnits { get; init; }

    public required string CurrencyCode { get; init; }

    public string? ProviderData { get; init; }
}

/// <summary>
/// A period of a provider subscription the provider charged by itself.
/// </summary>
public sealed record ProviderRenewal
{
    public required string ProviderSubscriptionId { get; init; }

    /// <summary>
    /// The provider's reference of the charge, stored as the renewal payment's <c>ProviderPaymentId</c>.
    /// </summary>
    public required string ProviderPaymentId { get; init; }

    /// <summary>
    /// What was charged, as our own item ids; compared with the subscription's tariff and add-on.
    /// </summary>
    public required IReadOnlyList<Guid> ItemIds { get; init; }

    public required string CurrencyCode { get; init; }

    /// <summary>
    /// When the charged period ends: the plan is paid until then.
    /// </summary>
    public required DateTime PeriodEndsAt { get; init; }

    public string? ProviderData { get; init; }
}

/// <summary>
/// A change of a provider subscription.
/// </summary>
public sealed record ProviderSubscriptionChange
{
    public required string ProviderSubscriptionId { get; init; }

    /// <summary>
    /// Whether the provider will charge the next period by itself: false once the renewal is cancelled (scheduled
    /// or done), true again when the cancellation is withdrawn.
    /// </summary>
    public required bool AutoRenews { get; init; }

    /// <summary>
    /// The provider's reference of the payment that created the subscription, when the event is its creation: it
    /// links the subscription to our payment if the payment's own notification has not done so yet.
    /// </summary>
    public string? CreatedByProviderPaymentId { get; init; }

    public string? ProviderCustomerId { get; init; }
}
