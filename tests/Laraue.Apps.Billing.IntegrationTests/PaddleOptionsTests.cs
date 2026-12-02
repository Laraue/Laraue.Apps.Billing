using System.ComponentModel.DataAnnotations;
using Laraue.Apps.Billing.Payments.Paddle;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Laraue.Apps.Billing.IntegrationTests;

public class PaddleOptionsTests
{
    private const string SandboxApiKey = "pdl_sdbx_apikey_01abc";
    private const string LiveApiKey = "pdl_live_apikey_01abc";
    private const string ValidPriceId = "pri_01hv8m0mnx3sj85e7gxc6kga03";

    private static PaddleOptions CreateOptions(
        PaddleEnvironment? environment = PaddleEnvironment.Sandbox,
        string? apiKey = SandboxApiKey,
        string[]? currencies = null,
        Dictionary<string, string>? prices = null)
    {
        return new PaddleOptions
        {
            Environment = environment,
            ApiKey = apiKey,
            ClientToken = "test_client_token",
            WebhookSecret = "pdl_ntfset_secret",
            Currencies = currencies ?? ["USD"],
            Prices = prices ?? new Dictionary<string, string> { [Guid.NewGuid().ToString()] = ValidPriceId },
        };
    }

    private static List<ValidationResult> Validate(PaddleOptions options)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);

        return results;
    }

    [Fact]
    public void Validate_ShouldAccept_WhenEverythingIsSet()
    {
        Assert.Empty(Validate(CreateOptions()));
        Assert.Empty(Validate(CreateOptions(currencies: ["usd"])));
        Assert.Empty(Validate(CreateOptions(PaddleEnvironment.Live, LiveApiKey)));
    }

    [Theory]
    [InlineData(nameof(PaddleOptions.ApiKey))]
    [InlineData(nameof(PaddleOptions.ClientToken))]
    [InlineData(nameof(PaddleOptions.WebhookSecret))]
    public void Validate_ShouldRefuse_WhenASecretIsMissing(string propertyName)
    {
        var options = CreateOptions();
        typeof(PaddleOptions).GetProperty(propertyName)!.SetValue(options, null);

        Assert.Contains(Validate(options), x => x.MemberNames.Contains(propertyName));
    }

    [Fact]
    public void Validate_ShouldRefuse_WhenTheEnvironmentIsMissing()
    {
        Assert.Contains(
            Validate(CreateOptions(environment: null)),
            x => x.MemberNames.Contains(nameof(PaddleOptions.Environment)));
    }

    [Theory]
    [InlineData(PaddleEnvironment.Sandbox, LiveApiKey)]
    [InlineData(PaddleEnvironment.Live, SandboxApiKey)]
    public void Validate_ShouldRefuse_WhenTheApiKeyIsOfTheOtherEnvironment(PaddleEnvironment environment, string apiKey)
    {
        Assert.Contains(
            Validate(CreateOptions(environment, apiKey)),
            x => x.MemberNames.Contains(nameof(PaddleOptions.ApiKey)));
    }

    [Theory]
    [InlineData("RUB")]
    [InlineData("USD", "EUR")]
    public void Validate_ShouldRefuse_WhenACurrencyIsNotUsd(params string[] currencies)
    {
        Assert.Contains(
            Validate(CreateOptions(currencies: currencies)),
            x => x.MemberNames.Contains(nameof(PaddleOptions.Currencies)));
    }

    [Fact]
    public void Validate_ShouldRefuse_WhenNoCurrencyIsSet()
    {
        Assert.NotEmpty(Validate(CreateOptions(currencies: [])));
    }

    [Theory]
    [InlineData("")]
    [InlineData("pro_01hv8m0mnx3sj85e7gxc6kga03")]
    [InlineData("pri_short")]
    [InlineData("pri_01HV8M0MNX3SJ85E7GXC6KGA03")]
    public void Validate_ShouldRefuse_WhenAPriceIdIsMalformed(string priceId)
    {
        var prices = new Dictionary<string, string> { [Guid.NewGuid().ToString()] = priceId };

        Assert.Contains(
            Validate(CreateOptions(prices: prices)),
            x => x.MemberNames.Contains(nameof(PaddleOptions.Prices)));
    }

    [Fact]
    public void Validate_ShouldRefuse_WhenAnItemIdIsNotAGuid()
    {
        var prices = new Dictionary<string, string> { ["plus"] = ValidPriceId };

        Assert.Contains(
            Validate(CreateOptions(prices: prices)),
            x => x.MemberNames.Contains(nameof(PaddleOptions.Prices)));
    }

    [Fact]
    public void Validate_ShouldRefuse_WhenTwoItemsShareAPriceId()
    {
        var prices = new Dictionary<string, string>
        {
            [Guid.NewGuid().ToString()] = ValidPriceId,
            [Guid.NewGuid().ToString()] = ValidPriceId,
        };

        Assert.Contains(
            Validate(CreateOptions(prices: prices)),
            x => x.MemberNames.Contains(nameof(PaddleOptions.Prices)));
    }

    [Theory]
    [InlineData(PaddleEnvironment.Sandbox, SandboxApiKey, true)]
    [InlineData(PaddleEnvironment.Live, LiveApiKey, false)]
    public void AddPaddle_ShouldLoadSandboxPricesOnlyInSandbox(PaddleEnvironment environment, string key, bool includesSandbox)
    {
        var sandboxItem = Guid.NewGuid();
        var item = Guid.NewGuid();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Payments:Paddle:Environment"] = environment.ToString(),
            ["Payments:Paddle:ApiKey"] = key,
            ["Payments:Paddle:ClientToken"] = "test_client_token",
            ["Payments:Paddle:WebhookSecret"] = "pdl_ntfset_secret",
            ["Payments:Paddle:Currencies:0"] = "USD",
            [$"Payments:Paddle:Prices:{item}"] = ValidPriceId,
            [$"Payments:PaddleSandbox:Prices:{sandboxItem}"] = "pri_01hv8m0mnx3sj85e7gxc6kga99",
        }).Build();

        using var provider = new ServiceCollection().AddPaddle(configuration).BuildServiceProvider();
        var prices = provider.GetRequiredService<IOptions<PaddleOptions>>().Value.ItemPrices;
        Assert.Equal(ValidPriceId, prices[item]);
        Assert.Equal(includesSandbox, prices.ContainsKey(sandboxItem));
    }

    [Fact]
    public void Bind_ShouldFillThePricesByItemId_WhenReadFromConfiguration()
    {
        var itemId = Guid.NewGuid();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"Payments:Paddle:Prices:{itemId}"] = ValidPriceId,
            })
            .Build();

        var options = configuration.GetSection(PaddleOptions.SectionName).Get<PaddleOptions>()!;

        Assert.Equal(ValidPriceId, options.ItemPrices[itemId]);
        Assert.Equal(itemId, options.FindItemId(ValidPriceId));
        Assert.Null(options.FindItemId("pri_01hv8m0mnx3sj85e7gxc6kga99"));
    }

    [Theory]
    [InlineData(PaddleEnvironment.Sandbox, "https://sandbox-api.paddle.com/")]
    [InlineData(PaddleEnvironment.Live, "https://api.paddle.com/")]
    public void ApiBaseAddress_ShouldBeThatOfTheEnvironment_Always(PaddleEnvironment environment, string expected)
    {
        Assert.Equal(new Uri(expected), CreateOptions(environment).ApiBaseAddress);
    }
}
