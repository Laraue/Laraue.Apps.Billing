using Laraue.Apps.Billing.DataAccess;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Core.DateTime.Services.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Laraue.Apps.Billing.Services.Payments;

/// <summary>
/// Changes the tariff or storage add-on of a plan a provider renews by itself (BRD-394 decisions 4, 5, 12):
/// <list type="bullet">
/// <item>an upgrade (a higher monthly price) applies now: the provider charges the prorated difference, or nothing when
/// it is under <see cref="FreeUpgradeBelowMinorUnits"/>, and the plan gets the difference in monthly tokens for the rest
/// of the period;</item>
/// <item>a downgrade (a lower monthly price) waits for the end of the paid period: the provider's items change now with
/// no charge, so its next renewal charges the cheaper plan, and that renewal switches our plan;</item>
/// <item>the same monthly price switches now with no charge; the current plan again withdraws a scheduled downgrade.</item>
/// </list>
/// Needs a transaction started by the caller.
/// </summary>
public interface ISubscriptionChangeService
{
    Task<SubscriptionChangeResult> ChangeAsync(ChangeSubscriptionRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// What <see cref="ChangeAsync"/> would do, with nothing applied: whether it applies now and what is charged, or
    /// when it takes effect, or why it is refused.
    /// </summary>
    Task<SubscriptionChangeResult> PreviewAsync(ChangeSubscriptionRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// A link to the provider's page where the payer manages the plan themselves (cancel, resume, card, invoices), for
    /// the latest plan of the entity a provider renews or renewed until now; null when it has none.
    /// </summary>
    Task<string?> GetManagementUrlAsync(ServiceId serviceId, Guid paidEntityId, CancellationToken cancellationToken);
}

public sealed record ChangeSubscriptionRequest
{
    public required ServiceId ServiceId { get; init; }

    /// <summary>
    /// The user or organization the plan covers.
    /// </summary>
    public required Guid PaidEntityId { get; init; }

    public required bool IsOrganization { get; init; }

    /// <summary>
    /// The tariff the plan should be on.
    /// </summary>
    public required Guid TariffId { get; init; }

    /// <summary>
    /// The storage add-on the plan should have; null for none.
    /// </summary>
    public Guid? StorageAddonId { get; init; }

    /// <summary>
    /// The covered entity's storage usage, when the calling service knows it: a plan with less storage is refused.
    /// </summary>
    public long? StorageUsageBytes { get; init; }
}

public sealed record SubscriptionChangeResult
{
    public required SubscriptionChangeOutcome Outcome { get; init; }

    /// <summary>
    /// Charged now (or, in a preview, to be charged) in minor units of <see cref="CurrencyCode"/>, tax included; zero
    /// when nothing is charged.
    /// </summary>
    public long ChargedMinorUnits { get; init; }

    public string? CurrencyCode { get; init; }

    /// <summary>
    /// When a <see cref="SubscriptionChangeOutcome.Scheduled"/> change takes effect.
    /// </summary>
    public DateTime? EffectiveAt { get; init; }

    public SubscriptionChangeRefusal? Refusal { get; init; }

    /// <summary>
    /// Set with <see cref="SubscriptionChangeRefusal.StorageOverLimit"/>.
    /// </summary>
    public long? StorageUsageBytes { get; init; }

    public long? StorageQuotaBytes { get; init; }
}

public enum SubscriptionChangeOutcome
{
    /// <summary>
    /// The plan is on the new tariff from now.
    /// </summary>
    Applied,

    /// <summary>
    /// The plan switches at the end of the paid period (<see cref="SubscriptionChangeResult.EffectiveAt"/>).
    /// </summary>
    Scheduled,

    /// <summary>
    /// The plan already is what was asked for (a scheduled downgrade, if any, is withdrawn).
    /// </summary>
    Unchanged,

    Refused,
}

public enum SubscriptionChangeRefusal
{
    /// <summary>
    /// The tariff or add-on is not sold to this payer, or not for sale.
    /// </summary>
    ItemNotForSale,

    /// <summary>
    /// The plan is Free or paid period by period: a new plan is bought with a checkout.
    /// </summary>
    NoRenewingPlan,

    /// <summary>
    /// The renewal is cancelled: the customer resumes it first.
    /// </summary>
    RenewalCancelled,

    StorageOverLimit,

    /// <summary>
    /// The provider refused the change, e.g. the card was declined or the subscription is past due.
    /// </summary>
    ProviderRefused,
}

public class SubscriptionChangeService(
    DatabaseContext context,
    IPaymentProviderRegistry providerRegistry,
    IStorageQuotaService storageQuotaService,
    IDateTimeProvider dateTimeProvider,
    ILogger<SubscriptionChangeService> logger) : ISubscriptionChangeService
{
    /// <summary>
    /// An upgrade whose prorated charge is below this many minor units (one dollar) is not charged (decision 12).
    /// </summary>
    public const long FreeUpgradeBelowMinorUnits = 100;

    public Task<SubscriptionChangeResult> ChangeAsync(ChangeSubscriptionRequest request, CancellationToken cancellationToken)
        => RunAsync(request, apply: true, cancellationToken);

    public Task<SubscriptionChangeResult> PreviewAsync(ChangeSubscriptionRequest request, CancellationToken cancellationToken)
        => RunAsync(request, apply: false, cancellationToken);

    public async Task<string?> GetManagementUrlAsync(ServiceId serviceId, Guid paidEntityId, CancellationToken cancellationToken)
    {
        var now = dateTimeProvider.UtcNow;

        // A cancelled renewal is still managed (resumed) until the plan ends.
        var subscription = await context.Subscriptions
            .Where(x => x.ServiceId == serviceId
                && x.PaidEntityId == paidEntityId
                && x.Status == SubscriptionStatus.Active
                && x.Provider != null
                && x.ProviderSubscriptionId != null
                && x.CurrentPeriodFinishesAt > now)
            .Select(x => new { x.Id, x.Provider, x.ProviderSubscriptionId, x.OwnerId })
            .SingleOrDefaultAsync(cancellationToken);

        if (subscription is null)
        {
            logger.LogInformation("Paid entity {PaidEntityId} of service {ServiceId} has no provider plan to manage", paidEntityId, serviceId);
            return null;
        }

        var customerId = await context.PaymentProviderCustomers
            .Where(x => x.Provider == subscription.Provider && x.OwnerId == subscription.OwnerId)
            .Select(x => x.ProviderCustomerId)
            .SingleOrDefaultAsync(cancellationToken);

        if (customerId is null || providerRegistry.Get(subscription.Provider!) is not IPaymentSubscriptionProvider provider)
        {
            logger.LogWarning(
                "Subscription {SubscriptionId} has no {Provider} customer for owner {OwnerId}, no management link",
                subscription.Id,
                subscription.Provider,
                subscription.OwnerId);
            return null;
        }

        var url = await provider.GetManagementUrlAsync(customerId, subscription.ProviderSubscriptionId!, cancellationToken);

        logger.LogInformation("Management link created for subscription {SubscriptionId}", subscription.Id);

        return url;
    }

    private async Task<SubscriptionChangeResult> RunAsync(
        ChangeSubscriptionRequest request,
        bool apply,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        // The same key the fulfilment and the provisioning lock on.
        await context.Database.PgAdvisoryXactLock(request.PaidEntityId.ToString(), cancellationToken);

        var now = dateTimeProvider.UtcNow;

        logger.LogInformation(
            "{Mode} a plan change of paid entity {PaidEntityId} (service {ServiceId}, organization {IsOrganization}) to tariff {TariffId} with storage add-on {StorageAddonId}, storage used {StorageUsageBytes}",
            apply ? "Applying" : "Previewing",
            request.PaidEntityId,
            request.ServiceId,
            request.IsOrganization,
            request.TariffId,
            request.StorageAddonId,
            request.StorageUsageBytes);

        var target = await GetTargetPriceAsync(request, cancellationToken);
        if (target is null)
        {
            return Refuse(SubscriptionChangeRefusal.ItemNotForSale);
        }

        var subscription = await context.Subscriptions
            .Where(x => x.ServiceId == request.ServiceId
                && x.PaidEntityId == request.PaidEntityId
                && x.Status == SubscriptionStatus.Active
                && (x.CurrentPeriodFinishesAt == null || x.CurrentPeriodFinishesAt > now))
            .SingleOrDefaultAsync(cancellationToken);

        if (subscription is not { Provider: not null, ProviderSubscriptionId: not null, CurrentPeriodFinishesAt: not null })
        {
            return Refuse(SubscriptionChangeRefusal.NoRenewingPlan);
        }

        if (!subscription.AutoRenews)
        {
            return Refuse(SubscriptionChangeRefusal.RenewalCancelled);
        }

        if (providerRegistry.Get(subscription.Provider) is not IPaymentSubscriptionProvider provider)
        {
            return Refuse(SubscriptionChangeRefusal.NoRenewingPlan);
        }

        var quotaBytes = await storageQuotaService.GetLaraueBoardsQuotaBytesAsync(
            request.TariffId,
            request.StorageAddonId,
            cancellationToken);

        if (request.StorageUsageBytes is { } usage && quotaBytes is { } quota && usage > quota)
        {
            logger.LogInformation(
                "Plan change of {PaidEntityId} refused: {UsageBytes} bytes used, the plan gives {QuotaBytes}",
                request.PaidEntityId,
                usage,
                quota);

            return Refuse(SubscriptionChangeRefusal.StorageOverLimit) with
            {
                StorageUsageBytes = usage,
                StorageQuotaBytes = quota,
            };
        }

        var current = await GetPriceAsync(subscription.TariffId, subscription.StorageAddonId, cancellationToken);
        var targetItems = ItemIds(request.TariffId, request.StorageAddonId);

        if (subscription.TariffId == request.TariffId && subscription.StorageAddonId == request.StorageAddonId)
        {
            return await KeepCurrentPlanAsync(subscription, provider, targetItems, apply, cancellationToken);
        }

        if (target.Value < current)
        {
            return await ScheduleDowngradeAsync(subscription, provider, request, targetItems, apply, cancellationToken);
        }

        return await UpgradeNowAsync(subscription, provider, request, targetItems, target.Value > current, apply, now, cancellationToken);
    }

    /// <summary>
    /// The plan already is what was asked for. A scheduled downgrade is withdrawn: the provider's items go back to the
    /// current plan with no charge.
    /// </summary>
    private async Task<SubscriptionChangeResult> KeepCurrentPlanAsync(
        Subscription subscription,
        IPaymentSubscriptionProvider provider,
        IReadOnlyList<Guid> items,
        bool apply,
        CancellationToken cancellationToken)
    {
        if (!subscription.HasScheduledChange || !apply)
        {
            return new SubscriptionChangeResult { Outcome = SubscriptionChangeOutcome.Unchanged };
        }

        var result = await provider.ApplyChangeAsync(
            new ProviderPlanChange
            {
                ProviderSubscriptionId = subscription.ProviderSubscriptionId!,
                ItemIds = items,
                ChargeNow = false,
            },
            cancellationToken);

        if (!result.Applied)
        {
            return ProviderRefused(subscription, result);
        }

        ClearSchedule(subscription);
        await context.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Subscription {SubscriptionId}: scheduled downgrade withdrawn, stays on tariff {TariffId} with add-on {StorageAddonId}",
            subscription.Id,
            subscription.TariffId,
            subscription.StorageAddonId);

        return new SubscriptionChangeResult { Outcome = SubscriptionChangeOutcome.Unchanged };
    }

    /// <summary>
    /// The provider charges the cheaper plan from its next renewal; our plan stays as paid until then.
    /// </summary>
    private async Task<SubscriptionChangeResult> ScheduleDowngradeAsync(
        Subscription subscription,
        IPaymentSubscriptionProvider provider,
        ChangeSubscriptionRequest request,
        IReadOnlyList<Guid> items,
        bool apply,
        CancellationToken cancellationToken)
    {
        var scheduled = new SubscriptionChangeResult
        {
            Outcome = SubscriptionChangeOutcome.Scheduled,
            EffectiveAt = subscription.CurrentPeriodFinishesAt,
        };

        if (!apply)
        {
            return scheduled;
        }

        var result = await provider.ApplyChangeAsync(
            new ProviderPlanChange
            {
                ProviderSubscriptionId = subscription.ProviderSubscriptionId!,
                ItemIds = items,
                ChargeNow = false,
            },
            cancellationToken);

        if (!result.Applied)
        {
            return ProviderRefused(subscription, result);
        }

        subscription.HasScheduledChange = true;
        subscription.ScheduledTariffId = request.TariffId;
        subscription.ScheduledStorageAddonId = request.StorageAddonId;
        await context.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Subscription {SubscriptionId}: downgrade to tariff {TariffId} with add-on {StorageAddonId} scheduled for {EffectiveAt}",
            subscription.Id,
            request.TariffId,
            request.StorageAddonId,
            subscription.CurrentPeriodFinishesAt);

        return scheduled;
    }

