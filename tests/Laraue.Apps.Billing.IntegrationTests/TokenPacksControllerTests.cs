using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.IntegrationTests.Infrastructure;
using Laraue.Apps.Billing.WebApiHost.Controllers;
using Laraue.Apps.Billing.WebApiServices;
using Laraue.Core.Exceptions.Web;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Billing.IntegrationTests;

public class TokenPacksControllerTests(WebApiTestHost host) : BillingIntegrationTest(host)
{
    private static readonly Guid SmallPackId = new("76abd692-c450-4cd6-80e4-b9c012d91610");

    [Theory]
    [InlineData("USD")]
    [InlineData("usd")]
    [InlineData(null)]
    public async Task GetTokenPacks_ShouldReturnActivePacksCheapestFirst_InThePaymentCurrency(string? currencyCode)
    {
        var response = await Controller(currencyCode);

        Assert.Equal(["small", "medium", "large"], response!.TokenPacks.Select(x => x.Code));
        Assert.All(response.TokenPacks, x => Assert.Equal("USD", x.CurrencyCode));
        Assert.Equal(response.TokenPacks.OrderBy(x => x.Price), response.TokenPacks);
    }

    [Fact]
    public async Task GetTokenPacks_ShouldPriceAPackLikeTheCheckoutDoes_Always()
    {
        var response = await Controller("USD");

        // The amount a checkout charges.
        var small = Assert.Single(response!.TokenPacks, x => x.Id == SmallPackId);
        Assert.Equal(3, small.Price);
        Assert.Equal("3$", small.FormattedPrice);
        Assert.Equal(100_000, small.TokensCount);
        Assert.Equal(6, small.ExpirationDuration);
        Assert.Equal(BillingPeriod.Month, small.ExpirationPeriod);
    }

    [Fact]
    public async Task GetTokenPacks_ShouldNotReturnAnInactivePack_Always()
    {
        await Context.TokenPacks.Where(x => x.Id == SmallPackId).ExecuteUpdateAsync(
            x => x.SetProperty(p => p.IsActive, false));

        try
        {
            var response = await Controller("USD");

            Assert.DoesNotContain(response!.TokenPacks, x => x.Id == SmallPackId);
        }
        finally
        {
            await Context.TokenPacks.Where(x => x.Id == SmallPackId).ExecuteUpdateAsync(
                x => x.SetProperty(p => p.IsActive, true));
        }
    }

    [Theory]
    [InlineData("EUR")]
    [InlineData("XXX")]
    public async Task GetTokenPacks_ShouldThrowBadRequestException_WhenProviderCannotChargeTheCurrency(string currencyCode)
    {
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => Controller(currencyCode));

        Assert.IsType<BadRequestException>(exception.InnerException);
    }

    private Task<GetTokenPacksResponse?> Controller(string? currencyCode) => host.Controller<TokenPacksController>()
        .Execute(c => c.GetTokenPacks(
            new GetTokenPacksRequest { CurrencyCode = currencyCode },
            CancellationToken.None));
}
