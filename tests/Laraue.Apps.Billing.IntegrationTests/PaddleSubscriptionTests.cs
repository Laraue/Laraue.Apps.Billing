using System.Net;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.IntegrationTests.Infrastructure;
using Laraue.Apps.Billing.Payments.Paddle;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Billing.IntegrationTests;

/// <summary>
/// Paddle subscriptions through the public notify address: the first purchase links our plan to the Paddle
/// subscription, Paddle's renewals extend it, and subscription events say whether it renews by itself.
/// </summary>
public class PaddleSubscriptionTests : BillingIntegrationTest
{

    private static readonly Guid PersonalPlusTariffId = new("e8e4b409-366d-4803-b116-76c1a4a6c8f1");

    private readonly HttpClient _client;

    public PaddleSubscriptionTests(WebApiTestHost host) : base(host)
    {
        _client = host.CreateClient();
    }

    [Fact]
    public async Task FirstPurchase_ShouldLinkThePlanToThePaddleSubscriptionAndKeepTheCustomer_Always()
    {
        var (payment, subscription) = await PurchaseAsync("sub_1", "ctm_1");

        Assert.Equal(PaddlePaymentProvider.ProviderCode, subscription.Provider);
        Assert.Equal("sub_1", subscription.ProviderSubscriptionId);
        Assert.True(subscription.AutoRenews);

        var customer = await Context.PaymentProviderCustomers.AsNoTracking().SingleAsync();
        Assert.Equal(payment.OwnerId, customer.OwnerId);
        Assert.Equal("ctm_1", customer.ProviderCustomerId);
    }

