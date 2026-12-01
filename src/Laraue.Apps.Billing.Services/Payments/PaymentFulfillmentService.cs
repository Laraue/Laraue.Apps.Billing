using Laraue.Apps.Billing.DataAccess;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Core.DateTime.Services.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Laraue.Apps.Billing.Services.Payments;

/// <summary>
/// Gives the customer what a paid <see cref="Payment"/> was for. Does not know which provider took
/// the money.
/// </summary>
public interface IPaymentFulfillment
{
    /// <summary>
    /// Applies the purchase to the customer's subscription or token balance. Must run inside the
    /// caller's transaction, which also saves the changes, so the fulfilment and the payment's
    /// status change commit together.
    /// </summary>
    Task<PaymentFulfillmentResult> FulfillAsync(Payment payment, CancellationToken cancellationToken);

    /// <summary>
    /// Applies a renewal the provider charged by itself to the subscription it renews: the plan is paid until
    /// <paramref name="periodEndsAt"/> (never shortened). A plan that has already lapsed (the renewal came late, e.g.
    /// after the provider retried a card) is active again and replaces the Free plan provisioned meanwhile. The
    /// tariff tokens of the new period arrive when it starts (<see cref="BalanceSubscriptionToken.TokensPeriodEndsAt"/>).
    /// Same transaction rules as <see cref="FulfillAsync"/>.
    /// </summary>
    Task RenewAsync(
        Payment payment,
        Guid subscriptionId,
        DateTime periodEndsAt,
        CancellationToken cancellationToken);
}

/// <summary>
/// What a fulfilment did.
/// </summary>
/// <param name="SubscriptionId">The subscription a subscription payment activated or extended; null for a token pack.</param>
public sealed record PaymentFulfillmentResult(Guid? SubscriptionId);