    /// <summary>
    /// Switches the plan now. A higher price is charged prorated (or not at all under a dollar), and the plan gets the
    /// prorated difference in monthly tokens; the same price is switched with no charge.
    /// </summary>
    private async Task<SubscriptionChangeResult> UpgradeNowAsync(
        Subscription subscription,
        IPaymentSubscriptionProvider provider,
        ChangeSubscriptionRequest request,
        IReadOnlyList<Guid> items,
        bool costsMore,
        bool apply,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var change = new ProviderPlanChange
        {
            ProviderSubscriptionId = subscription.ProviderSubscriptionId!,
            ItemIds = items,
            ChargeNow = true,
        };

        ProviderChargePreview? preview = null;
        if (costsMore)
        {
            preview = await provider.PreviewChangeAsync(change, cancellationToken);
        }

        var charge = preview is { ChargeMinorUnits: >= FreeUpgradeBelowMinorUnits } ? preview.ChargeMinorUnits : 0;
        var outcome = new SubscriptionChangeResult
        {
            Outcome = SubscriptionChangeOutcome.Applied,
            ChargedMinorUnits = charge,
            CurrencyCode = preview?.CurrencyCode,
        };

        if (!apply)
        {
            return outcome;
        }

        var result = await provider.ApplyChangeAsync(change with { ChargeNow = charge > 0 }, cancellationToken);
        if (!result.Applied)
        {
            return ProviderRefused(subscription, result);
        }

        var previousTariffId = subscription.TariffId;
        var previousStorageAddonId = subscription.StorageAddonId;

        subscription.TariffId = request.TariffId;
        subscription.StorageAddonId = request.StorageAddonId;
        ClearSchedule(subscription);

        var grantedTokens = await GrantUpgradeTokensAsync(subscription, previousTariffId, now, cancellationToken);

        await context.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Subscription {SubscriptionId}: switched now from tariff {PreviousTariffId} with add-on {PreviousStorageAddonId} to {TariffId} with {StorageAddonId}, charged {ChargedMinorUnits} {CurrencyCode} (preview {PreviewMinorUnits}), {GrantedTokens} tokens added",
            subscription.Id,
            previousTariffId,
            previousStorageAddonId,
            subscription.TariffId,
            subscription.StorageAddonId,
            charge,
            preview?.CurrencyCode,
            preview?.ChargeMinorUnits,
            grantedTokens);

