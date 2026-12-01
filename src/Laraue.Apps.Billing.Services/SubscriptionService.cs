using Laraue.Apps.Billing.DataAccess;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.Services.Resources;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.Exceptions.Web;
using Microsoft.EntityFrameworkCore;
// TariffService.cs declares its own `Subscription` DTO record in this same namespace, which
// shadows the DataAccess entity of the same name - alias the entity to keep it unambiguous.
using SubscriptionEntity = Laraue.Apps.Billing.DataAccess.Entities.Subscription;

namespace Laraue.Apps.Billing.Services;

public interface ISubscriptionService
{
    /// <summary>
    /// Returns the caller's active personal subscription on <paramref name="serviceId"/>,
    /// auto-provisioning one on the Free tariff if they don't have one yet - there's no "no
    /// subscription" case left to report, only which tariff they're on.
    /// </summary>
    Task<ActiveSubscription> GetActivePersonalSubscriptionAsync(
        ServiceId serviceId,
        Guid userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Same as <see cref="GetActivePersonalSubscriptionAsync"/>, but for the organization's active
    /// team subscription.
    /// </summary>
    Task<ActiveSubscription> GetActiveOrganizationSubscriptionAsync(
        ServiceId serviceId,
        Guid organizationId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the id of <paramref name="userId"/>'s active personal subscription on
    /// <paramref name="serviceId"/>, auto-provisioning one on the service's Free tariff (and
    /// granting its tokens) if none exists yet. Free is the only tariff this ever provisions -
    /// paid tariffs aren't purchasable, so there's nothing else to create automatically.
    /// </summary>
    Task<Guid> GetOrCreateActivePersonalSubscriptionIdAsync(
        ServiceId serviceId,
        Guid userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Same as <see cref="GetOrCreateActivePersonalSubscriptionIdAsync"/>, but for
    /// <paramref name="organizationId"/>'s team subscription instead of a user's personal one -
    /// provisions the service's Team Free tariff, not Personal.
    /// </summary>
    Task<Guid> GetOrCreateActiveOrganizationSubscriptionIdAsync(
        ServiceId serviceId,
        Guid organizationId,
        CancellationToken cancellationToken);
}

/// <remarks>
/// Every method can provision a Free subscription, so each needs a database transaction started by
/// the caller (the host), which commits it. The service never opens one itself.
/// </remarks>
public class SubscriptionService(
    DatabaseContext context,
    IDateTimeProvider dateTimeProvider,
    IStorageQuotaService storageQuotaService) : ISubscriptionService
{
    /// <summary>
    /// How long the period of a Free plan lasts.
    /// </summary>
    private const int FreePeriodMonths = 1;

    public Task<ActiveSubscription> GetActivePersonalSubscriptionAsync(
        ServiceId serviceId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        return serviceId switch
        {
            ServiceId.LaraueBoards => GetActiveLaraueBoardsPersonalSubscriptionAsync(userId, cancellationToken),
            ServiceId.MarkdownTranslator => GetActiveMarkdownTranslatorPersonalSubscriptionAsync(userId, cancellationToken),
            _ => throw new BadRequestException(
                nameof(serviceId),
                string.Format(Errors.UnknownService, serviceId)),
        };
    }

    public Task<ActiveSubscription> GetActiveOrganizationSubscriptionAsync(
        ServiceId serviceId,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        return serviceId switch
        {
            ServiceId.LaraueBoards => GetActiveLaraueBoardsTeamSubscriptionAsync(organizationId, cancellationToken),
            _ => throw new BadRequestException(
                nameof(serviceId),
                string.Format(Errors.UnknownService, serviceId)),
        };
    }

    public Task<Guid> GetOrCreateActivePersonalSubscriptionIdAsync(
        ServiceId serviceId,
        Guid userId,
        CancellationToken cancellationToken)
        => GetOrCreateActiveSubscriptionIdCoreAsync(serviceId, userId, isOrganization: false, cancellationToken);

    public Task<Guid> GetOrCreateActiveOrganizationSubscriptionIdAsync(
        ServiceId serviceId,
        Guid organizationId,
        CancellationToken cancellationToken)
        => GetOrCreateActiveSubscriptionIdCoreAsync(serviceId, organizationId, isOrganization: true, cancellationToken);

    /// <summary>
    /// Shared by <see cref="GetOrCreateActivePersonalSubscriptionIdAsync"/>/
    /// <see cref="GetOrCreateActiveOrganizationSubscriptionIdAsync"/> - <paramref name="isOrganization"/>
    /// is an internal-only implementation detail for picking which per-service Free tariff to
    /// provision, not part of either public method's signature.
    /// </summary>
    private async Task<Guid> GetOrCreateActiveSubscriptionIdCoreAsync(
        ServiceId serviceId,
        Guid paidEntityId,
        bool isOrganization,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        // Reentrant per session/key - a no-op if the caller (e.g. TokenService) already holds
        // this same lock, so this doesn't double-wait when called from inside its transaction.
        await context.Database.PgAdvisoryXactLock(paidEntityId.ToString(), cancellationToken);

        var now = dateTimeProvider.UtcNow;

        var existingId = await GetActiveSubscriptionsQuery(serviceId, paidEntityId)
            .Select(s => (Guid?)s.Id)
            .SingleOrDefaultAsync(cancellationToken);

        Guid subscriptionId;
        Guid tariffId;
        BalanceSubscriptionToken balance;

        // Whether the plan's monthly allowance has to be granted now: a Free plan gets it when it is
        // provisioned and again whenever its period is renewed.
        bool grantMonthlyAllowance;

        if (existingId is { } id)
        {
            subscriptionId = id;
            var subscription = await context.Subscriptions.SingleAsync(s => s.Id == id, cancellationToken);
            tariffId = subscription.TariffId;
            balance = await context.BalanceSubscriptionTokens
                .SingleAsync(b => b.SubscriptionId == id, cancellationToken);

            var renewed = await RenewFreePeriodIfOverAsync(subscription, now, cancellationToken);

            await ResetPaidTokensIfPeriodOverAsync(subscription, balance, now, cancellationToken);

            // A Free plan provisioned before the allowance existed has never been granted it either.
            grantMonthlyAllowance = renewed || balance.LastMonthlyGrantAt is null;
        }
        else
        {
            tariffId = await GetFreeTariffIdAsync(serviceId, isOrganization, cancellationToken)
                ?? throw new BadRequestException(
                    nameof(serviceId),
                    string.Format(Errors.UnknownService, serviceId));

            subscriptionId = Guid.NewGuid();

            context.Subscriptions.Add(new SubscriptionEntity
            {
                Id = subscriptionId,
                ServiceId = serviceId,
                TariffId = tariffId,
                OwnerId = paidEntityId,
                PaidEntityId = paidEntityId,
                Status = SubscriptionStatus.Active,
                CurrentPeriodStartedAt = now,
                // Free is BillingPeriod.Forever - null instead of a real renewal date, since
                // this is a one-time provision with nothing to renew.
                CurrentPeriodFinishesAt = null,
            });

            // Starts empty: a Free tariff's tokens are its recurring free allowance, granted by
            // the top-ups below (which also write the ledger row), not a one-time grant.
            balance = new BalanceSubscriptionToken
            {
                SubscriptionId = subscriptionId,
                SubscriptionTokensCount = 0,
                FreeTokensCount = 0,
            };
            context.BalanceSubscriptionTokens.Add(balance);

            grantMonthlyAllowance = true;
        }

        await ApplyDailyGrantTopUpIfNeededAsync(serviceId, tariffId, paidEntityId, balance, now, cancellationToken);
        await ApplyMonthlyGrantTopUpIfNeededAsync(
            serviceId, tariffId, paidEntityId, balance, now, grantMonthlyAllowance, cancellationToken);

        await context.SaveChangesAsync(cancellationToken);

        return subscriptionId;
    }

    /// <summary>
    /// Only <see cref="MarkdownTranslatorPersonalTariff.IncludedDailyFreeTokensCount"/> has a
    /// daily allowance today - a no-op for any other tariff shape. Resets (doesn't accumulate)
    /// <see cref="BalanceSubscriptionToken.FreeTokensCount"/> once per UTC day - a daily allowance
    /// doesn't roll over. The ledger delta is the *net* change, not the full daily amount, so the
    /// ledger stays an accurate sum of the balance even though unused tokens from the prior day
    /// are being discarded, not carried forward.
    /// </summary>
    private async Task ApplyDailyGrantTopUpIfNeededAsync(
        ServiceId serviceId,
        Guid tariffId,
        Guid paidEntityId,
        BalanceSubscriptionToken balance,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var dailyAmount = await context.MarkdownTranslatorPersonalTariffs
            .Where(t => t.Id == tariffId)
            .Select(t => (long?)t.IncludedDailyFreeTokensCount)
            .SingleOrDefaultAsync(cancellationToken);

        if (dailyAmount is null or <= 0)
        {
            return;
        }

        var today = DateOnly.FromDateTime(now);
        if (balance.LastDailyGrantAt is { } lastGrant && lastGrant >= today)
        {
            return;
        }

        var delta = dailyAmount.Value - balance.FreeTokensCount;
        balance.FreeTokensCount = dailyAmount.Value;
        balance.LastDailyGrantAt = today;

        context.TokenTransactions.Add(new TokenTransaction
        {
            Id = Guid.NewGuid(),
            PaidEntityId = paidEntityId,
            OwnerId = paidEntityId,
            ServiceId = serviceId,
            Status = TokenSpentStatus.Confirmed,
            Reason = TokenTransactionReason.DailyGrant,
            CreatedAt = now,
            FinishedAt = now,
            Delta = delta,
        });
    }

    /// <summary>
    /// A free (<see cref="Tariff.IsFree"/>, <see cref="BillingPeriod.Forever"/>) tariff never renews,
    /// so its <see cref="Tariff.IncludedTokensCount"/> is a monthly allowance instead: resets
    /// (doesn't accumulate) <see cref="BalanceSubscriptionToken.FreeTokensCount"/> to that amount
    /// when the caller says it is due (<paramref name="grantNow"/>: the plan was just provisioned or
    /// its rolling month was just renewed, see <see cref="RenewFreePeriodIfOverAsync"/>). A no-op when
    /// the amount is zero (a tariff without a monthly allowance, e.g. Markdown Translator's Free
    /// tariff, which keeps its daily allowance in the same <c>FreeTokensCount</c> bucket) and for
    /// paid tariffs. The ledger delta is the *net* change, so the ledger stays an accurate sum of
    /// the balance even though unused tokens from the prior month are discarded.
    /// </summary>
    private async Task ApplyMonthlyGrantTopUpIfNeededAsync(
        ServiceId serviceId,
        Guid tariffId,
        Guid paidEntityId,
        BalanceSubscriptionToken balance,
        DateTime now,
        bool grantNow,
        CancellationToken cancellationToken)
    {
        if (!grantNow)
        {
            return;
        }

        var monthlyAmount = await context.Tariffs
            .Where(t => t.Id == tariffId && t.IsFree && t.BillingPeriod == BillingPeriod.Forever)
            .Select(t => (long?)t.IncludedTokensCount)
            .SingleOrDefaultAsync(cancellationToken);

        if (monthlyAmount is null or <= 0)
        {
            return;
        }

        var delta = monthlyAmount.Value - balance.FreeTokensCount;
        balance.FreeTokensCount = monthlyAmount.Value;
        balance.LastMonthlyGrantAt = DateOnly.FromDateTime(now);

        // Represented purely on the parent row, no SubscriptionTokensSpent/PurchasedTokensSpent
        // child - those tables' Charged* fields are spend-shaped, so reusing them for a grant (an
        // addition, not a deduction) would be backwards.
        context.TokenTransactions.Add(new TokenTransaction
        {
            Id = Guid.NewGuid(),
            PaidEntityId = paidEntityId,
            OwnerId = paidEntityId,
            ServiceId = serviceId,
            Status = TokenSpentStatus.Confirmed,
            Reason = TokenTransactionReason.TariffGrant,
            CreatedAt = now,
            FinishedAt = now,
            Delta = delta,
        });
    }

    /// <summary>
    /// A Free plan lives in rolling months: its period starts when the plan is provisioned and lasts one
    /// month. The first read after the month is over starts a new period from that moment - nothing
    /// runs in between, so the allowance is renewed by the next use, not by a calendar. Returns whether
    /// a new period was started, which is when the plan's allowance has to be granted again. Paid plans
    /// have their own period (the paid one) and are never touched here.
    /// </summary>
    private async Task<bool> RenewFreePeriodIfOverAsync(
        SubscriptionEntity subscription,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (!await IsFreeTariffAsync(subscription.TariffId, cancellationToken)
            || now < subscription.CurrentPeriodStartedAt.AddMonths(FreePeriodMonths))
        {
            return false;
        }

        subscription.CurrentPeriodStartedAt = now;

        return true;
    }

    /// <summary>
    /// A paid plan's tariff tokens belong to a month (<see cref="BalanceSubscriptionToken.TokensPeriodEndsAt"/>). The
    /// first read after that month is over, while the plan is still paid (the active-subscription query already
    /// leaves out a lapsed one), resets <see cref="BalanceSubscriptionToken.SubscriptionTokensCount"/> to the tariff's
    /// monthly amount and moves the boundary past now. Unused tokens do not carry over; the ledger row is the net
    /// change, like the Free allowance's. A plan from before token periods starts counting from its paid end.
    /// </summary>
    private async Task ResetPaidTokensIfPeriodOverAsync(
        SubscriptionEntity subscription,
        BalanceSubscriptionToken balance,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (subscription.CurrentPeriodFinishesAt is not { } paidUntil)
        {
            return;
        }

        if (balance.TokensPeriodEndsAt is null)
        {
            balance.TokensPeriodEndsAt = paidUntil;
            return;
        }

        if (now < balance.TokensPeriodEndsAt)
        {
            return;
        }

        var monthlyAmount = await context.Tariffs
            .Where(t => t.Id == subscription.TariffId)
            .Select(t => t.IncludedTokensCount)
            .SingleAsync(cancellationToken);

        var boundary = balance.TokensPeriodEndsAt.Value;
        while (boundary <= now)
        {
            boundary = boundary.AddMonths(1);
        }

        var delta = monthlyAmount - balance.SubscriptionTokensCount;
        balance.SubscriptionTokensCount = monthlyAmount;
        balance.TokensPeriodEndsAt = boundary;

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
            Delta = delta,
        });
    }

    private Task<bool> IsFreeTariffAsync(Guid tariffId, CancellationToken cancellationToken) =>
        context.Tariffs.AnyAsync(
            t => t.Id == tariffId && t.IsFree && t.BillingPeriod == BillingPeriod.Forever,
            cancellationToken);

    /// <summary>
    /// The period of the subscription, as Boards needs it to count the issues of the plan and to tell the
    /// customer when it resets or ends.
    /// </summary>
    private async Task<T> WithPeriodAsync<T>(T activeSubscription, Guid subscriptionId, CancellationToken cancellationToken)
        where T : ActiveSubscription
    {
        var now = dateTimeProvider.UtcNow;

        var row = await context.Subscriptions
            .Where(s => s.Id == subscriptionId)
            .Select(s => new
            {
                s.CurrentPeriodStartedAt,
                s.CurrentPeriodFinishesAt,
                IsFree = s.Tariff!.IsFree && s.Tariff.BillingPeriod == BillingPeriod.Forever,
                s.AutoRenews,
                s.HasScheduledChange,
                s.ScheduledTariffId,
                s.ScheduledStorageAddonId,
            })
            .SingleAsync(cancellationToken);

        activeSubscription.AutoRenews = row.AutoRenews;

        if (row is { HasScheduledChange: true, ScheduledTariffId: { } scheduledTariffId, CurrentPeriodFinishesAt: { } effectiveAt })
        {
            activeSubscription.ScheduledChange = new ScheduledPlanChange
            {
                TariffId = scheduledTariffId,
                TariffCode = await context.Tariffs
                    .Where(t => t.Id == scheduledTariffId)
                    .Select(t => t.Title)
                    .SingleAsync(cancellationToken),
                StorageAddonId = row.ScheduledStorageAddonId,
                EffectiveAt = effectiveAt,
            };
        }

        if (row.IsFree)
        {
            activeSubscription.LimitPeriodStartedAt = row.CurrentPeriodStartedAt;
            activeSubscription.PeriodEndsAt = row.CurrentPeriodStartedAt.AddMonths(FreePeriodMonths);
            activeSubscription.PeriodResets = true;
        }
        else
        {
            // A paid plan keeps counting its limits per calendar month; its own period is the paid one
            // and ends, it does not reset.
            activeSubscription.LimitPeriodStartedAt = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            activeSubscription.PeriodEndsAt = row.CurrentPeriodFinishesAt;
            activeSubscription.PeriodResets = false;
        }

        return activeSubscription;
    }

    /// <summary>
    /// Resolves the one <see cref="Tariff.IsFree"/> tariff for a service+personal-or-organization
    /// combination, or <see langword="null"/> for a combination that doesn't sell one (e.g.
    /// MarkdownTranslator has no team tariffs at all) - mirrors which combinations
    /// <see cref="GetActivePersonalSubscriptionAsync"/>/<see cref="GetActiveOrganizationSubscriptionAsync"/>
    /// already support.
    /// </summary>
    private Task<Guid?> GetFreeTariffIdAsync(ServiceId serviceId, bool isOrganization, CancellationToken cancellationToken) =>
        (serviceId, isOrganization) switch
        {
            (ServiceId.LaraueBoards, false) => context.LaraueBoardsPersonalTariffs
                .Where(t => t.Tariff!.IsFree)
                .Select(t => (Guid?)t.Id)
                .SingleOrDefaultAsync(cancellationToken),
            (ServiceId.LaraueBoards, true) => context.LaraueBoardsTeamTariffs
                .Where(t => t.Tariff!.IsFree)
                .Select(t => (Guid?)t.Id)
                .SingleOrDefaultAsync(cancellationToken),
            (ServiceId.MarkdownTranslator, false) => context.MarkdownTranslatorPersonalTariffs
                .Where(t => t.Tariff!.IsFree)
                .Select(t => (Guid?)t.Id)
                .SingleOrDefaultAsync(cancellationToken),
            _ => Task.FromResult<Guid?>(null),
        };

    private async Task<ActiveSubscription> GetActiveLaraueBoardsPersonalSubscriptionAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var subscriptionId = await GetOrCreateActivePersonalSubscriptionIdAsync(
            ServiceId.LaraueBoards, userId, cancellationToken);

        var row = await context.Subscriptions
            .Where(s => s.Id == subscriptionId)
            .Join(context.LaraueBoardsPersonalTariffs,
                s => s.TariffId,
                t => t.Tariff!.Id,
                (s, t) => new
                {
                    s.Tariff!.Title,
                    s.Tariff.IncludedTokensCount,
                    t.LimitIssuesPerMonth,
                    t.LimitFreeTeamOrganizationsCount,
                    t.IncludedStorageMegabytes,
                    s.StorageAddonId,
                    AddonStorageMegabytes = (int?)s.StorageAddon!.StorageMegabytes,
                })
            .SingleAsync(cancellationToken);

        return await WithPeriodAsync(
            new LaraueBoardsPersonalActiveSubscription
            {
                Code = row.Title,
                LimitIssuesPerMonth = row.LimitIssuesPerMonth,
                LimitFreeTeamOrganizationsCount = row.LimitFreeTeamOrganizationsCount,
                IncludedTokensCount = row.IncludedTokensCount,
                StorageQuotaBytes = storageQuotaService.GetQuotaBytes(
                    row.IncludedStorageMegabytes,
                    row.AddonStorageMegabytes),
                StorageAddonId = row.StorageAddonId,
            },
            subscriptionId,
            cancellationToken);
    }

