using Laraue.Apps.Billing.DataAccess;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.Services.Metrics;
using Laraue.Apps.Billing.Services.Resources;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.Exceptions.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Laraue.Apps.Billing.Services.Payments;

/// <summary>
/// What Billing does with a provider that renews plans by itself (e.g. Paddle): links our subscription to the
/// provider's, applies the periods the provider charges, follows whether it will renew, and remembers the payer's
/// customer at the provider. Provider-neutral: it sees only <see cref="ProviderEvent"/> parts and provider codes.
/// Every method needs a transaction started by the caller.
/// </summary>
public interface IProviderSubscriptionEvents
{
    /// <summary>
    /// Links a subscription our payment activated to the provider's subscription, which renews it from now on.
    /// </summary>
    Task LinkAsync(
        string providerCode,
        Guid subscriptionId,
        string providerSubscriptionId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Remembers the payer's customer at the provider, for their next payments. Keeps the first one known.
    /// </summary>
    Task SaveCustomerAsync(
        string providerCode,
        Guid ownerId,
        string providerCustomerId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Applies a period the provider charged: records a paid payment for it and extends the plan. Returns the
    /// payment, or null when the provider's subscription is not one of ours (nothing to apply).
    /// </summary>
    Task<Guid?> RenewAsync(string providerCode, ProviderRenewal renewal, CancellationToken cancellationToken);

    /// <summary>
    /// Records a charge of the provider's subscription outside its renewals (e.g. the prorated difference of an
    /// upgrade, which was applied when the provider accepted it) as a paid payment. Returns the payment, or null when
    /// the subscription is not one of ours.
    /// </summary>
    Task<Guid?> RecordChargeAsync(string providerCode, ProviderCharge charge, CancellationToken cancellationToken);

    /// <summary>
    /// Takes back what a refunded or charged-back payment bought (decision 13): a plan ends now (its tariff tokens
    /// removed, the provider subscription cancelled so it never charges again); a token pack loses the tokens still left
    /// in it. The payment becomes <see cref="PaymentStatus.Refunded"/> or <see cref="PaymentStatus.ChargedBack"/>, once.
    /// Returns the payment, or null when it is not one of ours.
    /// </summary>
    Task<Guid?> ReverseAsync(string providerCode, ProviderPaymentReversal reversal, CancellationToken cancellationToken);

    /// <summary>
    /// Applies a change of the provider's subscription that happened at <paramref name="occurredAt"/>; an older one
    /// than the last applied is ignored. Returns whether it applied to a subscription of ours.
    /// </summary>
    Task<bool> ChangeAsync(
        string providerCode,
        ProviderSubscriptionChange change,
        DateTime occurredAt,
        CancellationToken cancellationToken);
}

public class ProviderSubscriptionEvents(
    DatabaseContext context,
    IPaymentFulfillment fulfillment,
    IPaymentProviderRegistry providerRegistry,
    IDateTimeProvider dateTimeProvider,
    BillingMetrics metrics,
    ILogger<ProviderSubscriptionEvents> logger) : IProviderSubscriptionEvents
{
    public async Task LinkAsync(
        string providerCode,
        Guid subscriptionId,
        string providerSubscriptionId,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var subscription = await context.Subscriptions.SingleAsync(x => x.Id == subscriptionId, cancellationToken);

        if (subscription.Provider == providerCode && subscription.ProviderSubscriptionId == providerSubscriptionId)
        {
            return;
        }

        subscription.Provider = providerCode;
        subscription.ProviderSubscriptionId = providerSubscriptionId;
        subscription.AutoRenews = true;

        await context.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Subscription {SubscriptionId} linked to {Provider} subscription {ProviderSubscriptionId}, renews by itself",
            subscriptionId,
            providerCode,
            providerSubscriptionId);
    }

    public async Task SaveCustomerAsync(
        string providerCode,
        Guid ownerId,
        string providerCustomerId,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var known = await context.PaymentProviderCustomers
            .Where(x => x.Provider == providerCode && x.OwnerId == ownerId)
            .Select(x => x.ProviderCustomerId)
            .SingleOrDefaultAsync(cancellationToken);

        if (known is not null)
        {
            if (known != providerCustomerId)
            {
                logger.LogWarning(
                    "Owner {OwnerId} paid as {Provider} customer {ProviderCustomerId}, but is already known as {KnownProviderCustomerId}; keeping the known one",
                    ownerId,
                    providerCode,
                    providerCustomerId,
                    known);
            }

            return;
        }

        context.PaymentProviderCustomers.Add(new PaymentProviderCustomer
        {
            Id = Guid.NewGuid(),
            Provider = providerCode,
            OwnerId = ownerId,
            ProviderCustomerId = providerCustomerId,
            CreatedAt = dateTimeProvider.UtcNow,
        });

        await context.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Owner {OwnerId} is {Provider} customer {ProviderCustomerId}",
            ownerId,
            providerCode,
            providerCustomerId);
    }

