using System.Net;
using System.Text;
using System.Text.Json;
using Laraue.Apps.Billing.Payments.Paddle;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Laraue.Apps.Billing.IntegrationTests;

/// <summary>
/// The client as the DI container builds it, with Paddle replaced by a fake handler: no call leaves the process.
/// </summary>
public class PaddleApiClientTests : IDisposable
{
    private const string ApiKey = "pdl_sdbx_apikey_01abc";
    private const string PriceId = "pri_01hv8m0mnx3sj85e7gxc6kga03";
    private const string AddonPriceId = "pri_01hv8m0mnx3sj85e7gxc6kga04";

    private const string TransactionJson =
        """
        {
          "data": {
            "id": "txn_01hv8m0mnx3sj85e7gxc6kga03",
            "status": "ready",
            "customer_id": "ctm_01hv8m0mnx3sj85e7gxc6kga03",
            "subscription_id": null,
            "currency_code": "USD",
            "checkout": { "url": "https://boards.example/pay?_ptxn=txn_01hv8m0mnx3sj85e7gxc6kga03" },
            "custom_data": { "paymentId": "5c0d1d0e-8a4f-4f2b-9a3e-1f6b7c2d4e10" },
            "items": [ { "price": { "id": "pri_01hv8m0mnx3sj85e7gxc6kga03" }, "quantity": 1 } ]
          },
          "meta": { "request_id": "req-1" }
        }
        """;

    private readonly FakeHandler _handler = new();
    private readonly ServiceProvider _serviceProvider;
    private readonly IPaddleApiClient _client;

    public PaddleApiClientTests()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:Paddle:Environment"] = "Sandbox",
                ["Payments:Paddle:ApiKey"] = ApiKey,
                ["Payments:Paddle:ClientToken"] = "test_client_token",
                ["Payments:Paddle:WebhookSecret"] = "pdl_ntfset_secret",
                ["Payments:Paddle:Currencies:0"] = "USD",
                [$"Payments:Paddle:Prices:{Guid.NewGuid()}"] = PriceId,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPaddle(configuration);
        services
            .AddHttpClient<IPaddleApiClient, PaddleApiClient>()
            .ConfigurePrimaryHttpMessageHandler(() => _handler);