    private async Task<ActiveSubscription> GetActiveLaraueBoardsTeamSubscriptionAsync(
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        var subscriptionId = await GetOrCreateActiveOrganizationSubscriptionIdAsync(
            ServiceId.LaraueBoards, organizationId, cancellationToken);

        var row = await context.Subscriptions
            .Where(s => s.Id == subscriptionId)
            .Join(context.LaraueBoardsTeamTariffs,
                s => s.TariffId,
                t => t.Tariff!.Id,
                (s, t) => new
                {
                    s.Tariff!.Title,
                    s.Tariff.IncludedTokensCount,
                    t.LimitIssuesPerMonth,
                    t.IncludedStorageMegabytes,
                    s.StorageAddonId,
                    AddonStorageMegabytes = (int?)s.StorageAddon!.StorageMegabytes,
                })
            .SingleAsync(cancellationToken);

        return await WithPeriodAsync(
            new LaraueBoardsTeamActiveSubscription
            {
                Code = row.Title,
                LimitIssuesPerMonth = row.LimitIssuesPerMonth,
                IncludedTokensCount = row.IncludedTokensCount,
                StorageQuotaBytes = storageQuotaService.GetQuotaBytes(
                    row.IncludedStorageMegabytes,
                    row.AddonStorageMegabytes),
                StorageAddonId = row.StorageAddonId,
            },
            subscriptionId,
            cancellationToken);
    }