        return outcome;
    }

    /// <summary>
    /// The difference in monthly tokens between the new and the old tariff, for the rest of the paid month
    /// (decision 5). Nothing for a tariff with fewer tokens.
    /// </summary>
    private async Task<long> GrantUpgradeTokensAsync(
        Subscription subscription,
        Guid previousTariffId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var tokens = await context.Tariffs
            .Where(x => x.Id == subscription.TariffId || x.Id == previousTariffId)
            .Select(x => new { x.Id, x.IncludedTokensCount })
            .ToDictionaryAsync(x => x.Id, x => x.IncludedTokensCount, cancellationToken);

        var monthlyDifference = tokens[subscription.TariffId] - tokens[previousTariffId];
        if (monthlyDifference <= 0)
        {
            return 0;
        }

        var balance = await context.BalanceSubscriptionTokens
            .SingleAsync(x => x.SubscriptionId == subscription.Id, cancellationToken);

        var monthEnd = balance.TokensPeriodEndsAt ?? subscription.CurrentPeriodFinishesAt!.Value;
        var monthStart = monthEnd.AddMonths(-1);
        var remaining = Math.Clamp((monthEnd - now) / (monthEnd - monthStart), 0, 1);
        var granted = (long)Math.Floor(monthlyDifference * remaining);

        if (granted <= 0)
        {
            return 0;
        }

        balance.SubscriptionTokensCount += granted;

        context.TokenTransactions.Add(new TokenTransaction
        {
            Id = Guid.NewGuid(),
            PaidEntityId = subscription.PaidEntityId,
            OwnerId = subscription.OwnerId,
            ServiceId = subscription.ServiceId,
            Status = TokenSpentStatus.Confirmed,
            Reason = TokenTransactionReason.TariffGrant,
            CreatedAt = now,
            FinishedAt = now,
            Delta = granted,
        });

        return granted;
    }

    /// <summary>
    /// The monthly price in USD cents of an active paid tariff (and active add-on of its service) the payer can buy;
    /// null when it cannot be bought.
    /// </summary>
    private async Task<int?> GetTargetPriceAsync(ChangeSubscriptionRequest request, CancellationToken cancellationToken)
    {
        if (!await SaleableTariffs.BelongsToServiceAsync(
                context, request.ServiceId, request.IsOrganization, request.TariffId, cancellationToken))
        {
            return null;
        }

        var tariffPrice = await context.Tariffs
            .Where(x => x.Id == request.TariffId && x.IsActive && !x.IsFree)
            .Select(x => (int?)x.Price)
            .SingleOrDefaultAsync(cancellationToken);

        if (tariffPrice is null)
        {
            return null;
        }

        if (request.StorageAddonId is null)
        {
            return tariffPrice;
        }

        var addonPrice = await context.StorageAddons
            .Where(x => x.Id == request.StorageAddonId && x.ServiceId == request.ServiceId && x.IsActive)
            .Select(x => (int?)x.Price)
            .SingleOrDefaultAsync(cancellationToken);

        return addonPrice is null ? null : tariffPrice + addonPrice;
    }

    private async Task<int> GetPriceAsync(Guid tariffId, Guid? storageAddonId, CancellationToken cancellationToken)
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

        return tariffPrice + addonPrice;
    }

    private static IReadOnlyList<Guid> ItemIds(Guid tariffId, Guid? storageAddonId)
        => storageAddonId is { } addonId ? [tariffId, addonId] : [tariffId];

    private static void ClearSchedule(Subscription subscription)
    {
        subscription.HasScheduledChange = false;
        subscription.ScheduledTariffId = null;
        subscription.ScheduledStorageAddonId = null;
    }

    private SubscriptionChangeResult Refuse(SubscriptionChangeRefusal refusal)
    {
        logger.LogInformation("Plan change refused: {Refusal}", refusal);

        return new SubscriptionChangeResult { Outcome = SubscriptionChangeOutcome.Refused, Refusal = refusal };
    }

    private SubscriptionChangeResult ProviderRefused(Subscription subscription, ProviderPlanChangeResult result)
    {
        logger.LogWarning(
            "{Provider} refused to change subscription {ProviderSubscriptionId} of {SubscriptionId}: {RefusalCode}",
            subscription.Provider,
            subscription.ProviderSubscriptionId,
            subscription.Id,
            result.RefusalCode);

        return new SubscriptionChangeResult
        {
            Outcome = SubscriptionChangeOutcome.Refused,
            Refusal = SubscriptionChangeRefusal.ProviderRefused,
        };
    }
}
