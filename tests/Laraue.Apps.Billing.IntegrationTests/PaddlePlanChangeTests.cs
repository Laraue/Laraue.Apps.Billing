using System.Net;
using Laraue.Apps.Billing.DataAccess;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.IntegrationTests.Infrastructure;
using Laraue.Apps.Billing.Payments.Paddle;
using Laraue.Apps.Billing.Services;
using Laraue.Apps.Billing.Services.Payments;
using Laraue.Core.Exceptions.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Laraue.Apps.Billing.IntegrationTests;

/// <summary>
/// Plan changes of a Paddle plan (BRD-394 decisions 4, 5, 12): upgrades now, downgrades at the end of the period, with
/// the Paddle API faked by the test host.
/// </summary>
public class PaddlePlanChangeTests : BillingIntegrationTest
{
    private static readonly Guid PersonalPlusTariffId = new("e8e4b409-366d-4803-b116-76c1a4a6c8f1");
    private static readonly Guid PersonalFreeTariffId = new("bd5f3457-601d-4ef1-92b2-47353f6b5a8f");
    private static readonly Guid TeamTariffId = new("89111f8d-292b-4f04-8766-b521e19e6964");
    private static readonly Guid BusinessTariffId = new("bb78563f-631c-4f96-afdd-c35ab02b077e");
    private static readonly Guid Addon10GbId = new("5c0d1d0e-8a4f-4f2b-9a3e-1f6b7c2d4e10");

    private const long TeamMonthlyTokens = 750_000;
    private const long BusinessMonthlyTokens = 2_500_000;

    private readonly WebApiTestHost _host;
    private readonly HttpClient _client;

    public PaddlePlanChangeTests(WebApiTestHost host) : base(host)
    {
        _host = host;
        _client = host.CreateClient();
        host.PaddleApi.Reset();
    }