    private async Task<ActiveSubscription> GetActiveMarkdownTranslatorPersonalSubscriptionAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var subscriptionId = await GetOrCreateActivePersonalSubscriptionIdAsync(
            ServiceId.MarkdownTranslator, userId, cancellationToken);

        var row = await context.Subscriptions
            .Where(s => s.Id == subscriptionId)
            .Join(context.MarkdownTranslatorPersonalTariffs,
                s => s.TariffId,
                t => t.Tariff!.Id,
                (s, t) => new { s.Tariff!.Title, t.IncludedDailyFreeTokensCount })
            .SingleAsync(cancellationToken);

        return await WithPeriodAsync(
            new MarkdownTranslatorActiveSubscription
            {
                Code = row.Title,
                IncludedDailyFreeTokensCount = row.IncludedDailyFreeTokensCount,
            },
            subscriptionId,
            cancellationToken);
    }

    /// <summary>
    /// A subscription counts as active when it hasn't been cancelled AND its current paid period
    /// hasn't lapsed - <see cref="SubscriptionStatus"/> alone isn't enough, since a renewal job
    /// could fail to flip a lapsed row to <see cref="SubscriptionStatus.Cancelled"/> in time. A
    /// null <see cref="SubscriptionEntity.CurrentPeriodFinishesAt"/> means it never lapses (Free).
    /// </summary>
    private IQueryable<SubscriptionEntity> GetActiveSubscriptionsQuery(ServiceId serviceId, Guid paidEntityId)
    {
        var now = dateTimeProvider.UtcNow;

        return context.Subscriptions
            .Where(s => s.ServiceId == serviceId
                && s.PaidEntityId == paidEntityId
                && s.Status == SubscriptionStatus.Active
                && (s.CurrentPeriodFinishesAt == null || s.CurrentPeriodFinishesAt > now));
    }
}

