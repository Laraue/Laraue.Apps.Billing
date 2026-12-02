using System.Net;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.IntegrationTests.Infrastructure;
using Laraue.Apps.Billing.Payments.Paddle;
using Laraue.Apps.Billing.Services;
using Laraue.Core.DateTime.Services.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Billing.IntegrationTests;

/// <summary>
/// Refunds and chargebacks (BRD-394 decision 13): a full approved refund or a chargeback takes back what the payment
/// bought; anything else is recorded only.
/// </summary>
public class PaddleRefundTests : BillingIntegrationTest
{
    private static readonly Guid PersonalPlusTariffId = new("e8e4b409-366d-4803-b116-76c1a4a6c8f1");
    private static readonly Guid SmallTokenPackId = new("76abd692-c450-4cd6-80e4-b9c012d91610");

    private readonly WebApiTestHost _host;
    private readonly HttpClient _client;

    public PaddleRefundTests(WebApiTestHost host) : base(host)
    {
        _host = host;
        _client = host.CreateClient();
        host.PaddleApi.Reset();
    }

    [Fact]
    public async Task FullApprovedRefund_ShouldEndThePlanTakeItsTokensAndCancelAtPaddle_WhenItRefundsThePlansPayment()
    {
        var plan = await PurchasePlanAsync();

        var response = await PostAdjustmentAsync("evt_refund", "adjustment.updated", "refund", "full", "approved", "txn_checkout");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == plan.SubscriptionId);
        Assert.Equal(SubscriptionStatus.Cancelled, subscription.Status);
        Assert.True(subscription.CurrentPeriodFinishesAt <= DateTime.UtcNow);
        Assert.False(subscription.AutoRenews);

        var balance = await Context.BalanceSubscriptionTokens.AsNoTracking().SingleAsync(x => x.SubscriptionId == plan.SubscriptionId);
        Assert.Equal(0, balance.SubscriptionTokensCount);

        var revoked = await Context.TokenTransactions.AsNoTracking()
            .SingleAsync(x => x.PaidEntityId == plan.PaidEntityId && x.Reason == TokenTransactionReason.Revoked);
        Assert.Equal(-300_000, revoked.Delta);

        Assert.Equal(["sub_1"], _host.PaddleApi.Cancelled);