        _serviceProvider = services.BuildServiceProvider();
        _client = _serviceProvider.GetRequiredService<IPaddleApiClient>();
    }

    private static PaddleCreateTransactionRequest CreateRequest() => new()
    {
        Items = [new PaddleTransactionItem(PriceId, 1), new PaddleTransactionItem(AddonPriceId, 1)],
        CustomerId = "ctm_01hv8m0mnx3sj85e7gxc6kga03",
        CustomData = new Dictionary<string, string> { ["paymentId"] = "5c0d1d0e-8a4f-4f2b-9a3e-1f6b7c2d4e10" },
    };

    [Fact]
    public async Task CreateTransaction_ShouldPostToTheSandboxWithTheKeyAndVersion_Always()
    {
        _handler.Respond(HttpStatusCode.Created, TransactionJson);

        await _client.CreateTransactionAsync(CreateRequest(), CancellationToken.None);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri("https://sandbox-api.paddle.com/transactions"), request.Uri);
        Assert.Equal($"Bearer {ApiKey}", request.Authorization);
        Assert.Equal("1", request.PaddleVersion);
    }

    [Fact]
    public async Task CreateTransaction_ShouldSendItemsCustomerAndCustomDataInSnakeCase_Always()
    {
        _handler.Respond(HttpStatusCode.Created, TransactionJson);

        await _client.CreateTransactionAsync(CreateRequest(), CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(_handler.Requests).Body!);
        var root = body.RootElement;

        var items = root.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal(PriceId, items[0].GetProperty("price_id").GetString());
        Assert.Equal(1, items[0].GetProperty("quantity").GetInt32());
        Assert.Equal(AddonPriceId, items[1].GetProperty("price_id").GetString());
        Assert.Equal("ctm_01hv8m0mnx3sj85e7gxc6kga03", root.GetProperty("customer_id").GetString());
        Assert.Equal(
            "5c0d1d0e-8a4f-4f2b-9a3e-1f6b7c2d4e10",
            root.GetProperty("custom_data").GetProperty("paymentId").GetString());
    }

    [Fact]
    public async Task CreateTransaction_ShouldLeaveOutTheCustomer_WhenThereIsNone()
    {
        _handler.Respond(HttpStatusCode.Created, TransactionJson);

        await _client.CreateTransactionAsync(CreateRequest() with { CustomerId = null }, CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(_handler.Requests).Body!);
        Assert.False(body.RootElement.TryGetProperty("customer_id", out _));
    }

    [Fact]
    public async Task CreateTransaction_ShouldReturnTheTransaction_WhenPaddleCreatedIt()
    {
        _handler.Respond(HttpStatusCode.Created, TransactionJson);

        var transaction = await _client.CreateTransactionAsync(CreateRequest(), CancellationToken.None);

        Assert.Equal("txn_01hv8m0mnx3sj85e7gxc6kga03", transaction.Id);
        Assert.Equal(PaddleTransactionStatus.Ready, transaction.Status);
        Assert.Equal("ctm_01hv8m0mnx3sj85e7gxc6kga03", transaction.CustomerId);
        Assert.Null(transaction.SubscriptionId);
        Assert.Equal("USD", transaction.CurrencyCode);
        Assert.Equal("https://boards.example/pay?_ptxn=txn_01hv8m0mnx3sj85e7gxc6kga03", transaction.CheckoutUrl);
        Assert.Equal("5c0d1d0e-8a4f-4f2b-9a3e-1f6b7c2d4e10", transaction.CustomData!["paymentId"]);
    }

    [Fact]
    public async Task PreviewSubscriptionUpdate_ShouldReturnPaddlesTaxInclusiveCharge()
    {
        _handler.Respond(HttpStatusCode.OK, """
            { "data": {
              "immediate_transaction": { "details": { "totals": { "subtotal": "300", "tax": "54", "total": "354" } } },
              "update_summary": { "result": { "action": "charge", "amount": "354", "currency_code": "USD" } }
            } }
            """);
        var update = new PaddleSubscriptionUpdate
        {
            Items = [new PaddleTransactionItem(PriceId, 1), new PaddleTransactionItem(AddonPriceId, 1)],
            ProrationBillingMode = PaddleProrationBillingMode.ProratedImmediately,
        };

        var preview = await _client.PreviewSubscriptionUpdateAsync("sub_1", update, CancellationToken.None);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal("/subscriptions/sub_1/preview", request.Uri!.AbsolutePath);
        Assert.Equal(354, preview.ChargeMinorUnits);
        Assert.Equal("USD", preview.CurrencyCode);
    }

    [Fact]
    public async Task GetTransaction_ShouldReadTheTransactionById_Always()
    {
        _handler.Respond(HttpStatusCode.OK, TransactionJson.Replace("\"ready\"", "\"past_due\""));

        var transaction = await _client.GetTransactionAsync("txn_01hv8m0mnx3sj85e7gxc6kga03", CancellationToken.None);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri("https://sandbox-api.paddle.com/transactions/txn_01hv8m0mnx3sj85e7gxc6kga03"), request.Uri);
        Assert.Equal(PaddleTransactionStatus.PastDue, transaction.Status);
    }

    [Fact]
    public async Task CreateTransaction_ShouldThrowWithPaddlesError_WhenPaddleRefusesIt()
    {
        _handler.Respond(
            HttpStatusCode.BadRequest,
            """
            {
              "error": {
                "type": "request_error",
                "code": "invalid_field",
                "detail": "Invalid request.",
                "documentation_url": "https://developer.paddle.com/v1/errors/shared/invalid_field",
                "errors": [ { "field": "items[0].price_id", "message": "price not found" } ]
              },
              "meta": { "request_id": "req-42" }
            }
            """);

        var exception = await Assert.ThrowsAsync<PaddleApiException>(
            () => _client.CreateTransactionAsync(CreateRequest(), CancellationToken.None));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Equal("invalid_field", exception.ErrorCode);
        Assert.Equal("Invalid request.", exception.Detail);
        Assert.Equal("req-42", exception.RequestId);
        var fieldError = Assert.Single(exception.FieldErrors);
        Assert.Equal("items[0].price_id", fieldError.Field);
        Assert.Equal("price not found", fieldError.Message);
    }

    [Fact]
    public async Task CreateTransaction_ShouldThrowWithTheStatusCode_WhenTheErrorIsNotPaddles()
    {
        _handler.Respond(HttpStatusCode.BadGateway, "<html>bad gateway</html>", "text/html");

        var exception = await Assert.ThrowsAsync<PaddleApiException>(
            () => _client.CreateTransactionAsync(CreateRequest(), CancellationToken.None));

        Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
        Assert.Null(exception.ErrorCode);
        Assert.Empty(exception.FieldErrors);
    }

    public void Dispose() => _serviceProvider.Dispose();

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri? Uri,
        string? Authorization,
        string? PaddleVersion,
        string? Body);

    private sealed class FakeHandler : HttpMessageHandler
    {
        private HttpStatusCode _statusCode = HttpStatusCode.OK;
        private string _content = "{}";
        private string _mediaType = "application/json";

        public List<RecordedRequest> Requests { get; } = [];

        public void Respond(HttpStatusCode statusCode, string content, string mediaType = "application/json")
        {
            _statusCode = statusCode;
            _content = content;
            _mediaType = mediaType;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("Paddle-Version", out var versions) ? versions.Single() : null,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            return new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_content, Encoding.UTF8, _mediaType),
            };
        }
    }
}