    public async Task<Guid?> RenewAsync(string providerCode, ProviderRenewal renewal, CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var subscription = await context.Subscriptions
            .Where(x => x.Provider == providerCode && x.ProviderSubscriptionId == renewal.ProviderSubscriptionId)
            .SingleOrDefaultAsync(cancellationToken);

        if (subscription is null)
        {
            logger.LogWarning(
                "{Provider} charged a renewal {ProviderPaymentId} of subscription {ProviderSubscriptionId}, which is not linked to any of ours",
                providerCode,
                renewal.ProviderPaymentId,
                renewal.ProviderSubscriptionId);

            return null;
        }

        var existing = await context.Payments
            .Where(x => x.Provider == providerCode && x.ProviderPaymentId == renewal.ProviderPaymentId)
            .Select(x => (Guid?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);

        if (existing is not null)
        {
            logger.LogInformation(
                "{Provider} renewal {ProviderPaymentId} is already recorded as payment {PaymentId}, nothing to do",
                providerCode,
                renewal.ProviderPaymentId,
                existing);

            return existing;
        }

        // A scheduled downgrade is what the provider charges from this renewal on.
        var renewedTariffId = subscription.HasScheduledChange ? subscription.ScheduledTariffId!.Value : subscription.TariffId;
        var renewedStorageAddonId = subscription.HasScheduledChange ? subscription.ScheduledStorageAddonId : subscription.StorageAddonId;

        Guid?[] subscribedTo = [renewedTariffId, renewedStorageAddonId];
        var expectedItemIds = subscribedTo.OfType<Guid>().Order().ToList();

        if (!renewal.ItemIds.Order().SequenceEqual(expectedItemIds))
        {
            logger.LogWarning(
                "{Provider} renewal {ProviderPaymentId} of subscription {SubscriptionId} charged items {ItemIds}, the plan is {ExpectedItemIds}",
                providerCode,
                renewal.ProviderPaymentId,
                subscription.Id,
                string.Join(", ", renewal.ItemIds),
                string.Join(", ", expectedItemIds));

            throw new BadRequestException(
                nameof(renewal),
                string.Format(Errors.RenewalItemsMismatch, renewal.ProviderPaymentId, subscription.Id));
        }

        if (subscription.HasScheduledChange)
        {
            logger.LogInformation(
                "{Provider} renewal {ProviderPaymentId} switches subscription {SubscriptionId} as scheduled: tariff {TariffId} -> {ScheduledTariffId}, add-on {StorageAddonId} -> {ScheduledStorageAddonId}",
                providerCode,
                renewal.ProviderPaymentId,
                subscription.Id,
                subscription.TariffId,
                renewedTariffId,
                subscription.StorageAddonId,
                renewedStorageAddonId);

            subscription.TariffId = renewedTariffId;
            subscription.StorageAddonId = renewedStorageAddonId;
            subscription.HasScheduledChange = false;
            subscription.ScheduledTariffId = null;
            subscription.ScheduledStorageAddonId = null;
        }

        var amountMinorUnits = await GetListPriceMinorUnitsAsync(
            renewedTariffId,
            renewedStorageAddonId,
            renewal.CurrencyCode,
            cancellationToken);

        var now = dateTimeProvider.UtcNow;
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            ServiceId = subscription.ServiceId,
            Kind = PaymentKind.Subscription,
            PaidEntityId = subscription.PaidEntityId,
            OwnerId = subscription.OwnerId,
            TariffId = renewedTariffId,
            StorageAddonId = renewedStorageAddonId,
            AmountMinorUnits = amountMinorUnits,
            CurrencyCode = renewal.CurrencyCode.ToUpperInvariant(),
            Status = PaymentStatus.Paid,
            Provider = providerCode,
            ProviderPaymentId = renewal.ProviderPaymentId,
            ProviderData = renewal.ProviderData,
            CreatedAt = now,
            PaidAt = now,
        };

        context.Payments.Add(payment);

        await fulfillment.RenewAsync(payment, subscription.Id, renewal.PeriodEndsAt, cancellationToken);

        await context.SaveChangesAsync(cancellationToken);

        metrics.RecordPaymentCreated(providerCode, PaymentKind.Subscription, payment.CurrencyCode);
        metrics.RecordPaymentCompleted(providerCode, PaymentKind.Subscription, PaymentStatus.Paid);
        metrics.RecordPaymentAmount(providerCode, payment.CurrencyCode, amountMinorUnits);

        logger.LogInformation(
            "{Provider} renewal {ProviderPaymentId} recorded as payment {PaymentId} of subscription {SubscriptionId}: {AmountMinorUnits} {CurrencyCode}, paid until {PeriodEndsAt}",
            providerCode,
            renewal.ProviderPaymentId,
            payment.Id,
            subscription.Id,
            amountMinorUnits,
            payment.CurrencyCode,
            renewal.PeriodEndsAt);

        return payment.Id;
    }

