using System.Net;
using Laraue.Apps.Billing.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Laraue.Apps.Billing.IntegrationTests;

/// <summary>
/// The provider-generic addresses of <c>PaymentsController</c>. Paddle's notifications through them are covered by
/// <see cref="PaddleWebhookTests"/> and <see cref="PaddleSubscriptionTests"/>.
/// </summary>
public class PaymentsControllerTests : BillingIntegrationTest
{
    private readonly HttpClient _client;

    public PaymentsControllerTests(WebApiTestHost host) : base(host)
    {
        _client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [Fact]
    public async Task Notify_ShouldReturnBadRequest_WhenProviderIsUnknown()
    {
        var response = await _client.GetAsync("/api/payments/unknown/notify?OutSum=1");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    /// Paddle's checkout returns the customer to the service's own pages, so it never names a payment here: a return
    /// to Billing's addresses goes to the global pages.
    /// </summary>
    [Theory]
    [InlineData("success", "http://localhost:3000/payment/success")]
    [InlineData("fail", "http://localhost:3000/payment/fail")]
    public async Task ReturnPages_ShouldRedirectToConfiguredUrl_Always(string page, string expectedUrl)
    {
        var response = await _client.GetAsync($"/api/payments/paddle/{page}?_ptxn=txn_1");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expectedUrl, response.Headers.Location!.ToString());
    }
}
