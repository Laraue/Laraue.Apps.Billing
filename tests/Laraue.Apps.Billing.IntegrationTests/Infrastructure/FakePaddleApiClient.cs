using Laraue.Apps.Billing.Payments.Paddle;

namespace Laraue.Apps.Billing.IntegrationTests.Infrastructure;

/// <summary>
/// Stands in for the Paddle API in the test host, so a checkout never leaves the process. Every created transaction
/// gets a new id and a checkout url on the default payment link; the requests are kept for assertions.
/// </summary>
public sealed class FakePaddleApiClient : IPaddleApiClient
{
    public const string CheckoutBaseUrl = "https://localhost:3000/pay?_ptxn=";

    private readonly List<PaddleCreateTransactionRequest> _created = [];

    public IReadOnlyList<PaddleCreateTransactionRequest> Created
    {
        get
        {
            lock (_created)
            {
                return _created.ToList();
            }
        }
    }

    public Task<PaddleTransaction> CreateTransactionAsync(
        PaddleCreateTransactionRequest request,
        CancellationToken cancellationToken)
    {
        lock (_created)
        {
            _created.Add(request);
        }

        var id = $"txn_{Guid.NewGuid():N}";

        return Task.FromResult(new PaddleTransaction
        {
            Id = id,
            Status = PaddleTransactionStatus.Ready,
            CustomerId = request.CustomerId,
            CurrencyCode = "USD",
            CheckoutUrl = CheckoutBaseUrl + id,
            CustomData = request.CustomData,
        });
    }

    public Task<PaddleTransaction> GetTransactionAsync(string transactionId, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("The tests do not read transactions back.");
    }

    private readonly List<PaddleUpdateCall> _updates = [];

    /// <summary>
    /// What a previewed update charges now, in cents; a test sets it before asking for an upgrade.
    /// </summary>
    public long PreviewChargeMinorUnits { get; set; } = 100;

    /// <summary>
    /// When set, the next update is refused with this Paddle error code (e.g. a declined card), and the setting clears.
    /// </summary>
    public string? FailNextUpdateWith { get; set; }

    public IReadOnlyList<PaddleUpdateCall> Updates
    {
        get
        {
            lock (_updates)
            {
                return _updates.ToList();
            }
        }
    }

    private readonly List<string> _cancelled = [];

    /// <summary>
    /// The subscriptions cancelled at once, in order.
    /// </summary>
    public IReadOnlyList<string> Cancelled
    {
        get
        {
            lock (_cancelled)
            {
                return _cancelled.ToList();
            }
        }
    }

    public Task CancelSubscriptionNowAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        lock (_cancelled)
        {
            _cancelled.Add(subscriptionId);
        }

        return Task.CompletedTask;
    }

    public Task<PaddlePortalSession> CreatePortalSessionAsync(
        string customerId,
        IReadOnlyList<string> subscriptionIds,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(new PaddlePortalSession
        {
            OverviewUrl = $"https://portal.example/{customerId}",
            SubscriptionUrls = subscriptionIds.ToDictionary(x => x, x => $"https://portal.example/{customerId}/{x}"),
        });
    }

    /// <summary>
    /// Forgets the recorded updates and the test settings.
    /// </summary>
    public void Reset()
    {
        lock (_updates)
        {
            _updates.Clear();
        }

        lock (_cancelled)
        {
            _cancelled.Clear();
        }

        PreviewChargeMinorUnits = 100;
        FailNextUpdateWith = null;
    }

    public Task<PaddleSubscriptionUpdatePreview> PreviewSubscriptionUpdateAsync(
        string subscriptionId,
        PaddleSubscriptionUpdate update,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(new PaddleSubscriptionUpdatePreview
        {
            ChargeMinorUnits = PreviewChargeMinorUnits,
            CurrencyCode = "USD",
        });
    }

    public Task UpdateSubscriptionAsync(
        string subscriptionId,
        PaddleSubscriptionUpdate update,
        CancellationToken cancellationToken)
    {
        if (FailNextUpdateWith is { } code)
        {
            FailNextUpdateWith = null;
            throw new PaddleApiException(
                "PATCH subscriptions/{id}",
                System.Net.HttpStatusCode.BadRequest,
                code,
                "Refused by the fake",
                "req-fake",
                []);
        }

        lock (_updates)
        {
            _updates.Add(new PaddleUpdateCall(subscriptionId, update));
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// An update of a subscription the fake Paddle API received.
/// </summary>
public sealed record PaddleUpdateCall(string SubscriptionId, PaddleSubscriptionUpdate Update);