    [Fact]
    public async Task Upgrade_ShouldChargeTheProratedDifferenceAndApplyNow_WhenItCostsAtLeastADollar()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId);
        _host.PaddleApi.PreviewChargeMinorUnits = 100;

        var result = await ChangeAsync(plan, PersonalPlusTariffId, Addon10GbId);

        Assert.Equal(SubscriptionChangeOutcome.Applied, result.Outcome);
        Assert.Equal(100, result.ChargedMinorUnits);
        Assert.Equal("USD", result.CurrencyCode);

        var update = Assert.Single(_host.PaddleApi.Updates);
        Assert.Equal("sub_1", update.SubscriptionId);
        Assert.Equal(PaddleProrationBillingMode.ProratedImmediately, update.Update.ProrationBillingMode);
        Assert.Equal(PaddlePaymentFailureMode.PreventChange, update.Update.OnPaymentFailure);
        Assert.Equal(
            [PaddleWebhook.PlusPriceId, PaddleWebhook.Storage10GbPriceId],
            update.Update.Items.Select(x => x.PriceId));

        var subscription = await ReloadAsync(plan);
        Assert.Equal(PersonalPlusTariffId, subscription.TariffId);
        Assert.Equal(Addon10GbId, subscription.StorageAddonId);
        Assert.False(subscription.HasScheduledChange);
    }

    [Fact]
    public async Task Upgrade_ShouldApplyWithoutCharging_WhenTheProratedDifferenceIsUnderADollar()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId);
        _host.PaddleApi.PreviewChargeMinorUnits = 99;

        var result = await ChangeAsync(plan, PersonalPlusTariffId, Addon10GbId);

        Assert.Equal(SubscriptionChangeOutcome.Applied, result.Outcome);
        Assert.Equal(0, result.ChargedMinorUnits);
        Assert.Equal(PaddleProrationBillingMode.DoNotBill, Assert.Single(_host.PaddleApi.Updates).Update.ProrationBillingMode);
        Assert.Equal(Addon10GbId, (await ReloadAsync(plan)).StorageAddonId);
    }

    [Fact]
    public async Task Upgrade_ShouldAddTheProratedDifferenceInMonthlyTokens_WhenTheNewTariffHasMore()
    {
        var plan = await PurchaseAsync(TeamTariffId, PaddleWebhook.TeamPriceId);

        var result = await ChangeAsync(plan, BusinessTariffId, null, isOrganization: true);

        Assert.Equal(SubscriptionChangeOutcome.Applied, result.Outcome);

        var balance = await Context.BalanceSubscriptionTokens.AsNoTracking().SingleAsync(x => x.SubscriptionId == plan.SubscriptionId);
        // Bought a moment ago: almost the whole month of the difference is added to the Team month's tokens.
        var added = balance.SubscriptionTokensCount - TeamMonthlyTokens;
        Assert.InRange(added, (BusinessMonthlyTokens - TeamMonthlyTokens) * 99 / 100, BusinessMonthlyTokens - TeamMonthlyTokens);

        var grant = await Context.TokenTransactions.AsNoTracking()
            .Where(x => x.PaidEntityId == plan.PaidEntityId)
            .OrderByDescending(x => x.CreatedAt)
            .FirstAsync();
        Assert.Equal(TokenTransactionReason.TariffGrant, grant.Reason);
        Assert.Equal(added, grant.Delta);
        Assert.Equal(BusinessTariffId, (await ReloadAsync(plan)).TariffId);
    }

    [Fact]
    public async Task Upgrade_ShouldChangeNothing_WhenPaddleRefusesTheCharge()
    {
        var plan = await PurchaseAsync(TeamTariffId, PaddleWebhook.TeamPriceId);
        _host.PaddleApi.FailNextUpdateWith = "transaction_payment_method_declined";

        var result = await ChangeAsync(plan, BusinessTariffId, null, isOrganization: true);

        Assert.Equal(SubscriptionChangeOutcome.Refused, result.Outcome);
        Assert.Equal(SubscriptionChangeRefusal.ProviderRefused, result.Refusal);

        Assert.Equal(TeamTariffId, (await ReloadAsync(plan)).TariffId);
        var balance = await Context.BalanceSubscriptionTokens.AsNoTracking().SingleAsync(x => x.SubscriptionId == plan.SubscriptionId);
        Assert.Equal(TeamMonthlyTokens, balance.SubscriptionTokensCount);
    }

    [Fact]
    public async Task Downgrade_ShouldWaitForTheEndOfThePeriod_AndChangePaddleWithoutCharging()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId, Addon10GbId, PaddleWebhook.Storage10GbPriceId);

        var result = await ChangeAsync(plan, PersonalPlusTariffId, null);

        Assert.Equal(SubscriptionChangeOutcome.Scheduled, result.Outcome);
        Assert.Equal(plan.PaidUntil, result.EffectiveAt);

        var update = Assert.Single(_host.PaddleApi.Updates);
        Assert.Equal(PaddleProrationBillingMode.DoNotBill, update.Update.ProrationBillingMode);
        Assert.Equal([PaddleWebhook.PlusPriceId], update.Update.Items.Select(x => x.PriceId));

        var subscription = await ReloadAsync(plan);
        Assert.Equal(Addon10GbId, subscription.StorageAddonId);
        Assert.True(subscription.HasScheduledChange);
        Assert.Equal(PersonalPlusTariffId, subscription.ScheduledTariffId);
        Assert.Null(subscription.ScheduledStorageAddonId);
    }

    [Fact]
    public async Task Renewal_ShouldSwitchToTheScheduledPlan_WhenADowngradeWasScheduled()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId, Addon10GbId, PaddleWebhook.Storage10GbPriceId);
        await ChangeAsync(plan, PersonalPlusTariffId, null);

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.Renewal(
            "evt_renew", "txn_renew", "sub_1", plan.PaidUntil.AddMonths(1), PaddleWebhook.PlusPriceId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var subscription = await ReloadAsync(plan);
        Assert.Null(subscription.StorageAddonId);
        Assert.False(subscription.HasScheduledChange);

        var payment = await Context.Payments.AsNoTracking().SingleAsync(x => x.ProviderPaymentId == "txn_renew");
        Assert.Null(payment.StorageAddonId);
        Assert.Equal(400, payment.AmountMinorUnits);
    }

    [Fact]
    public async Task ChangeToTheCurrentPlan_ShouldWithdrawAScheduledDowngrade_Always()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId, Addon10GbId, PaddleWebhook.Storage10GbPriceId);
        await ChangeAsync(plan, PersonalPlusTariffId, null);

        var result = await ChangeAsync(plan, PersonalPlusTariffId, Addon10GbId);

        Assert.Equal(SubscriptionChangeOutcome.Unchanged, result.Outcome);
        var restore = _host.PaddleApi.Updates[^1];
        Assert.Equal(PaddleProrationBillingMode.DoNotBill, restore.Update.ProrationBillingMode);
        Assert.Equal(
            [PaddleWebhook.PlusPriceId, PaddleWebhook.Storage10GbPriceId],
            restore.Update.Items.Select(x => x.PriceId));
        Assert.False((await ReloadAsync(plan)).HasScheduledChange);
    }

    [Fact]
    public async Task Preview_ShouldTellTheChargeWithoutChangingAnything_Always()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId);
        _host.PaddleApi.PreviewChargeMinorUnits = 150;

        var result = await ChangeAsync(plan, PersonalPlusTariffId, Addon10GbId, preview: true);

        Assert.Equal(SubscriptionChangeOutcome.Applied, result.Outcome);
        Assert.Equal(150, result.ChargedMinorUnits);
        Assert.Empty(_host.PaddleApi.Updates);
        Assert.Null((await ReloadAsync(plan)).StorageAddonId);
    }

    [Fact]
    public async Task Change_ShouldBeRefused_WhenThePlanDoesNotRenewThroughAProvider()
    {
        var userId = Guid.NewGuid();
        await SubscribeToFreeAsync(userId);

        var result = await ChangeAsync(new PlanRef(userId, Guid.Empty, DateTime.UtcNow), PersonalPlusTariffId, null);

        Assert.Equal(SubscriptionChangeRefusal.NoRenewingPlan, result.Refusal);
    }

    [Fact]
    public async Task Change_ShouldBeRefused_WhenTheRenewalIsCancelled()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId);
        await PaddleWebhook.PostAsync(_client, PaddleWebhook.SubscriptionEvent("evt_cancel", "subscription.updated", "sub_1", scheduledAction: "cancel"));

        var result = await ChangeAsync(plan, PersonalPlusTariffId, Addon10GbId);

        Assert.Equal(SubscriptionChangeRefusal.RenewalCancelled, result.Refusal);
        Assert.Empty(_host.PaddleApi.Updates);
    }

    [Fact]
    public async Task Change_ShouldBeRefusedWithUsageAndQuota_WhenThePlanGivesLessStorageThanIsUsed()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId, Addon10GbId, PaddleWebhook.Storage10GbPriceId);
        const long fiveGigabytes = 5L * 1024 * 1024 * 1024;

        var result = await ChangeAsync(plan, PersonalPlusTariffId, null, storageUsageBytes: fiveGigabytes);

        Assert.Equal(SubscriptionChangeRefusal.StorageOverLimit, result.Refusal);
        Assert.Equal(fiveGigabytes, result.StorageUsageBytes);
        Assert.Equal(1024L * 1024 * 1024, result.StorageQuotaBytes);
        Assert.Empty(_host.PaddleApi.Updates);
    }

    [Fact]
    public async Task Change_ShouldBeRefused_WhenTheTariffIsNotSoldToThePayer()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId);

        var result = await ChangeAsync(plan, TeamTariffId, null);

        Assert.Equal(SubscriptionChangeRefusal.ItemNotForSale, result.Refusal);
    }

    [Fact]
    public async Task Checkout_ShouldBeRefused_WhenAPlanAlreadyRenewsByItself()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId);
        using var scope = _host.Services.CreateScope();
        var payments = scope.ServiceProvider.GetRequiredService<ICorePaymentService>();

        await Assert.ThrowsAsync<BadRequestException>(() => payments.CreateAsync(
            new CreatePaymentRequest
            {
                ServiceId = ServiceId.LaraueBoards,
                Kind = PaymentKind.Subscription,
                ItemId = PersonalPlusTariffId,
                PaidEntityId = plan.PaidEntityId,
                IsOrganization = false,
                OwnerId = plan.PaidEntityId,
                CurrencyCode = "USD",
            },
            CancellationToken.None));
    }

    [Fact]
    public async Task UpdateCharge_ShouldBeRecordedOnceAsAPaidPayment_EvenThoughItCarriesTheFirstPaymentsId()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId);
        var body = PaddleWebhook.UpdateCharge("evt_upd", "txn_upd", "sub_1", 100, plan.FirstPaymentId, PaddleWebhook.Storage10GbPriceId);

        Assert.Equal(HttpStatusCode.OK, (await PaddleWebhook.PostAsync(_client, body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PaddleWebhook.PostAsync(_client, body.Replace("evt_upd", "evt_upd_again"))).StatusCode);

        var payment = await Context.Payments.AsNoTracking().SingleAsync(x => x.ProviderPaymentId == "txn_upd");
        Assert.Equal(PaymentStatus.Paid, payment.Status);
        Assert.Equal(100, payment.AmountMinorUnits);
        Assert.Equal(plan.PaidEntityId, payment.PaidEntityId);

        var recorded = await Context.PaymentProviderEvents.AsNoTracking().SingleAsync(x => x.EventId == "evt_upd");
        Assert.Equal(PaymentProviderEventOutcome.Handled, recorded.Outcome);
        Assert.Equal(payment.Id, recorded.PaymentId);
    }

    [Fact]
    public async Task ManagementUrl_ShouldOpenThePaddleSubscriptionOfThePayer_WhenThePlanIsAPaddlePlan()
    {
        var plan = await PurchaseAsync(PersonalPlusTariffId, PaddleWebhook.PlusPriceId);

        var url = await GetManagementUrlAsync(plan.PaidEntityId);

        Assert.Equal("https://portal.example/ctm_1/sub_1", url);
    }

    [Fact]
    public async Task ManagementUrl_ShouldBeNull_WhenThePlanIsNotAProviderPlan()
    {
        var userId = Guid.NewGuid();
        await SubscribeToFreeAsync(userId);

        Assert.Null(await GetManagementUrlAsync(userId));
    }

    private async Task<string?> GetManagementUrlAsync(Guid paidEntityId)
    {
        using var scope = _host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ISubscriptionChangeService>();

        return await service.GetManagementUrlAsync(ServiceId.LaraueBoards, paidEntityId, CancellationToken.None);
    }

    /// <summary>
    /// A plan bought through a Paddle checkout and linked to Paddle subscription <c>sub_1</c>.
    /// </summary>
    private sealed record PlanRef(Guid PaidEntityId, Guid SubscriptionId, DateTime PaidUntil)
    {
        public Guid FirstPaymentId { get; init; }
    }

    private async Task<PlanRef> PurchaseAsync(Guid tariffId, string tariffPriceId, Guid? addonId = null, string? addonPriceId = null)
    {
        var paidEntityId = Guid.NewGuid();
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            ServiceId = ServiceId.LaraueBoards,
            Kind = PaymentKind.Subscription,
            PaidEntityId = paidEntityId,
            OwnerId = paidEntityId,
            TariffId = tariffId,
            StorageAddonId = addonId,
            AmountMinorUnits = 400,
            CurrencyCode = "USD",
            Status = PaymentStatus.Pending,
            Provider = PaddlePaymentProvider.ProviderCode,
            ProviderPaymentId = "txn_checkout",
            CreatedAt = DateTime.UtcNow,
        };
        Context.Payments.Add(payment);
        await Context.SaveChangesAsync();

        string[] prices = addonPriceId is null ? [tariffPriceId] : [tariffPriceId, addonPriceId];
        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.TransactionCompleted(
            "evt_checkout", "txn_checkout", payment.Id, "sub_1", "ctm_1", prices));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == paidEntityId);

        return new PlanRef(paidEntityId, subscription.Id, subscription.CurrentPeriodFinishesAt!.Value)
        {
            FirstPaymentId = payment.Id,
        };
    }

    private async Task SubscribeToFreeAsync(Guid userId)
    {
        var subscriptionId = Guid.NewGuid();
        Context.Subscriptions.Add(new Subscription
        {
            Id = subscriptionId,
            ServiceId = ServiceId.LaraueBoards,
            TariffId = PersonalFreeTariffId,
            OwnerId = userId,
            PaidEntityId = userId,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStartedAt = DateTime.UtcNow,
        });
        Context.BalanceSubscriptionTokens.Add(new BalanceSubscriptionToken { SubscriptionId = subscriptionId });
        await Context.SaveChangesAsync();
    }

    private async Task<SubscriptionChangeResult> ChangeAsync(
        PlanRef plan,
        Guid tariffId,
        Guid? storageAddonId,
        bool isOrganization = false,
        long? storageUsageBytes = null,
        bool preview = false)
    {
        using var scope = _host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        var service = scope.ServiceProvider.GetRequiredService<ISubscriptionChangeService>();

        var request = new ChangeSubscriptionRequest
        {
            ServiceId = ServiceId.LaraueBoards,
            PaidEntityId = plan.PaidEntityId,
            IsOrganization = isOrganization,
            TariffId = tariffId,
            StorageAddonId = storageAddonId,
            StorageUsageBytes = storageUsageBytes,
        };

        return await context.Database.InTransactionAsync(
            () => preview
                ? service.PreviewAsync(request, CancellationToken.None)
                : service.ChangeAsync(request, CancellationToken.None),
            CancellationToken.None);
    }

    private Task<Subscription> ReloadAsync(PlanRef plan)
        => Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == plan.SubscriptionId);
}