public class PaymentFulfillmentService(
    DatabaseContext context,
    IDateTimeProvider dateTimeProvider,
    ILogger<PaymentFulfillmentService> logger) : IPaymentFulfillment
{
    public async Task<PaymentFulfillmentResult> FulfillAsync(Payment payment, CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        logger.LogInformation(
            "Fulfilling payment {PaymentId}: {Kind}, paid entity {PaidEntityId}, owner {OwnerId}",
            payment.Id,
            payment.Kind,
            payment.PaidEntityId,
            payment.OwnerId);

        switch (payment.Kind)
        {
            case PaymentKind.Subscription:
                return new PaymentFulfillmentResult(await ActivateSubscriptionAsync(payment, cancellationToken));
            case PaymentKind.TokenPack:
                await CreditTokenPackAsync(payment, cancellationToken);
                return new PaymentFulfillmentResult(null);
            default:
                throw new InvalidOperationException($"Unknown payment kind '{payment.Kind}'.");
        }
    }

    public async Task RenewAsync(
        Payment payment,
        Guid subscriptionId,
        DateTime periodEndsAt,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var now = dateTimeProvider.UtcNow;

        // The same key SubscriptionService locks on, so a concurrent provisioning waits for us.
        await context.Database.PgAdvisoryXactLock(payment.PaidEntityId.ToString(), cancellationToken);

        var subscription = await context.Subscriptions.SingleAsync(x => x.Id == subscriptionId, cancellationToken);
        var balance = await context.BalanceSubscriptionTokens
            .SingleAsync(x => x.SubscriptionId == subscriptionId, cancellationToken);

        var previousFinishesAt = subscription.CurrentPeriodFinishesAt;
        var lapsed = subscription.Status != SubscriptionStatus.Active
            || previousFinishesAt is null
            || previousFinishesAt <= now;

        if (lapsed)
        {
            // While it was lapsed the entity got a Free plan; the renewed one replaces it, keeping its free allowance.
            var replaced = await context.Subscriptions
                .Where(x => x.Id != subscriptionId
                    && x.ServiceId == subscription.ServiceId
                    && x.PaidEntityId == subscription.PaidEntityId
                    && x.Status == SubscriptionStatus.Active
                    && (x.CurrentPeriodFinishesAt == null || x.CurrentPeriodFinishesAt > now))
                .ToListAsync(cancellationToken);

            foreach (var other in replaced)
            {
                other.Status = SubscriptionStatus.Cancelled;
                other.CurrentPeriodFinishesAt = now;

                balance.FreeTokensCount = await context.BalanceSubscriptionTokens
                    .Where(x => x.SubscriptionId == other.Id)
                    .Select(x => x.FreeTokensCount)
                    .SingleAsync(cancellationToken);
            }

            subscription.Status = SubscriptionStatus.Active;
            subscription.CurrentPeriodFinishesAt = periodEndsAt;

            // Its new period starts now: the next read grants that period's tokens.
            balance.TokensPeriodEndsAt = now;

            logger.LogInformation(
                "Payment {PaymentId}: lapsed subscription {SubscriptionId} renewed until {CurrentPeriodFinishesAt}, replacing {ReplacedSubscriptionIds}",
                payment.Id,
                subscriptionId,
                periodEndsAt,
                string.Join(", ", replaced.Select(x => x.Id)));
        }
        else
        {
            subscription.CurrentPeriodFinishesAt = periodEndsAt > previousFinishesAt ? periodEndsAt : previousFinishesAt;

            logger.LogInformation(
                "Payment {PaymentId}: subscription {SubscriptionId} renewed, paid until {PreviousFinishesAt} -> {CurrentPeriodFinishesAt}",
                payment.Id,
                subscriptionId,
                previousFinishesAt,
                subscription.CurrentPeriodFinishesAt);
        }

        // A plan from before token periods starts counting them from its old end; a lapsed plan's past boundary
        // makes the next read grant the new period's tokens.
        balance.TokensPeriodEndsAt ??= previousFinishesAt ?? now;
    }

    /// <summary>
    /// Buying the tariff the customer is already on extends it by one billing period; its tokens for that period
    /// arrive when the period starts. Buying another tariff replaces the current subscription right away: the old
    /// one is cancelled, the unused free allowance moves to the new one, which gets its month's tokens at once.
    /// </summary>
    private async Task<Guid> ActivateSubscriptionAsync(Payment payment, CancellationToken cancellationToken)
    {
        var now = dateTimeProvider.UtcNow;

        // The same key SubscriptionService locks on, so a concurrent provisioning waits for us.
        await context.Database.PgAdvisoryXactLock(payment.PaidEntityId.ToString(), cancellationToken);

        var tariff = await context.Tariffs
            .Where(x => x.Id == payment.TariffId)
            .Select(x => new { x.Id, x.IncludedTokensCount, x.BillingPeriod })
            .SingleAsync(cancellationToken);

        var current = await context.Subscriptions
            .Where(x => x.ServiceId == payment.ServiceId
                && x.PaidEntityId == payment.PaidEntityId
                && x.Status == SubscriptionStatus.Active
                && (x.CurrentPeriodFinishesAt == null || x.CurrentPeriodFinishesAt > now))
            .SingleOrDefaultAsync(cancellationToken);

        logger.LogInformation(
            "Payment {PaymentId}: tariff {TariffId} ({IncludedTokensCount} tokens, {BillingPeriod}), current subscription {CurrentSubscriptionId} on tariff {CurrentTariffId} until {CurrentPeriodFinishesAt}",
            payment.Id,
            tariff.Id,
            tariff.IncludedTokensCount,
            tariff.BillingPeriod,
            current?.Id,
            current?.TariffId,
            current?.CurrentPeriodFinishesAt);

        if (current is not null && current.TariffId == tariff.Id)
        {
            var balance = await context.BalanceSubscriptionTokens
                .SingleAsync(x => x.SubscriptionId == current.Id, cancellationToken);

            var previousFinishesAt = current.CurrentPeriodFinishesAt;
            current.CurrentPeriodFinishesAt = GetPeriodFinish(previousFinishesAt ?? now, tariff.BillingPeriod);

            // The paid-for month's tokens arrive when it starts (SubscriptionService resets them at the boundary);
            // a plan from before token periods starts counting them from its old end.
            balance.TokensPeriodEndsAt ??= previousFinishesAt;

            // The subscription keeps the add-on of its last payment: a bigger one applies at once, and
            // renewing without one removes it.
            var previousStorageAddonId = current.StorageAddonId;
            current.StorageAddonId = payment.StorageAddonId;

            logger.LogInformation(
                "Payment {PaymentId}: subscription {SubscriptionId} extended until {CurrentPeriodFinishesAt}, tokens {SubscriptionTokensCount} until {TokensPeriodEndsAt}, storage add-on {PreviousStorageAddonId} -> {StorageAddonId}",
                payment.Id,
                current.Id,
                current.CurrentPeriodFinishesAt,
                balance.SubscriptionTokensCount,
                balance.TokensPeriodEndsAt,
                previousStorageAddonId,
                current.StorageAddonId);

            return current.Id;
        }

        var carriedFreeTokensCount = 0L;

        if (current is not null)
        {
            carriedFreeTokensCount = await context.BalanceSubscriptionTokens
                .Where(x => x.SubscriptionId == current.Id)
                .Select(x => x.FreeTokensCount)
                .SingleAsync(cancellationToken);

            current.Status = SubscriptionStatus.Cancelled;
            current.CurrentPeriodFinishesAt = now;

            logger.LogInformation(
                "Payment {PaymentId}: subscription {SubscriptionId} cancelled, {FreeTokensCount} free tokens carried over",
                payment.Id,
                current.Id,
                carriedFreeTokensCount);
        }

        var subscriptionId = Guid.NewGuid();
        var finishesAt = GetPeriodFinish(now, tariff.BillingPeriod);

        context.Subscriptions.Add(new Subscription
        {
            Id = subscriptionId,
            ServiceId = payment.ServiceId,
            TariffId = tariff.Id,
            StorageAddonId = payment.StorageAddonId,
            OwnerId = payment.OwnerId,
            PaidEntityId = payment.PaidEntityId,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStartedAt = now,
            CurrentPeriodFinishesAt = finishesAt,
        });

        context.BalanceSubscriptionTokens.Add(new BalanceSubscriptionToken
        {
            SubscriptionId = subscriptionId,
            SubscriptionTokensCount = tariff.IncludedTokensCount,
            FreeTokensCount = carriedFreeTokensCount,
            TokensPeriodEndsAt = finishesAt,
        });

        logger.LogInformation(
            "Payment {PaymentId}: subscription {SubscriptionId} created on tariff {TariffId} with storage add-on {StorageAddonId} until {CurrentPeriodFinishesAt}, {SubscriptionTokensCount} tokens granted",
            payment.Id,
            subscriptionId,
            tariff.Id,
            payment.StorageAddonId,
            finishesAt,
            tariff.IncludedTokensCount);

        AddLedgerRow(payment, TokenTransactionReason.TariffGrant, tariff.IncludedTokensCount, now);

        return subscriptionId;
    }

    private async Task CreditTokenPackAsync(Payment payment, CancellationToken cancellationToken)
    {
        var now = dateTimeProvider.UtcNow;

        await context.Database.PgAdvisoryXactLock(payment.PaidEntityId.ToString(), cancellationToken);

        var pack = await context.TokenPacks
            .Where(x => x.Id == payment.TokenPackId)
            .Select(x => new { x.Id, x.TokensCount, x.ExpirationDuration, x.ExpirationPeriod })
            .SingleAsync(cancellationToken);

        var expiredAt = pack.ExpirationPeriod == BillingPeriod.Month
            ? now.AddMonths(pack.ExpirationDuration)
            : now.AddYears(100);

        context.PurchasedTokenPacks.Add(new PurchasedTokenPack
        {
            Id = Guid.NewGuid(),
            PaidEntityId = payment.PaidEntityId,
            TokenPackId = pack.Id,
            PurchasedAt = now,
            PaymentId = payment.Id,
            ExpiredAt = expiredAt,
        });

        var balance = await context.BalancePurchasedTokens
            .SingleOrDefaultAsync(x => x.PaidEntityId == payment.PaidEntityId, cancellationToken);

        logger.LogInformation(
            "Payment {PaymentId}: token pack {TokenPackId} ({TokensCount} tokens) expires at {ExpiredAt}, purchased balance before {BalanceBefore}",
            payment.Id,
            pack.Id,
            pack.TokensCount,
            expiredAt,
            balance?.Balance ?? 0);

        if (balance is null)
        {
            context.BalancePurchasedTokens.Add(new BalancePurchasedToken
            {
                PaidEntityId = payment.PaidEntityId,
                Balance = pack.TokensCount,
            });
        }
        else
        {
            balance.Balance += pack.TokensCount;
        }

        AddLedgerRow(payment, TokenTransactionReason.Purchase, pack.TokensCount, now);
    }

    private static DateTime? GetPeriodFinish(DateTime start, BillingPeriod period)
        => period == BillingPeriod.Month ? start.AddMonths(1) : null;

    private void AddLedgerRow(Payment payment, TokenTransactionReason reason, long delta, DateTime now)
    {
        logger.LogInformation(
            "Payment {PaymentId}: ledger row {Reason} {Delta} for paid entity {PaidEntityId}",
            payment.Id,
            reason,
            delta,
            payment.PaidEntityId);

        context.TokenTransactions.Add(new TokenTransaction
        {
            Id = Guid.NewGuid(),
            PaidEntityId = payment.PaidEntityId,
            OwnerId = payment.OwnerId,
            ServiceId = payment.ServiceId,
            Status = TokenSpentStatus.Confirmed,
            Reason = reason,
            CreatedAt = now,
            FinishedAt = now,
            Delta = delta,
        });
    }
}
