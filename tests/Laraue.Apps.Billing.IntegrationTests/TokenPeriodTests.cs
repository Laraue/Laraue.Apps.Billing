using Laraue.Apps.Billing.DataAccess.Data;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.IntegrationTests.Infrastructure;
using Laraue.Apps.Billing.Services;
using Laraue.Apps.Billing.Services.Payments;
using Laraue.Core.DateTime.Services.Impl;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Laraue.Apps.Billing.IntegrationTests;

/// <summary>
/// A paid plan's tariff tokens belong to a month: paying again extends the plan, and the next month's tokens replace
/// the unused ones when that month starts (BRD-394, decision 3).
/// </summary>
public class TokenPeriodTests : BillingIntegrationTest
{
    private static readonly Guid PlusTariffId = LaraueBoardsTariffsData.PersonalTariffs[1].Tariff.Id;
    private const long PlusMonthlyTokens = 300_000;

    private readonly IPaymentFulfillment _fulfillment;
    private readonly ITokenService _tokenService;

    public TokenPeriodTests(WebApiTestHost host) : base(host)
    {
        var dateTimeProvider = new DateTimeProvider();
        _fulfillment = new PaymentFulfillmentService(Context, dateTimeProvider, NullLogger<PaymentFulfillmentService>.Instance);
        _tokenService = new TokenService(
            Context,
            new SubscriptionService(Context, dateTimeProvider, new StorageQuotaService(Context)),
            dateTimeProvider,
            Metrics);
    }

    [Fact]
    public async Task Fulfil_ShouldGrantTheMonthsTokensAndStartTheirPeriod_WhenThePlanIsNew()
    {
        var userId = Guid.NewGuid();

        await PayForPlusAsync(userId);

        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == userId);
        var balance = await Context.BalanceSubscriptionTokens.AsNoTracking().SingleAsync(x => x.SubscriptionId == subscription.Id);
        Assert.Equal(PlusMonthlyTokens, balance.SubscriptionTokensCount);
        Assert.Equal(subscription.CurrentPeriodFinishesAt, balance.TokensPeriodEndsAt);
    }

    [Fact]
    public async Task Fulfil_ShouldExtendThePlanWithoutAddingTokens_WhenTheSamePlanIsPaidAgain()
    {
        var userId = Guid.NewGuid();
        await PayForPlusAsync(userId);
        var firstEnd = (await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == userId))
            .CurrentPeriodFinishesAt;

        await PayForPlusAsync(userId);

        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == userId);
        var balance = await Context.BalanceSubscriptionTokens.AsNoTracking().SingleAsync(x => x.SubscriptionId == subscription.Id);
        Assert.Equal(firstEnd!.Value.AddMonths(1), subscription.CurrentPeriodFinishesAt);
        Assert.Equal(PlusMonthlyTokens, balance.SubscriptionTokensCount);
        Assert.Equal(firstEnd, balance.TokensPeriodEndsAt);
        Assert.Equal(1, await Context.TokenTransactions.CountAsync(x => x.PaidEntityId == userId));
    }

    [Fact]
    public async Task ReadBalance_ShouldResetUnusedTokensToTheMonthlyAmount_WhenTheirMonthIsOver()
    {
        var userId = Guid.NewGuid();
        await PayForPlusAsync(userId);
        await PayForPlusAsync(userId);
        var balanceRow = await Context.BalanceSubscriptionTokens.SingleAsync();
        balanceRow.SubscriptionTokensCount = 1_000;
        balanceRow.TokensPeriodEndsAt = DateTime.UtcNow.AddHours(-1);
        await Context.SaveChangesAsync();

        var balance = await InTransaction(() => _tokenService.GetPersonalTokenBalanceAsync(
            ServiceId.LaraueBoards, userId, CancellationToken.None));

        Assert.Equal(PlusMonthlyTokens, balance.SubscriptionTokensCount);

        var reloaded = await Context.BalanceSubscriptionTokens.AsNoTracking().SingleAsync();
        Assert.True(reloaded.TokensPeriodEndsAt > DateTime.UtcNow);

        var grant = await Context.TokenTransactions.AsNoTracking()
            .Where(x => x.PaidEntityId == userId)
            .OrderByDescending(x => x.CreatedAt)
            .FirstAsync();
        Assert.Equal(TokenTransactionReason.TariffGrant, grant.Reason);
        Assert.Equal(PlusMonthlyTokens - 1_000, grant.Delta);
    }

    [Fact]
    public async Task ReadBalance_ShouldKeepTheTokens_WhenTheirMonthIsNotOver()
    {
        var userId = Guid.NewGuid();
        await PayForPlusAsync(userId);
        var balanceRow = await Context.BalanceSubscriptionTokens.SingleAsync();
        balanceRow.SubscriptionTokensCount = 1_000;
        await Context.SaveChangesAsync();

        var balance = await InTransaction(() => _tokenService.GetPersonalTokenBalanceAsync(
            ServiceId.LaraueBoards, userId, CancellationToken.None));

        Assert.Equal(1_000, balance.SubscriptionTokensCount);
    }

    [Fact]
    public async Task ReadBalance_ShouldStartCountingFromThePaidEnd_WhenThePlanPredatesTokenPeriods()
    {
        var userId = Guid.NewGuid();
        await PayForPlusAsync(userId);
        var balanceRow = await Context.BalanceSubscriptionTokens.SingleAsync();
        balanceRow.SubscriptionTokensCount = 900_000;
        balanceRow.TokensPeriodEndsAt = null;
        await Context.SaveChangesAsync();

        var balance = await InTransaction(() => _tokenService.GetPersonalTokenBalanceAsync(
            ServiceId.LaraueBoards, userId, CancellationToken.None));

        Assert.Equal(900_000, balance.SubscriptionTokensCount);

        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == userId);
        var reloaded = await Context.BalanceSubscriptionTokens.AsNoTracking().SingleAsync();
        Assert.Equal(subscription.CurrentPeriodFinishesAt, reloaded.TokensPeriodEndsAt);
    }

    private Task PayForPlusAsync(Guid userId)
    {
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            ServiceId = ServiceId.LaraueBoards,
            Kind = PaymentKind.Subscription,
            PaidEntityId = userId,
            OwnerId = userId,
            TariffId = PlusTariffId,
            AmountMinorUnits = 400,
            CurrencyCode = "USD",
            Status = PaymentStatus.Pending,
            Provider = "robokassa",
            CreatedAt = DateTime.UtcNow,
        };

        return InTransaction(async () =>
        {
            await _fulfillment.FulfillAsync(payment, CancellationToken.None);
            await Context.SaveChangesAsync();
        });
    }
}