    [Fact]
    public async Task SubscriptionCreated_ShouldWaitForThePayment_WhenItArrivesFirst()
    {
        var payment = await CreatePendingPaymentAsync("txn_checkout");

        var created = await PaddleWebhook.PostAsync(_client, PaddleWebhook.SubscriptionEvent("evt_sub", "subscription.created", "sub_1", transactionId: "txn_checkout"));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(
            PaymentProviderEventOutcome.NotHandled,
            (await Context.PaymentProviderEvents.AsNoTracking().SingleAsync(x => x.EventId == "evt_sub")).Outcome);

        await PaddleWebhook.PostAsync(_client, PaddleWebhook.TransactionCompleted("evt_txn", "txn_checkout", payment.Id, "sub_1", "ctm_1", PaddleWebhook.PlusPriceId));

        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == payment.PaidEntityId);
        Assert.Equal("sub_1", subscription.ProviderSubscriptionId);
    }

    [Fact]
    public async Task SubscriptionCreated_ShouldLinkThePlan_WhenThePaymentLeftItUnlinked()
    {
        var payment = await CreatePendingPaymentAsync("txn_checkout");
        // A checkout notification without the subscription id pays the plan but cannot link it.
        await PaddleWebhook.PostAsync(_client, PaddleWebhook.TransactionCompleted("evt_txn", "txn_checkout", payment.Id, subscriptionId: null, customerId: null, PaddleWebhook.PlusPriceId));

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.SubscriptionEvent("evt_sub", "subscription.created", "sub_1", transactionId: "txn_checkout"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == payment.PaidEntityId);
        Assert.Equal("sub_1", subscription.ProviderSubscriptionId);
        Assert.True(subscription.AutoRenews);
    }

    [Fact]
    public async Task Renewal_ShouldRecordAPaidPaymentAndExtendThePlan_WhenPaddleChargesTheNextPeriod()
    {
        var (_, subscription) = await PurchaseAsync("sub_1", "ctm_1");
        var nextEnd = subscription.CurrentPeriodFinishesAt!.Value.AddMonths(1);

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.Renewal("evt_renew", "txn_renew", "sub_1", nextEnd, PaddleWebhook.PlusPriceId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var renewed = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == subscription.Id);
        Assert.Equal(nextEnd, renewed.CurrentPeriodFinishesAt!.Value, TimeSpan.FromSeconds(1));

        var payment = await Context.Payments.AsNoTracking().SingleAsync(x => x.ProviderPaymentId == "txn_renew");
        Assert.Equal(PaymentStatus.Paid, payment.Status);
        Assert.Equal(PersonalPlusTariffId, payment.TariffId);
        Assert.Equal(400, payment.AmountMinorUnits);
        Assert.Equal("USD", payment.CurrencyCode);

        var recorded = await Context.PaymentProviderEvents.AsNoTracking().SingleAsync(x => x.EventId == "evt_renew");
        Assert.Equal(PaymentProviderEventOutcome.Handled, recorded.Outcome);
        Assert.Equal(payment.Id, recorded.PaymentId);
    }

    [Fact]
    public async Task Renewal_ShouldBeAppliedOnce_WhenTheSameChargeIsReportedAgain()
    {
        var (_, subscription) = await PurchaseAsync("sub_1", "ctm_1");
        var nextEnd = subscription.CurrentPeriodFinishesAt!.Value.AddMonths(1);

        await PaddleWebhook.PostAsync(_client, PaddleWebhook.Renewal("evt_renew", "txn_renew", "sub_1", nextEnd, PaddleWebhook.PlusPriceId));
        var again = await PaddleWebhook.PostAsync(_client, PaddleWebhook.Renewal("evt_renew_again", "txn_renew", "sub_1", nextEnd, PaddleWebhook.PlusPriceId));

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(1, await Context.Payments.CountAsync(x => x.ProviderPaymentId == "txn_renew"));
    }

    [Fact]
    public async Task Renewal_ShouldBeRecordedAndAcknowledged_WhenTheSubscriptionIsNotOurs()
    {
        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.Renewal("evt_renew", "txn_renew", "sub_unknown", DateTime.UtcNow.AddMonths(1), PaddleWebhook.PlusPriceId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var recorded = await Context.PaymentProviderEvents.AsNoTracking().SingleAsync();
        Assert.Equal(PaymentProviderEventOutcome.NotHandled, recorded.Outcome);
        Assert.False(await Context.Payments.AnyAsync());
    }

    [Fact]
    public async Task Renewal_ShouldBeRefused_WhenItChargedOtherItemsThanThePlan()
    {
        var (_, subscription) = await PurchaseAsync("sub_1", "ctm_1");

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.Renewal(
            "evt_renew", "txn_renew", "sub_1", subscription.CurrentPeriodFinishesAt!.Value.AddMonths(1), PaddleWebhook.TeamPriceId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await Context.Payments.AnyAsync(x => x.ProviderPaymentId == "txn_renew"));
    }

    [Fact]
    public async Task Renewal_ShouldBringALapsedPlanBackAndReplaceItsFreePlan_WhenTheChargeCameLate()
    {
        var (payment, subscription) = await PurchaseAsync("sub_1", "ctm_1");
        var lapsed = await Context.Subscriptions.SingleAsync(x => x.Id == subscription.Id);
        lapsed.CurrentPeriodFinishesAt = DateTime.UtcNow.AddDays(-2);
        var freeId = Guid.NewGuid();
        Context.Subscriptions.Add(new Subscription
        {
            Id = freeId,
            ServiceId = ServiceId.LaraueBoards,
            TariffId = new Guid("bd5f3457-601d-4ef1-92b2-47353f6b5a8f"),
            OwnerId = payment.PaidEntityId,
            PaidEntityId = payment.PaidEntityId,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStartedAt = DateTime.UtcNow.AddDays(-1),
        });
        Context.BalanceSubscriptionTokens.Add(new BalanceSubscriptionToken { SubscriptionId = freeId, FreeTokensCount = 25_000 });
        await Context.SaveChangesAsync();
        var nextEnd = DateTime.UtcNow.AddMonths(1);

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.Renewal("evt_renew", "txn_renew", "sub_1", nextEnd, PaddleWebhook.PlusPriceId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var renewed = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == subscription.Id);
        Assert.Equal(SubscriptionStatus.Active, renewed.Status);
        Assert.Equal(nextEnd, renewed.CurrentPeriodFinishesAt!.Value, TimeSpan.FromSeconds(1));

        var free = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == freeId);
        Assert.Equal(SubscriptionStatus.Cancelled, free.Status);

        var balance = await Context.BalanceSubscriptionTokens.AsNoTracking().SingleAsync(x => x.SubscriptionId == subscription.Id);
        Assert.Equal(25_000, balance.FreeTokensCount);
        Assert.True(balance.TokensPeriodEndsAt <= DateTime.UtcNow, "the next read grants the new period's tokens");
    }

    [Fact]
    public async Task SubscriptionUpdated_ShouldStopAutoRenew_WhenACancellationIsScheduled()
    {
        var (_, subscription) = await PurchaseAsync("sub_1", "ctm_1");

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.SubscriptionEvent("evt_upd", "subscription.updated", "sub_1", scheduledAction: "cancel"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == subscription.Id);
        Assert.False(updated.AutoRenews);
        Assert.Equal(subscription.CurrentPeriodFinishesAt, updated.CurrentPeriodFinishesAt);
    }

    [Fact]
    public async Task SubscriptionCanceled_ShouldStopAutoRenew_Always()
    {
        var (_, subscription) = await PurchaseAsync("sub_1", "ctm_1");

        await PaddleWebhook.PostAsync(_client, PaddleWebhook.SubscriptionEvent("evt_cancel", "subscription.canceled", "sub_1", status: "canceled"));

        Assert.False((await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == subscription.Id)).AutoRenews);
    }

    [Fact]
    public async Task SubscriptionUpdated_ShouldRenewAgain_WhenTheScheduledCancellationIsWithdrawn()
    {
        var (_, subscription) = await PurchaseAsync("sub_1", "ctm_1");
        await PaddleWebhook.PostAsync(_client, PaddleWebhook.SubscriptionEvent("evt_1", "subscription.updated", "sub_1", scheduledAction: "cancel",
            occurredAt: DateTime.UtcNow.AddMinutes(-2)));

        await PaddleWebhook.PostAsync(_client, PaddleWebhook.SubscriptionEvent("evt_2", "subscription.updated", "sub_1", occurredAt: DateTime.UtcNow.AddMinutes(-1)));

        Assert.True((await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == subscription.Id)).AutoRenews);
    }

    [Fact]
    public async Task SubscriptionUpdated_ShouldBeIgnored_WhenItIsOlderThanTheLastApplied()
    {
        var (_, subscription) = await PurchaseAsync("sub_1", "ctm_1");
        await PaddleWebhook.PostAsync(_client, PaddleWebhook.SubscriptionEvent("evt_new", "subscription.updated", "sub_1", scheduledAction: "cancel",
            occurredAt: DateTime.UtcNow.AddMinutes(-1)));

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.SubscriptionEvent("evt_old", "subscription.updated", "sub_1",
            occurredAt: DateTime.UtcNow.AddMinutes(-10)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False((await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.Id == subscription.Id)).AutoRenews);
    }

    private async Task<(Payment Payment, Subscription Subscription)> PurchaseAsync(string subscriptionId, string customerId)
    {
        var payment = await CreatePendingPaymentAsync("txn_checkout");

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.TransactionCompleted(
            "evt_checkout", "txn_checkout", payment.Id, subscriptionId, customerId, PaddleWebhook.PlusPriceId));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == payment.PaidEntityId);

        return (payment, subscription);
    }

    private async Task<Payment> CreatePendingPaymentAsync(string transactionId)
    {
        var userId = Guid.NewGuid();

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            ServiceId = ServiceId.LaraueBoards,
            Kind = PaymentKind.Subscription,
            PaidEntityId = userId,
            OwnerId = userId,
            TariffId = PersonalPlusTariffId,
            AmountMinorUnits = 400,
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
}