        var payment = await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == plan.PaymentId);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);

        var recorded = await Context.PaymentProviderEvents.AsNoTracking().SingleAsync(x => x.EventId == "evt_refund");
        Assert.Equal(PaymentProviderEventOutcome.Handled, recorded.Outcome);
        Assert.Equal(plan.PaymentId, recorded.PaymentId);
    }

    [Fact]
    public async Task Refund_ShouldWaitForApproval_WhenItIsCreatedPending()
    {
        var plan = await PurchasePlanAsync();

        await PostAdjustmentAsync("evt_created", "adjustment.created", "refund", "full", "pending_approval", "txn_checkout");

        Assert.Equal(PaymentStatus.Paid, (await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == plan.PaymentId)).Status);
        Assert.Equal(
            PaymentProviderEventOutcome.NotHandled,
            (await Context.PaymentProviderEvents.AsNoTracking().SingleAsync(x => x.EventId == "evt_created")).Outcome);
        Assert.Empty(_host.PaddleApi.Cancelled);

        await PostAdjustmentAsync("evt_updated", "adjustment.updated", "refund", "full", "approved", "txn_checkout");

        Assert.Equal(PaymentStatus.Refunded, (await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == plan.PaymentId)).Status);
    }

    [Theory]
    [InlineData("refund", "partial", "approved")]
    [InlineData("refund", "full", "rejected")]
    [InlineData("credit", "full", "approved")]
    [InlineData("chargeback_reverse", "full", "approved")]
    public async Task Adjustment_ShouldChangeNothing_WhenItIsNotAFullFinalRefundOrAChargeback(string action, string type, string status)
    {
        var plan = await PurchasePlanAsync();

        var response = await PostAdjustmentAsync("evt_adj", "adjustment.updated", action, type, status, "txn_checkout");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(PaymentStatus.Paid, (await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == plan.PaymentId)).Status);
        Assert.Equal(SubscriptionStatus.Active, (await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == plan.SubscriptionId)).Status);
        Assert.Empty(_host.PaddleApi.Cancelled);
    }

    [Theory]
    [InlineData("chargeback")]
    [InlineData("chargeback_warning")]
    public async Task Chargeback_ShouldTakeBackThePlan_Always(string action)
    {
        var plan = await PurchasePlanAsync();

        await PostAdjustmentAsync("evt_cb", "adjustment.created", action, "full", "approved", "txn_checkout");

        Assert.Equal(PaymentStatus.ChargedBack, (await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == plan.PaymentId)).Status);
        Assert.Equal(SubscriptionStatus.Cancelled, (await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == plan.SubscriptionId)).Status);
        Assert.Equal(["sub_1"], _host.PaddleApi.Cancelled);
    }

    [Fact]
    public async Task Refund_ShouldBeAppliedOnce_WhenPaddleReportsItAgain()
    {
        var plan = await PurchasePlanAsync();

        await PostAdjustmentAsync("evt_1", "adjustment.updated", "refund", "full", "approved", "txn_checkout");
        var again = await PostAdjustmentAsync("evt_2", "adjustment.updated", "refund", "full", "approved", "txn_checkout");

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Single(_host.PaddleApi.Cancelled);
        Assert.Equal(1, await Context.TokenTransactions.CountAsync(
            x => x.PaidEntityId == plan.PaidEntityId && x.Reason == TokenTransactionReason.Revoked));
    }

    [Fact]
    public async Task Refund_ShouldRevokeOnceAfterApproval_WhenItRefundsAnUpgradeCharge()
    {
        var plan = await PurchasePlanAsync();
        var charge = PaddleWebhook.UpdateCharge("evt_upgrade", "txn_upgrade", "sub_1", 354, plan.PaymentId, PaddleWebhook.Storage10GbPriceId);
        Assert.Equal(HttpStatusCode.OK, (await PaddleWebhook.PostAsync(_client, charge)).StatusCode);

        var pending = await PostAdjustmentAsync("evt_pending", "adjustment.created", "refund", "full", "pending_approval", "txn_upgrade");
        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
        Assert.Equal(SubscriptionStatus.Active, (await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == plan.SubscriptionId)).Status);
        Assert.Empty(_host.PaddleApi.Cancelled);

        foreach (var eventId in new[] { "evt_approved", "evt_approved_again" })
        {
            var approved = await PostAdjustmentAsync(eventId, "adjustment.updated", "refund", "full", "approved", "txn_upgrade");
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        }

        Assert.Equal(PaymentStatus.Refunded, (await Context.Payments.AsNoTracking().SingleAsync(x => x.ProviderPaymentId == "txn_upgrade")).Status);
        Assert.Equal(PaymentStatus.Paid, (await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == plan.PaymentId)).Status);
        Assert.Equal(SubscriptionStatus.Cancelled, (await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == plan.SubscriptionId)).Status);
        var revoked = await Context.TokenTransactions.AsNoTracking()
            .SingleAsync(x => x.PaidEntityId == plan.PaidEntityId && x.Reason == TokenTransactionReason.Revoked);
        Assert.Equal(-300_000, revoked.Delta);
        Assert.Equal(["sub_1"], _host.PaddleApi.Cancelled);

        var clock = _host.Services.GetRequiredService<IDateTimeProvider>();
        var subscriptions = new SubscriptionService(Context, clock, new StorageQuotaService(Context));
        var current = await InTransaction(() => subscriptions.GetActivePersonalSubscriptionAsync(
            ServiceId.LaraueBoards, plan.PaidEntityId, CancellationToken.None));
        var free = Assert.IsType<LaraueBoardsPersonalActiveSubscription>(current);
        Assert.Equal("Free", free.Code);
        Assert.Equal(25_000, free.IncludedTokensCount);
        Assert.Equal(100L * 1024 * 1024, free.StorageQuotaBytes);
        Assert.Null(free.StorageAddonId);
    }

    [Fact]
    public async Task Refund_ShouldEndThePlan_WhenItRefundsARenewal()
    {
        var plan = await PurchasePlanAsync();
        await PaddleWebhook.PostAsync(_client, PaddleWebhook.Renewal(
            "evt_renew", "txn_renew", "sub_1", plan.PaidUntil.AddMonths(1), PaddleWebhook.PlusPriceId));

        await PostAdjustmentAsync("evt_refund", "adjustment.updated", "refund", "full", "approved", "txn_renew");

        Assert.Equal(PaymentStatus.Refunded, (await Context.Payments.AsNoTracking().SingleAsync(x => x.ProviderPaymentId == "txn_renew")).Status);
        Assert.Equal(PaymentStatus.Paid, (await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == plan.PaymentId)).Status);
        Assert.Equal(SubscriptionStatus.Cancelled, (await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == plan.SubscriptionId)).Status);
    }

    [Fact]
    public async Task Refund_ShouldBeRecordedAndAcknowledged_WhenTheTransactionIsNotOurs()
    {
        var response = await PostAdjustmentAsync("evt_refund", "adjustment.updated", "refund", "full", "approved", "txn_unknown");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(PaymentProviderEventOutcome.NotHandled, (await Context.PaymentProviderEvents.AsNoTracking().SingleAsync()).Outcome);
    }

    [Fact]
    public async Task Refund_ShouldTakeBackOnlyTheTokensLeftInThePack_WhenItRefundsATokenPack()
    {
        var userId = Guid.NewGuid();
        var payment = await CreatePendingPaymentAsync(userId, PaymentKind.TokenPack, "txn_pack");
        await PaddleWebhook.PostAsync(_client, PaddleWebhook.TransactionCompleted(
            "evt_pack", "txn_pack", payment.Id, null, "ctm_1", PaddleWebhook.SmallPackPriceId));

        var pack = await Context.PurchasedTokenPacks.SingleAsync(x => x.PaidEntityId == userId);
        Assert.Equal(payment.Id, pack.PaymentId);
        await SpendFromPackAsync(userId, pack.Id, 30_000);

        await PostAdjustmentAsync("evt_refund", "adjustment.updated", "refund", "full", "approved", "txn_pack");

        var balance = await Context.BalancePurchasedTokens.AsNoTracking().SingleAsync(x => x.PaidEntityId == userId);
        Assert.Equal(0, balance.Balance);
        Assert.True((await Context.PurchasedTokenPacks.AsNoTracking().SingleAsync(x => x.Id == pack.Id)).ExpiredAt <= DateTime.UtcNow);

        var revoked = await Context.TokenTransactions.AsNoTracking()
            .SingleAsync(x => x.PaidEntityId == userId && x.Reason == TokenTransactionReason.Revoked);
        Assert.Equal(-70_000, revoked.Delta);
        Assert.Equal(PaymentStatus.Refunded, (await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == payment.Id)).Status);
        Assert.Empty(_host.PaddleApi.Cancelled);
    }

    private sealed record PlanRef(Guid PaidEntityId, Guid PaymentId, Guid SubscriptionId, DateTime PaidUntil);

    private Task<HttpResponseMessage> PostAdjustmentAsync(
        string eventId,
        string eventType,
        string action,
        string type,
        string status,
        string transactionId)
        => PaddleWebhook.PostAsync(
            _client,
            PaddleWebhook.Adjustment(eventId, eventType, action, type, status, transactionId, "sub_1"));

    private async Task<PlanRef> PurchasePlanAsync()
    {
        var userId = Guid.NewGuid();
        var payment = await CreatePendingPaymentAsync(userId, PaymentKind.Subscription, "txn_checkout");

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.TransactionCompleted(
            "evt_checkout", "txn_checkout", payment.Id, "sub_1", "ctm_1", PaddleWebhook.PlusPriceId));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == userId);

        return new PlanRef(userId, payment.Id, subscription.Id, subscription.CurrentPeriodFinishesAt!.Value);
    }

    private async Task<Payment> CreatePendingPaymentAsync(Guid userId, PaymentKind kind, string transactionId)
    {
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            ServiceId = ServiceId.LaraueBoards,
            Kind = kind,
            PaidEntityId = userId,
            OwnerId = userId,
            TariffId = kind == PaymentKind.Subscription ? PersonalPlusTariffId : null,
            TokenPackId = kind == PaymentKind.TokenPack ? SmallTokenPackId : null,
            AmountMinorUnits = kind == PaymentKind.Subscription ? 400 : 300,
            CurrencyCode = "USD",
            Status = PaymentStatus.Pending,
            Provider = PaddlePaymentProvider.ProviderCode,
            ProviderPaymentId = transactionId,
            CreatedAt = DateTime.UtcNow,
        };

        Context.Payments.Add(payment);
        await Context.SaveChangesAsync();

        return payment;
    }

    /// <summary>
    /// Records a confirmed spend drawn from the pack, the way <c>TokenService</c> does.
    /// </summary>
    private async Task SpendFromPackAsync(Guid userId, Guid purchasedTokenPackId, long tokens)
    {
        var transactionId = Guid.NewGuid();
        Context.TokenTransactions.Add(new TokenTransaction
        {
            Id = transactionId,
            PaidEntityId = userId,
            OwnerId = userId,
            ServiceId = ServiceId.LaraueBoards,
            Status = TokenSpentStatus.Confirmed,
            Reason = TokenTransactionReason.Spend,
            CreatedAt = DateTime.UtcNow,
            FinishedAt = DateTime.UtcNow,
            Delta = -tokens,
        });
        Context.TokenTransactionPurchasedTokenPacks.Add(new TokenTransactionPurchasedTokenPack
        {
            TokenTransactionId = transactionId,
            PurchasedTokenPackId = purchasedTokenPackId,
            ChargedAmount = tokens,
            BalanceAfter = 100_000 - tokens,
        });

        var balance = await Context.BalancePurchasedTokens.SingleAsync(x => x.PaidEntityId == userId);
        balance.Balance -= tokens;

        await Context.SaveChangesAsync();
    }
}
