using System.Net;
using System.Text;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.IntegrationTests.Infrastructure;
using Laraue.Apps.Billing.Payments.Paddle;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Billing.IntegrationTests;

/// <summary>
/// Paddle webhooks through the public notify address, signed with the test host's secret
/// (<c>Payments:Paddle:WebhookSecret</c> in the tests' appsettings.json).
/// </summary>
public class PaddleWebhookTests : BillingIntegrationTest
{

    private static readonly Guid PersonalPlusTariffId = new("e8e4b409-366d-4803-b116-76c1a4a6c8f1");

    private readonly HttpClient _client;

    public PaddleWebhookTests(WebApiTestHost host) : base(host)
    {
        _client = host.CreateClient();
    }

    [Fact]
    public async Task Notify_ShouldFulfilOurPayment_WhenItsTransactionIsCompleted()
    {
        var payment = await CreatePendingPaymentAsync();

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.TransactionCompleted("evt_1", "txn_1", payment.Id, "sub_1", "ctm_1", PaddleWebhook.PlusPriceId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var paid = await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == payment.Id);
        Assert.Equal(PaymentStatus.Paid, paid.Status);
        Assert.Equal("txn_1", paid.ProviderPaymentId);

        var subscription = await Context.Subscriptions.AsNoTracking().SingleAsync(x => x.PaidEntityId == payment.PaidEntityId);
        Assert.Equal(PersonalPlusTariffId, subscription.TariffId);

        var recorded = await Context.PaymentProviderEvents.AsNoTracking().SingleAsync();
        Assert.Equal(PaddlePaymentProvider.ProviderCode, recorded.Provider);
        Assert.Equal("evt_1", recorded.EventId);
        Assert.Equal("transaction.completed", recorded.EventType);
        Assert.Equal(PaymentProviderEventOutcome.Handled, recorded.Outcome);
        Assert.Equal(payment.Id, recorded.PaymentId);
    }

    [Fact]
    public async Task Notify_ShouldApplyAnEventOnce_WhenPaddleDeliversItTwice()
    {
        var payment = await CreatePendingPaymentAsync();
        var body = PaddleWebhook.TransactionCompleted("evt_1", "txn_1", payment.Id, "sub_1", "ctm_1", PaddleWebhook.PlusPriceId);

        Assert.Equal(HttpStatusCode.OK, (await PaddleWebhook.PostAsync(_client, body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PaddleWebhook.PostAsync(_client, body)).StatusCode);

        Assert.Equal(1, await Context.PaymentProviderEvents.CountAsync());
        Assert.Equal(1, await Context.Subscriptions.CountAsync(x => x.PaidEntityId == payment.PaidEntityId));
        Assert.Equal(1, await Context.TokenTransactions.CountAsync(x => x.PaidEntityId == payment.PaidEntityId));
    }

    [Fact]
    public async Task Notify_ShouldRecordAndAcknowledge_WhenBillingDoesNotActOnTheEventType()
    {
        var payment = await CreatePendingPaymentAsync();

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.Event("evt_2", "customer.created", DateTime.UtcNow, new { id = "ctm_1" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var recorded = await Context.PaymentProviderEvents.AsNoTracking().SingleAsync();
        Assert.Equal("customer.created", recorded.EventType);
        Assert.Equal(PaymentProviderEventOutcome.NotHandled, recorded.Outcome);
        Assert.Null(recorded.PaymentId);

        var untouched = await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == payment.Id);
        Assert.Equal(PaymentStatus.Pending, untouched.Status);
    }

    [Fact]
    public async Task Notify_ShouldRecordAndAcknowledge_WhenACompletedTransactionIsNotOurCheckout()
    {
        var body = PaddleWebhook.Event("evt_3", "transaction.completed", DateTime.UtcNow, new
        {
            id = "txn_renewal",
            subscription_id = "sub_1",
            currency_code = "USD",
            custom_data = (object?)null,
            items = new[] { new { price_id = PaddleWebhook.PlusPriceId, quantity = 1 } },
        });

        var response = await PaddleWebhook.PostAsync(_client, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var recorded = await Context.PaymentProviderEvents.AsNoTracking().SingleAsync();
        Assert.Equal(PaymentProviderEventOutcome.NotHandled, recorded.Outcome);
    }

    [Fact]
    public async Task Notify_ShouldRefuseAndRecordNothing_WhenTheSignatureIsWrong()
    {
        var payment = await CreatePendingPaymentAsync();

        var response = await PaddleWebhook.PostAsync(
            _client,
            PaddleWebhook.TransactionCompleted("evt_1", "txn_1", payment.Id, "sub_1", "ctm_1", PaddleWebhook.PlusPriceId),
            secret: "not_our_secret");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await Context.PaymentProviderEvents.AnyAsync());

        var untouched = await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == payment.Id);
        Assert.Equal(PaymentStatus.Pending, untouched.Status);
    }

    [Fact]
    public async Task Notify_ShouldRefuse_WhenTheSignatureIsTooOld()
    {
        var payment = await CreatePendingPaymentAsync();

        var response = await PaddleWebhook.PostAsync(
            _client,
            PaddleWebhook.TransactionCompleted("evt_1", "txn_1", payment.Id, "sub_1", "ctm_1", PaddleWebhook.PlusPriceId),
            signedAt: DateTime.UtcNow.AddMinutes(-5));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await Context.PaymentProviderEvents.AnyAsync());
    }

    [Fact]
    public async Task Notify_ShouldRefuse_WhenTheSignatureHeaderIsMissing()
    {
        var payment = await CreatePendingPaymentAsync();
        var content = new StringContent(
            PaddleWebhook.TransactionCompleted("evt_1", "txn_1", payment.Id, "sub_1", "ctm_1", PaddleWebhook.PlusPriceId),
            Encoding.UTF8,
            "application/json");

        var response = await _client.PostAsync(PaddleWebhook.NotifyUrl, content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Notify_ShouldNotFulfil_WhenTheTransactionWasForOtherItems()
    {
        var payment = await CreatePendingPaymentAsync();

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.TransactionCompleted("evt_1", "txn_1", payment.Id, "sub_1", "ctm_1", PaddleWebhook.TeamPriceId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await Context.PaymentProviderEvents.AnyAsync());

        var untouched = await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == payment.Id);
        Assert.Equal(PaymentStatus.Pending, untouched.Status);
        Assert.False(await Context.Subscriptions.AnyAsync(x => x.PaidEntityId == payment.PaidEntityId));
    }

    [Fact]
    public async Task Notify_ShouldNotFulfil_WhenTheTransactionHasAPriceWeDoNotSell()
    {
        var payment = await CreatePendingPaymentAsync();

        var response = await PaddleWebhook.PostAsync(_client, PaddleWebhook.TransactionCompleted(
            "evt_1",
            "txn_1",
            payment.Id,
            "sub_1",
            "ctm_1",
            PaddleWebhook.PlusPriceId,
            "pri_unknown0000000000000000000"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var untouched = await Context.Payments.AsNoTracking().SingleAsync(x => x.Id == payment.Id);
        Assert.Equal(PaymentStatus.Pending, untouched.Status);
    }

    private async Task<Payment> CreatePendingPaymentAsync()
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
            CreatedAt = DateTime.UtcNow,
        };

        Context.Payments.Add(payment);
        await Context.SaveChangesAsync();

        return payment;
    }
}
