using System.Globalization;
using System.Text.Json;
using Laraue.Apps.Billing.Payments.Paddle.Resources;
using Laraue.Apps.Billing.Services.Payments;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.Exceptions.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Laraue.Apps.Billing.Payments.Paddle;

/// <summary>
/// Paddle as a payment provider. A checkout is a Paddle transaction of our catalog prices, paid on the default
/// payment link (Paddle.js). Paddle notifies with signed webhook events (<see cref="IPaymentEventProvider"/>):
/// <list type="bullet">
/// <item><c>transaction.completed</c> of a checkout we created (our payment id in <c>custom_data</c>) pays that
/// payment and links the plan to the Paddle subscription it created;</item>
/// <item><c>transaction.completed</c> with origin <c>subscription_recurring</c> is a renewal Paddle charged by itself;</item>
/// <item><c>subscription.*</c> tells whether the subscription will renew by itself (a cancellation is scheduled,
/// it was cancelled, paused or resumed), and <c>subscription.created</c> names the transaction that created it.</item>
/// </list>
/// Every other event is verified, recorded and acknowledged.
/// </summary>
public class PaddlePaymentProvider(
    IOptions<PaddleOptions> optionsAccessor,
    IServiceScopeFactory scopeFactory,
    IDateTimeProvider dateTimeProvider,
    ILogger<PaddlePaymentProvider> logger) : IPaymentEventProvider, IPaymentSubscriptionProvider
{
    public const string ProviderCode = "paddle";

    /// <summary>
    /// The keys of our references in a transaction's <c>custom_data</c>, copied by Paddle to the subscription.
    /// </summary>
    public const string PaymentIdKey = "paymentId";
    public const string ServiceIdKey = "serviceId";
    public const string PaidEntityIdKey = "paidEntityId";
    public const string OwnerIdKey = "ownerId";

    private const string TransactionCompletedEventType = "transaction.completed";
    private const string SubscriptionEventTypePrefix = "subscription.";
    private const string AdjustmentEventTypePrefix = "adjustment.";
    private const string RenewalOrigin = "subscription_recurring";

    /// <summary>
    /// Origins of a subscription's charges outside its renewals: the prorated difference of an item change Billing
    /// asked for, a one-time charge. They carry the subscription's <c>custom_data</c>, i.e. the first checkout's payment
    /// id, so they are told apart by origin, never by custom_data.
    /// </summary>
    private static readonly HashSet<string> ChargeOrigins = ["subscription_update", "subscription_charge"];

    private static readonly HashSet<string> RenewingStatuses = ["active", "trialing", "past_due"];
    private static readonly HashSet<string> StoppingScheduledActions = ["cancel", "pause"];

    private PaddleOptions Options => optionsAccessor.Value;

    public string Code => ProviderCode;

    public IReadOnlySet<string> SupportedCurrencies =>
        Options.Currencies.Select(x => x.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

    public async Task<PaymentCheckoutResult> CreateCheckoutAsync(
        PaymentCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        var prices = Options.ItemPrices;

        var items = request.ItemIds
            .Select(itemId => prices.TryGetValue(itemId, out var priceId)
                ? new PaddleTransactionItem(priceId, 1)
                : throw new InvalidOperationException(string.Format(Errors.PriceNotMapped, itemId)))
            .ToList();

        // The typed HTTP client is transient and this provider a singleton: a scope per checkout.
        await using var scope = scopeFactory.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IPaddleApiClient>();

        var transaction = await client.CreateTransactionAsync(
            new PaddleCreateTransactionRequest
            {
                Items = items,
                CustomerId = request.ProviderCustomerId,
                CustomData = new Dictionary<string, string>
                {
                    [PaymentIdKey] = request.PaymentId.ToString(),
                    [ServiceIdKey] = request.ServiceId.ToString(),
                    [PaidEntityIdKey] = request.PaidEntityId.ToString(),
                    [OwnerIdKey] = request.OwnerId.ToString(),
                },
            },
            cancellationToken);

        if (transaction.CheckoutUrl is null)
        {
            logger.LogWarning(
                "Paddle transaction {TransactionId} of payment {PaymentId} has no checkout url: is the default payment link set?",
                transaction.Id,
                request.PaymentId);

            throw new InvalidOperationException(string.Format(Errors.CheckoutUrlMissing, transaction.Id));
        }

        logger.LogInformation(
            "Paddle checkout for payment {PaymentId}: transaction {TransactionId} ({Status}), customer {CustomerId}, prices {PriceIds}",
            request.PaymentId,
            transaction.Id,
            transaction.Status,
            request.ProviderCustomerId,
            string.Join(", ", items.Select(x => x.PriceId)));

        return new PaymentCheckoutResult
        {
            Url = transaction.CheckoutUrl,
            ProviderPaymentId = transaction.Id,
            ProviderData = JsonSerializer.Serialize(new { transactionId = transaction.Id }),
        };
    }

    public async Task<ProviderChargePreview> PreviewChangeAsync(ProviderPlanChange change, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IPaddleApiClient>();

        var preview = await client.PreviewSubscriptionUpdateAsync(
            change.ProviderSubscriptionId,
            ToUpdate(change),
            cancellationToken);

        return new ProviderChargePreview(preview.ChargeMinorUnits, preview.CurrencyCode);
    }

    public async Task<ProviderPlanChangeResult> ApplyChangeAsync(ProviderPlanChange change, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IPaddleApiClient>();

        try
        {
            await client.UpdateSubscriptionAsync(change.ProviderSubscriptionId, ToUpdate(change), cancellationToken);
        }
        catch (PaddleApiException ex)
        {
            // With prevent_change a declined charge, a past-due subscription or a change too close to the next
            // billing leaves the subscription as it was.
            return new ProviderPlanChangeResult(false, ex.ErrorCode ?? ((int)ex.StatusCode).ToString(CultureInfo.InvariantCulture));
        }

        return new ProviderPlanChangeResult(true, null);
    }

    /// <summary>
    /// Charging now is the prorated difference, kept from applying when the charge fails; not charging leaves the next
    /// renewal to charge the new items.
    /// </summary>
    private PaddleSubscriptionUpdate ToUpdate(ProviderPlanChange change)
    {
        var prices = Options.ItemPrices;

        return new PaddleSubscriptionUpdate
        {
            Items = change.ItemIds
                .Select(itemId => prices.TryGetValue(itemId, out var priceId)
                    ? new PaddleTransactionItem(priceId, 1)
                    : throw new InvalidOperationException(string.Format(Errors.PriceNotMapped, itemId)))
                .ToList(),
            ProrationBillingMode = change.ChargeNow
                ? PaddleProrationBillingMode.ProratedImmediately
                : PaddleProrationBillingMode.DoNotBill,
            OnPaymentFailure = PaddlePaymentFailureMode.PreventChange,
        };
    }

    public async Task CancelNowAsync(string providerSubscriptionId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IPaddleApiClient>();

        await client.CancelSubscriptionNowAsync(providerSubscriptionId, cancellationToken);
    }

    public async Task<string> GetManagementUrlAsync(
        string providerCustomerId,
        string providerSubscriptionId,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IPaddleApiClient>();

        var session = await client.CreatePortalSessionAsync(providerCustomerId, [providerSubscriptionId], cancellationToken);

        return session.SubscriptionUrls.GetValueOrDefault(providerSubscriptionId) ?? session.OverviewUrl;
    }

    public PaymentNotification ParseNotification(PaymentNotificationRequest request)
    {
        throw new InvalidOperationException(Errors.NotificationsAreEvents);
    }

    /// <summary>
    /// Paddle's checkout sends the customer to the service's own pages, never to Billing's return addresses.
    /// </summary>
    public Guid? TryGetReturnedPaymentId(IReadOnlyDictionary<string, string> parameters) => null;

    /// <summary>
    /// Paddle only needs a 2xx status, the body is not read.
    /// </summary>
    public string CreateNotificationAck(PaymentNotification notification) => string.Empty;

    public ProviderEvent ParseEvent(PaymentNotificationRequest request)
    {
        var options = Options;

        if (string.IsNullOrEmpty(request.Body))
        {
            logger.LogWarning("Paddle webhook has no body, headers: {HeaderNames}", string.Join(", ", request.Headers.Keys));

            throw new BadRequestException(nameof(request.Body), Errors.EventBodyMissing);
        }

        // HTTP/2 lowercases header names, so the lookup ignores case.
        var header = request.Headers
            .FirstOrDefault(x => string.Equals(x.Key, PaddleSignature.HeaderName, StringComparison.OrdinalIgnoreCase))
            .Value;

        var signature = PaddleSignature.Verify(
            header,
            request.Body,
            options.WebhookSecret!,
            dateTimeProvider.UtcNow,
            options.SignatureTolerance);

        if (signature != PaddleSignatureResult.Valid)
        {
            // Neither the header nor the expected signature is logged: they would help to forge one.
            logger.LogWarning(
                "Paddle webhook refused: signature {SignatureResult}, body length {BodyLength}, tolerance {Tolerance}",
                signature,
                request.Body.Length,
                options.SignatureTolerance);

            throw new BadRequestException(PaddleSignature.HeaderName, signature switch
            {
                PaddleSignatureResult.Missing => Errors.SignatureMissing,
                PaddleSignatureResult.Malformed => Errors.SignatureMalformed,
                PaddleSignatureResult.Expired => Errors.SignatureExpired,
                _ => Errors.SignatureMismatch,
            });
        }

        var envelope = Deserialize(request.Body);

        logger.LogInformation(
            "Paddle webhook verified: event {EventId} {EventType} (notification {NotificationId}) occurred at {OccurredAt}",
            envelope.EventId,
            envelope.EventType,
            envelope.NotificationId,
            envelope.OccurredAt);

        var providerEvent = new ProviderEvent
        {
            EventId = envelope.EventId!,
            EventType = envelope.EventType!,
            OccurredAt = envelope.OccurredAt!.Value.UtcDateTime,
        };

        if (envelope.EventType == TransactionCompletedEventType)
        {
            var transaction = envelope.Data?.Deserialize<TransactionData>(PaddleApiClient.JsonOptions);

            if (transaction?.Origin == RenewalOrigin)
            {
                return providerEvent with { Renewal = TryReadRenewal(envelope, transaction) };
            }

            if (transaction?.Origin is { } origin && ChargeOrigins.Contains(origin))
            {
                return providerEvent with { Charge = TryReadCharge(envelope, transaction) };
            }

            return providerEvent with { Payment = TryReadCompletedPayment(envelope, transaction) };
        }

        if (envelope.EventType!.StartsWith(SubscriptionEventTypePrefix, StringComparison.Ordinal))
        {
            return providerEvent with { Subscription = TryReadSubscriptionChange(envelope) };
        }

        if (envelope.EventType.StartsWith(AdjustmentEventTypePrefix, StringComparison.Ordinal))
        {
            return providerEvent with { Reversal = TryReadReversal(envelope) };
        }

        return providerEvent;
    }

    private EventEnvelope Deserialize(string body)
    {
        EventEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<EventEnvelope>(body, PaddleApiClient.JsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Paddle webhook body is not JSON of an event");

            throw new BadRequestException("body", string.Format(Errors.EventInvalid, ex.Message));
        }

        if (string.IsNullOrWhiteSpace(envelope?.EventId)
            || string.IsNullOrWhiteSpace(envelope.EventType)
            || envelope.OccurredAt is null)
        {
            logger.LogWarning(
                "Paddle webhook body lacks the event id, type or time: event {EventId}, type {EventType}, occurred at {OccurredAt}",
                envelope?.EventId,
                envelope?.EventType,
                envelope?.OccurredAt);

            throw new BadRequestException("body", string.Format(Errors.EventInvalid, "event_id, event_type, occurred_at"));
        }

        return envelope;
    }

    /// <summary>
    /// The payment outcome of a completed checkout we created, or null for a transaction we did not create.
    /// </summary>
    private PaymentNotification? TryReadCompletedPayment(EventEnvelope envelope, TransactionData? transaction)
    {
        var paymentIdValue = transaction?.CustomData is { } customData
            && customData.TryGetValue(PaymentIdKey, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        if (transaction?.Id is null || !Guid.TryParse(paymentIdValue, out var paymentId))
        {
            logger.LogInformation(
                "Paddle transaction {TransactionId} of event {EventId} (origin {Origin}) carries no payment id of ours (subscription {SubscriptionId}), not a checkout we started",
                transaction?.Id,
                envelope.EventId,
                transaction?.Origin,
                transaction?.SubscriptionId);

            return null;
        }

        var itemIds = MapItems(transaction);

        logger.LogInformation(
            "Paddle transaction {TransactionId} completed for payment {PaymentId}: customer {CustomerId}, subscription {SubscriptionId}, currency {CurrencyCode}, items {ItemIds}",
            transaction.Id,
            paymentId,
            transaction.CustomerId,
            transaction.SubscriptionId,
            transaction.CurrencyCode,
            string.Join(", ", itemIds));

        return new PaymentNotification
        {
            PaymentId = paymentId,
            ProviderPaymentId = transaction.Id,
            Outcome = PaymentNotificationOutcome.Paid,
            // The total carries Paddle's tax: the items are compared instead.
            AmountMinorUnits = null,
            CurrencyCode = transaction.CurrencyCode,
            ItemIds = itemIds,
            ProviderSubscriptionId = transaction.SubscriptionId,
            ProviderCustomerId = transaction.CustomerId,
            ProviderData = SerializeProviderData(envelope, transaction),
        };
    }

    /// <summary>
    /// A period Paddle charged by itself, or null when the transaction lacks what a renewal needs.
    /// </summary>
    private ProviderRenewal? TryReadRenewal(EventEnvelope envelope, TransactionData transaction)
    {
        if (transaction.Id is null
            || transaction.SubscriptionId is null
            || transaction.CurrencyCode is null
            || transaction.BillingPeriod?.EndsAt is not { } endsAt)
        {
            logger.LogWarning(
                "Paddle renewal {TransactionId} of event {EventId} lacks its subscription, currency or billing period: subscription {SubscriptionId}, currency {CurrencyCode}, period ends {PeriodEndsAt}",
                transaction.Id,
                envelope.EventId,
                transaction.SubscriptionId,
                transaction.CurrencyCode,
                transaction.BillingPeriod?.EndsAt);

            return null;
        }

        var itemIds = MapItems(transaction);

        logger.LogInformation(
            "Paddle renewal {TransactionId} of subscription {SubscriptionId}: items {ItemIds}, {CurrencyCode}, period until {PeriodEndsAt}",
            transaction.Id,
            transaction.SubscriptionId,
            string.Join(", ", itemIds),
            transaction.CurrencyCode,
            endsAt);

        return new ProviderRenewal
        {
            ProviderSubscriptionId = transaction.SubscriptionId,
            ProviderPaymentId = transaction.Id,
            ItemIds = itemIds,
            CurrencyCode = transaction.CurrencyCode,
            PeriodEndsAt = endsAt.UtcDateTime,
            ProviderData = SerializeProviderData(envelope, transaction),
        };
    }

    /// <summary>
    /// A charge of the subscription outside its renewals, at what the customer paid (tax included).
    /// </summary>
    private ProviderCharge? TryReadCharge(EventEnvelope envelope, TransactionData transaction)
    {
        if (transaction.Id is null
            || transaction.SubscriptionId is null
            || transaction.CurrencyCode is null
            || !long.TryParse(transaction.Details?.Totals?.Total, NumberStyles.None, CultureInfo.InvariantCulture, out var total))
        {
            logger.LogWarning(
                "Paddle charge {TransactionId} of event {EventId} lacks its subscription, currency or total",
                transaction.Id,
                envelope.EventId);

            return null;
        }

        logger.LogInformation(
            "Paddle charge {TransactionId} (origin {Origin}) of subscription {SubscriptionId}: {Total} {CurrencyCode}",
            transaction.Id,
            transaction.Origin,
            transaction.SubscriptionId,
            total,
            transaction.CurrencyCode);

        return new ProviderCharge
        {
            ProviderSubscriptionId = transaction.SubscriptionId,
            ProviderPaymentId = transaction.Id,
            AmountMinorUnits = total,
            CurrencyCode = transaction.CurrencyCode,
            ProviderData = SerializeProviderData(envelope, transaction),
        };
    }

    /// <summary>
    /// A refund or a chargeback of a transaction. Paddle creates refunds as <c>pending_approval</c> (approved later,
    /// in <c>adjustment.updated</c>) and chargebacks by itself; a credit or a reversal is not one.
    /// </summary>
    private ProviderPaymentReversal? TryReadReversal(EventEnvelope envelope)
    {
        var adjustment = envelope.Data?.Deserialize<AdjustmentData>(PaddleApiClient.JsonOptions);

        if (adjustment?.TransactionId is null || adjustment.Action is null)
        {
            logger.LogWarning("Paddle event {EventId} {EventType} carries no adjustment action or transaction", envelope.EventId, envelope.EventType);
            return null;
        }

        ProviderPaymentReversalKind? kind = adjustment.Action switch
        {
            "refund" => ProviderPaymentReversalKind.Refund,
            "chargeback" or "chargeback_warning" => ProviderPaymentReversalKind.Chargeback,
            _ => null,
        };

        logger.LogInformation(
            "Paddle adjustment {AdjustmentId} in event {EventId} {EventType}: {Action} {Type} {Status} of transaction {TransactionId}, subscription {SubscriptionId}, total {Total}",
            adjustment.Id,
            envelope.EventId,
            envelope.EventType,
            adjustment.Action,
            adjustment.Type,
            adjustment.Status,
            adjustment.TransactionId,
            adjustment.SubscriptionId,
            adjustment.Totals?.Total);

        if (kind is null)
        {
            return null;
        }

        return new ProviderPaymentReversal
        {
            ProviderPaymentId = adjustment.TransactionId,
            ProviderSubscriptionId = adjustment.SubscriptionId,
            Kind = kind.Value,
            IsFull = adjustment.Type == "full",
            // A chargeback's amount is already returned; a refund only once approved.
            IsFinal = kind == ProviderPaymentReversalKind.Chargeback || adjustment.Status == "approved",
        };
    }

    /// <summary>
    /// Whether the subscription will renew by itself after the event: it is in a renewing status and no cancel or
    /// pause is scheduled.
    /// </summary>
    private ProviderSubscriptionChange? TryReadSubscriptionChange(EventEnvelope envelope)
    {
        var subscription = envelope.Data?.Deserialize<SubscriptionData>(PaddleApiClient.JsonOptions);

        if (subscription?.Id is null || subscription.Status is null)
        {
            logger.LogWarning(
                "Paddle event {EventId} {EventType} carries no subscription id or status",
                envelope.EventId,
                envelope.EventType);

            return null;
        }

        var scheduledAction = subscription.ScheduledChange?.Action;
        var autoRenews = RenewingStatuses.Contains(subscription.Status)
            && (scheduledAction is null || !StoppingScheduledActions.Contains(scheduledAction));

        logger.LogInformation(
            "Paddle subscription {SubscriptionId} in event {EventId} {EventType}: status {Status}, scheduled {ScheduledAction}, renews by itself {AutoRenews}, created by {TransactionId}",
            subscription.Id,
            envelope.EventId,
            envelope.EventType,
            subscription.Status,
            scheduledAction,
            autoRenews,
            subscription.TransactionId);

        return new ProviderSubscriptionChange
        {
            ProviderSubscriptionId = subscription.Id,
            AutoRenews = autoRenews,
            CreatedByProviderPaymentId = subscription.TransactionId,
            ProviderCustomerId = subscription.CustomerId,
        };
    }

    /// <summary>
    /// A transaction's items as our item ids, an id repeated for a quantity above one. A price we do not sell stays
    /// in the list as an empty id, so the comparison with what was bought refuses it.
    /// </summary>
    private List<Guid> MapItems(TransactionData transaction)
    {
        var itemIds = new List<Guid>();
        foreach (var item in transaction.Items ?? [])
        {
            var priceId = item.PriceId ?? item.Price?.Id;
            var itemId = priceId is null ? null : Options.FindItemId(priceId);

            if (itemId is null)
            {
                logger.LogWarning(
                    "Paddle transaction {TransactionId} has price {PriceId}, which no item of ours is mapped to",
                    transaction.Id,
                    priceId);
            }

            for (var i = 0; i < Math.Max(item.Quantity, 1); i++)
            {
                itemIds.Add(itemId ?? Guid.Empty);
            }
        }

        return itemIds;
    }

    private static string SerializeProviderData(EventEnvelope envelope, TransactionData transaction) =>
        JsonSerializer.Serialize(new
        {
            transactionId = transaction.Id,
            origin = transaction.Origin,
            customerId = transaction.CustomerId,
            subscriptionId = transaction.SubscriptionId,
            eventId = envelope.EventId,
        });

    private sealed record EventEnvelope(
        string? EventId,
        string? EventType,
        DateTimeOffset? OccurredAt,
        string? NotificationId,
        JsonElement? Data);

    private sealed record TransactionData(
        string? Id,
        string? Origin,
        string? CustomerId,
        string? SubscriptionId,
        string? CurrencyCode,
        PeriodData? BillingPeriod,
        Dictionary<string, JsonElement>? CustomData,
        IReadOnlyList<TransactionItemData>? Items,
        DetailsData? Details);

    private sealed record DetailsData(TotalsData? Totals);

    private sealed record TotalsData(string? Total);

    private sealed record PeriodData(DateTimeOffset? StartsAt, DateTimeOffset? EndsAt);

    private sealed record TransactionItemData(string? PriceId, PriceData? Price, int Quantity);

    private sealed record PriceData(string? Id);

    private sealed record SubscriptionData(
        string? Id,
        string? Status,
        string? CustomerId,
        string? TransactionId,
        ScheduledChangeData? ScheduledChange);

    private sealed record ScheduledChangeData(string? Action);

    private sealed record AdjustmentData(
        string? Id,
        string? Action,
        string? Type,
        string? Status,
        string? TransactionId,
        string? SubscriptionId,
        TotalsData? Totals);
}