    public async Task<Guid?> RecordChargeAsync(string providerCode, ProviderCharge charge, CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var subscription = await context.Subscriptions
            .Where(x => x.Provider == providerCode && x.ProviderSubscriptionId == charge.ProviderSubscriptionId)
            .Select(x => new { x.Id, x.ServiceId, x.TariffId, x.StorageAddonId, x.PaidEntityId, x.OwnerId })
            .SingleOrDefaultAsync(cancellationToken);

        if (subscription is null)
        {
            logger.LogWarning(
                "{Provider} charged {ProviderPaymentId} on subscription {ProviderSubscriptionId}, which is not linked to any of ours",
                providerCode,
                charge.ProviderPaymentId,
                charge.ProviderSubscriptionId);

            return null;
        }

        var existing = await context.Payments
            .Where(x => x.Provider == providerCode && x.ProviderPaymentId == charge.ProviderPaymentId)
            .Select(x => (Guid?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);

        if (existing is not null)
        {
            return existing;
        }

        var now = dateTimeProvider.UtcNow;
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            ServiceId = subscription.ServiceId,
            Kind = PaymentKind.Subscription,
            PaidEntityId = subscription.PaidEntityId,
            OwnerId = subscription.OwnerId,
            TariffId = subscription.TariffId,
            StorageAddonId = subscription.StorageAddonId,
            AmountMinorUnits = charge.AmountMinorUnits,
            CurrencyCode = charge.CurrencyCode.ToUpperInvariant(),
            Status = PaymentStatus.Paid,
            Provider = providerCode,
            ProviderPaymentId = charge.ProviderPaymentId,
            ProviderData = charge.ProviderData,
            CreatedAt = now,
            PaidAt = now,
        };

        context.Payments.Add(payment);
        await context.SaveChangesAsync(cancellationToken);

        metrics.RecordPaymentCreated(providerCode, PaymentKind.Subscription, payment.CurrencyCode);
        metrics.RecordPaymentCompleted(providerCode, PaymentKind.Subscription, PaymentStatus.Paid);
        metrics.RecordPaymentAmount(providerCode, payment.CurrencyCode, payment.AmountMinorUnits);

        logger.LogInformation(
            "{Provider} charge {ProviderPaymentId} of subscription {SubscriptionId} recorded as payment {PaymentId}: {AmountMinorUnits} {CurrencyCode}",
            providerCode,
            charge.ProviderPaymentId,
            subscription.Id,
            payment.Id,
            payment.AmountMinorUnits,
            payment.CurrencyCode);

        return payment.Id;
    }

