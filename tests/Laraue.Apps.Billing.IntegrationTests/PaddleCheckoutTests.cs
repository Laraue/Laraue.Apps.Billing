using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.Payments.Paddle;
using Laraue.Apps.Billing.Services.Payments;
using Laraue.Core.DateTime.Services.Impl;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Laraue.Apps.Billing.IntegrationTests;

/// <summary>
/// The Paddle checkout as the provider builds it, with the Paddle API replaced by a mock.
/// </summary>
public class PaddleCheckoutTests
{
    private static readonly Guid PlusTariffId = Guid.NewGuid();
    private static readonly Guid AddonId = Guid.NewGuid();
    private const string PlusPriceId = "pri_01hv8m0mnx3sj85e7gxc6kga03";
    private const string AddonPriceId = "pri_01hv8m0mnx3sj85e7gxc6kga04";

    private readonly Mock<IPaddleApiClient> _client = new();
    private readonly PaddlePaymentProvider _provider;
    private readonly PaddleOptions _options;
    private PaddleCreateTransactionRequest? _sent;

    public PaddleCheckoutTests()
    {
        _client
            .Setup(x => x.CreateTransactionAsync(It.IsAny<PaddleCreateTransactionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaddleCreateTransactionRequest, CancellationToken>((request, _) => _sent = request)
            .ReturnsAsync(new PaddleTransaction
            {
                Id = "txn_1",
                Status = PaddleTransactionStatus.Ready,
                CheckoutUrl = "https://localhost:3000/pay?_ptxn=txn_1",
            });

        _options = new PaddleOptions
        {
            Prices = new Dictionary<string, string>
            {
                [PlusTariffId.ToString()] = PlusPriceId,
                [AddonId.ToString()] = AddonPriceId,
            },
        };

        _provider = new PaddlePaymentProvider(
            Options.Create(_options),
            _client.Object,
            new DateTimeProvider(),
            NullLogger<PaddlePaymentProvider>.Instance);
    }

    private static PaymentCheckoutRequest CreateRequest(params Guid[] itemIds) => new()
    {
        PaymentId = Guid.NewGuid(),
        AmountMinorUnits = 500,
        CurrencyCode = "USD",
        Description = "Plus +10 GB",
        ItemIds = itemIds,
        ServiceId = ServiceId.LaraueBoards,
        PaidEntityId = Guid.NewGuid(),
        OwnerId = Guid.NewGuid(),
    };

    [Fact]
    public async Task CreateCheckout_ShouldCreateATransactionOfTheItemsPrices_Always()
    {
        var request = CreateRequest(PlusTariffId, AddonId);

        var checkout = await _provider.CreateCheckoutAsync(request, CancellationToken.None);

        Assert.Equal("https://localhost:3000/pay?_ptxn=txn_1", checkout.Url);
        Assert.Equal("txn_1", checkout.ProviderPaymentId);

        Assert.NotNull(_sent);
        Assert.Equal(
            [new PaddleTransactionItem(PlusPriceId, 1), new PaddleTransactionItem(AddonPriceId, 1)],
            _sent.Items);
        Assert.Equal(request.PaymentId.ToString(), _sent.CustomData![PaddlePaymentProvider.PaymentIdKey]);
        Assert.Equal("LaraueBoards", _sent.CustomData[PaddlePaymentProvider.ServiceIdKey]);
        Assert.Equal(request.PaidEntityId.ToString(), _sent.CustomData[PaddlePaymentProvider.PaidEntityIdKey]);
        Assert.Equal(request.OwnerId.ToString(), _sent.CustomData[PaddlePaymentProvider.OwnerIdKey]);
        Assert.Null(_sent.CustomerId);
    }

    [Theory]
    [InlineData(ServiceId.MarkdownTranslator, true)]
    [InlineData(ServiceId.LaraueBoards, false)]
    public async Task LimitedRollout_ShouldRejectOtherServicesOrOwners(ServiceId service, bool authorizedOwner)
    {
        var request = CreateRequest(PlusTariffId) with { ServiceId = service };
        _options.BoardsOnly = true;
        _options.CheckoutOwnerId = authorizedOwner ? request.OwnerId : Guid.NewGuid();
        await Assert.ThrowsAsync<Laraue.Core.Exceptions.Web.BadRequestException>(
            () => _provider.CreateCheckoutAsync(request, CancellationToken.None));
        Assert.Null(_sent);
    }

    [Fact]
    public async Task CreateCheckout_ShouldReuseThePayersCustomer_WhenTheyHaveOne()
    {
        await _provider.CreateCheckoutAsync(
            CreateRequest(PlusTariffId) with { ProviderCustomerId = "ctm_1" },
            CancellationToken.None);

        Assert.Equal("ctm_1", _sent!.CustomerId);
    }

    [Fact]
    public async Task CreateCheckout_ShouldThrow_WhenAnItemHasNoPaddlePrice()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.CreateCheckoutAsync(
            CreateRequest(Guid.NewGuid()),
            CancellationToken.None));

        Assert.Null(_sent);
    }

    [Fact]
    public async Task CreateCheckout_ShouldThrow_WhenPaddleReturnsNoCheckoutUrl()
    {
        _client
            .Setup(x => x.CreateTransactionAsync(It.IsAny<PaddleCreateTransactionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaddleTransaction { Id = "txn_2", Status = PaddleTransactionStatus.Ready });

        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.CreateCheckoutAsync(
            CreateRequest(PlusTariffId),
            CancellationToken.None));
    }
}