public abstract record ActiveSubscription
{
    public required string Code { get; set; }

    /// <summary>
    /// The start of the period the plan's limits (e.g. issues per month) are counted in: the rolling month
    /// of a Free plan, the calendar month of a paid one.
    /// </summary>
    public DateTime LimitPeriodStartedAt { get; set; }

    /// <summary>
    /// When the current period of the plan ends: <see cref="PeriodResets"/> says whether the allowance
    /// starts over then (a Free plan) or the plan ends (a paid one). Null when it has no end.
    /// </summary>
    public DateTime? PeriodEndsAt { get; set; }

    public bool PeriodResets { get; set; }

    /// <summary>
    /// Whether the provider charges the next period by itself. False for Free and once the renewal is cancelled.
    /// </summary>
    public bool AutoRenews { get; set; }

    /// <summary>
    /// A downgrade waiting for the end of the paid period; null when none.
    /// </summary>
    public ScheduledPlanChange? ScheduledChange { get; set; }
}

/// <summary>
/// The plan a subscription switches to at <see cref="EffectiveAt"/>, the end of its paid period.
/// </summary>
public sealed record ScheduledPlanChange
{
    public required Guid TariffId { get; init; }

    public required string TariffCode { get; init; }

    public Guid? StorageAddonId { get; init; }

    public required DateTime EffectiveAt { get; init; }
}

public sealed record LaraueBoardsPersonalActiveSubscription : ActiveSubscription
{
    public int? LimitIssuesPerMonth { get; set; }
    public int? LimitFreeTeamOrganizationsCount { get; set; }
    public required long IncludedTokensCount { get; set; }

    /// <summary>
    /// The file storage of the user's personal organization: the tariff's plus the add-on's, in bytes.
    /// </summary>
    public required long StorageQuotaBytes { get; set; }

    public Guid? StorageAddonId { get; set; }
}

public sealed record LaraueBoardsTeamActiveSubscription : ActiveSubscription
{
    public int? LimitIssuesPerMonth { get; set; }
    public required long IncludedTokensCount { get; set; }

    /// <summary>
    /// The organization's file storage: the tariff's plus the add-on's, in bytes.
    /// </summary>
    public required long StorageQuotaBytes { get; set; }

    public Guid? StorageAddonId { get; set; }
}

public sealed record MarkdownTranslatorActiveSubscription : ActiveSubscription
{
    public required long IncludedDailyFreeTokensCount { get; set; }
}