    public async Task<Guid?> ReverseAsync(
        string providerCode,
        ProviderPaymentReversal reversal,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var paymentId = await context.Payments
            .Where(x => x.Provider == providerCode && x.ProviderPaymentId == reversal.ProviderPaymentId)
            .Select(x => (Guid?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);

        if (paymentId is null)
        {
            logger.LogWarning(
                "{Provider} {Kind} of {ProviderPaymentId}, which is not a payment of ours",
                providerCode,
                reversal.Kind,
                reversal.ProviderPaymentId);

            return null;
        }

        await context.Database.PgAdvisoryPaymentXactLock(paymentId.Value, cancellationToken);
        var payment = await context.Payments.SingleAsync(x => x.Id == paymentId, cancellationToken);

        if (payment.Status is PaymentStatus.Refunded or PaymentStatus.ChargedBack)
        {
            logger.LogInformation(
                "Payment {PaymentId} is already {Status}, the {Kind} changes nothing",
                payment.Id,
                payment.Status,
                reversal.Kind);

            return payment.Id;
        }

        if (payment.Status != PaymentStatus.Paid)
        {
            logger.LogWarning(
                "{Provider} {Kind} of payment {PaymentId}, which is {Status}: nothing was granted to take back",
                providerCode,
                reversal.Kind,
                payment.Id,
                payment.Status);

            return payment.Id;
        }

        payment.Status = reversal.Kind == ProviderPaymentReversalKind.Chargeback
            ? PaymentStatus.ChargedBack
            : PaymentStatus.Refunded;

        // The same key the fulfilment and the provisioning lock on.
        await context.Database.PgAdvisoryXactLock(payment.PaidEntityId.ToString(), cancellationToken);

        if (payment.Kind == PaymentKind.Subscription)
        {
            await EndPlanAsync(providerCode, payment, reversal, cancellationToken);
        }
        else
        {
            await RevokeTokenPackAsync(payment, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);

        metrics.RecordPaymentCompleted(providerCode, payment.Kind, payment.Status);

        logger.LogInformation(
            "Payment {PaymentId} ({Kind}) of paid entity {PaidEntityId} marked {Status} after a {Provider} {ReversalKind}",
            payment.Id,
            payment.Kind,
            payment.PaidEntityId,
            payment.Status,
            providerCode,
            reversal.Kind);

        return payment.Id;
    }

    /// <summary>
    /// The plan the payment paid for ends now and lapses to Free; its tariff tokens are taken back; the provider
    /// subscription is cancelled at once, so it does not charge (and renew the plan) again.
    /// </summary>
    private async Task EndPlanAsync(
        string providerCode,
        Payment payment,
        ProviderPaymentReversal reversal,
        CancellationToken cancellationToken)
    {
        var now = dateTimeProvider.UtcNow;

        var subscription = reversal.ProviderSubscriptionId is { } providerSubscriptionId
            ? await context.Subscriptions.SingleOrDefaultAsync(
                x => x.Provider == providerCode && x.ProviderSubscriptionId == providerSubscriptionId,
                cancellationToken)
            : await context.Subscriptions
                .Where(x => x.ServiceId == payment.ServiceId
                    && x.PaidEntityId == payment.PaidEntityId
                    && x.TariffId == payment.TariffId
                    && x.Status == SubscriptionStatus.Active)
                .OrderByDescending(x => x.CurrentPeriodStartedAt)
                .FirstOrDefaultAsync(cancellationToken);

        if (subscription is null)
        {
            logger.LogWarning("Payment {PaymentId}: no plan found to end", payment.Id);
            return;
        }

        var wasRenewing = subscription.AutoRenews;
        var previousFinishesAt = subscription.CurrentPeriodFinishesAt;

        if (subscription.Status == SubscriptionStatus.Active && (previousFinishesAt is null || previousFinishesAt > now))
        {
            subscription.CurrentPeriodFinishesAt = now;
        }

        subscription.Status = SubscriptionStatus.Cancelled;
        subscription.AutoRenews = false;
        subscription.HasScheduledChange = false;
        subscription.ScheduledTariffId = null;
        subscription.ScheduledStorageAddonId = null;

        var balance = await context.BalanceSubscriptionTokens
            .SingleOrDefaultAsync(x => x.SubscriptionId == subscription.Id, cancellationToken);

        var revoked = balance?.SubscriptionTokensCount ?? 0;
        if (balance is not null && revoked > 0)
        {
            balance.SubscriptionTokensCount = 0;
            AddRevokedLedgerRow(payment, -revoked, now);
        }

        logger.LogInformation(
            "Payment {PaymentId}: subscription {SubscriptionId} ended (was paid until {PreviousFinishesAt}), {RevokedTokens} tariff tokens taken back, renewed by itself {WasRenewing}",
            payment.Id,
            subscription.Id,
            previousFinishesAt,
            revoked,
            wasRenewing);

        if (wasRenewing
            && subscription.ProviderSubscriptionId is { } toCancel
            && providerRegistry.Get(providerCode) is IPaymentSubscriptionProvider provider)
        {
            // A failure rolls the whole reversal back, so the provider's retry does it again.
            await provider.CancelNowAsync(toCancel, cancellationToken);

            logger.LogInformation(
                "Payment {PaymentId}: {Provider} subscription {ProviderSubscriptionId} cancelled",
                payment.Id,
                providerCode,
                toCancel);
        }
    }

    /// <summary>
    /// The pack the payment bought expires now; the tokens still left in it leave the purchased balance.
    /// </summary>
    private async Task RevokeTokenPackAsync(Payment payment, CancellationToken cancellationToken)
    {
        var now = dateTimeProvider.UtcNow;

        var pack = await context.PurchasedTokenPacks.SingleOrDefaultAsync(x => x.PaymentId == payment.Id, cancellationToken);

        if (pack is null)
        {
            // Packs bought before the payment was recorded on them: the one bought closest to the payment.
            var paidAt = payment.PaidAt ?? payment.CreatedAt;
            var candidates = await context.PurchasedTokenPacks
                .Where(x => x.PaidEntityId == payment.PaidEntityId && x.TokenPackId == payment.TokenPackId && x.PaymentId == null)
                .ToListAsync(cancellationToken);

            pack = candidates.MinBy(x => (x.PurchasedAt - paidAt).Duration());
        }

        if (pack is null)
        {
            logger.LogWarning("Payment {PaymentId}: no token pack found to take back", payment.Id);
            return;
        }

        var tokensCount = await context.TokenPacks
            .Where(x => x.Id == pack.TokenPackId)
            .Select(x => x.TokensCount)
            .SingleAsync(cancellationToken);

        var spent = await context.TokenTransactionPurchasedTokenPacks
            .Where(x => x.PurchasedTokenPackId == pack.Id)
            .SumAsync(x => (long?)x.ChargedAmount, cancellationToken) ?? 0;

        pack.ExpiredAt = now;

        var balance = await context.BalancePurchasedTokens
            .SingleOrDefaultAsync(x => x.PaidEntityId == payment.PaidEntityId, cancellationToken);

        var revoked = Math.Min(Math.Max(tokensCount - spent, 0), balance?.Balance ?? 0);
        if (balance is not null && revoked > 0)
        {
            balance.Balance -= revoked;
            AddRevokedLedgerRow(payment, -revoked, now);
        }

        logger.LogInformation(
            "Payment {PaymentId}: token pack {PurchasedTokenPackId} expired now, {RevokedTokens} of its {TokensCount} tokens taken back ({SpentTokens} spent)",
            payment.Id,
            pack.Id,
            revoked,
            tokensCount,
            spent);
    }

    private void AddRevokedLedgerRow(Payment payment, long delta, DateTime now)
    {
        context.TokenTransactions.Add(new TokenTransaction
        {
            Id = Guid.NewGuid(),
            PaidEntityId = payment.PaidEntityId,
            OwnerId = payment.OwnerId,
            ServiceId = payment.ServiceId,
            Status = TokenSpentStatus.Confirmed,
            Reason = TokenTransactionReason.Revoked,
            CreatedAt = now,
            FinishedAt = now,
            Delta = delta,
        });
    }

    public async Task<bool> ChangeAsync(
        string providerCode,
        ProviderSubscriptionChange change,
        DateTime occurredAt,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var subscription = await context.Subscriptions
            .SingleOrDefaultAsync(
                x => x.Provider == providerCode && x.ProviderSubscriptionId == change.ProviderSubscriptionId,
                cancellationToken);

        if (subscription is null && change.CreatedByProviderPaymentId is { } createdBy)
        {
            subscription = await LinkByCreatingPaymentAsync(providerCode, change, createdBy, cancellationToken);
        }

        if (subscription is null)
        {
            logger.LogInformation(
                "{Provider} subscription {ProviderSubscriptionId} is not linked to any of ours (yet), the change is not applied",
                providerCode,
                change.ProviderSubscriptionId);

            return false;
        }

        if (subscription.ProviderUpdatedAt is { } lastApplied && lastApplied > occurredAt)
        {
            logger.LogInformation(
                "{Provider} change of subscription {SubscriptionId} from {OccurredAt} is older than the last applied one from {ProviderUpdatedAt}, ignored",
                providerCode,
                subscription.Id,
                occurredAt,
                lastApplied);

            return true;
        }

        var previousAutoRenews = subscription.AutoRenews;
        subscription.AutoRenews = change.AutoRenews;
        subscription.ProviderUpdatedAt = occurredAt;

        await context.SaveChangesAsync(cancellationToken);

        if (change.ProviderCustomerId is { } customerId)
        {
            await SaveCustomerAsync(providerCode, subscription.OwnerId, customerId, cancellationToken);
        }

        logger.LogInformation(
            "{Provider} subscription {ProviderSubscriptionId} changed at {OccurredAt}: subscription {SubscriptionId} renews by itself {PreviousAutoRenews} -> {AutoRenews}, paid until {CurrentPeriodFinishesAt}",
            providerCode,
            change.ProviderSubscriptionId,
            occurredAt,
            subscription.Id,
            previousAutoRenews,
            subscription.AutoRenews,
            subscription.CurrentPeriodFinishesAt);

        return true;
    }

    /// <summary>
    /// The provider created its subscription from our payment, but the payment's own notification has not linked
    /// them yet (events can come in any order). Links them when that payment is paid, i.e. our subscription exists.
    /// </summary>
    private async Task<Subscription?> LinkByCreatingPaymentAsync(
        string providerCode,
        ProviderSubscriptionChange change,
        string createdByProviderPaymentId,
        CancellationToken cancellationToken)
    {
        var payment = await context.Payments
            .Where(x => x.Provider == providerCode && x.ProviderPaymentId == createdByProviderPaymentId)
            .Select(x => new { x.Id, x.Status, x.ServiceId, x.PaidEntityId, x.TariffId })
            .SingleOrDefaultAsync(cancellationToken);

        if (payment is not { Status: PaymentStatus.Paid })
        {
            logger.LogInformation(
                "{Provider} subscription {ProviderSubscriptionId} was created by {ProviderPaymentId}, whose payment {PaymentId} is {Status}; its notification will link them",
                providerCode,
                change.ProviderSubscriptionId,
                createdByProviderPaymentId,
                payment?.Id,
                payment?.Status);

            return null;
        }

        var now = dateTimeProvider.UtcNow;
        var subscription = await context.Subscriptions
            .Where(x => x.ServiceId == payment.ServiceId
                && x.PaidEntityId == payment.PaidEntityId
                && x.TariffId == payment.TariffId
                && x.Status == SubscriptionStatus.Active
                && x.CurrentPeriodFinishesAt > now)
            .SingleOrDefaultAsync(cancellationToken);

        if (subscription is null)
        {
            return null;
        }

        await LinkAsync(providerCode, subscription.Id, change.ProviderSubscriptionId, cancellationToken);

        return subscription;
    }

    private async Task<long> GetListPriceMinorUnitsAsync(
        Guid tariffId,
        Guid? storageAddonId,
        string currencyCode,
        CancellationToken cancellationToken)
    {
        var tariffPrice = await context.Tariffs
            .Where(x => x.Id == tariffId)
            .Select(x => x.Price)
            .SingleAsync(cancellationToken);

        var addonPrice = storageAddonId is null
            ? 0
            : await context.StorageAddons
                .Where(x => x.Id == storageAddonId)
                .Select(x => x.Price)
                .SingleAsync(cancellationToken);

        var code = currencyCode.ToUpperInvariant();
        var rate = await context.CurrencyRates.SingleOrDefaultAsync(x => x.Code == code, cancellationToken)
            ?? throw new BadRequestException(nameof(currencyCode), string.Format(Errors.CurrencyRateNotFound, code));

        var amount = PriceCalculator.ConvertPrice(tariffPrice + addonPrice, rate.RateToUsd, rate.RoundingStep, rate.RoundingMode);

        return (long)decimal.Round(amount * 100, 0, MidpointRounding.AwayFromZero);
    }
}
