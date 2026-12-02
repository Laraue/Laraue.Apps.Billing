using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Laraue.Apps.Billing.Payments.Paddle.Resources;
using Microsoft.Extensions.Logging;

namespace Laraue.Apps.Billing.Payments.Paddle;

/// <summary>
/// The calls Billing makes to the Paddle API. Only what is used so far: more calls (customer portal sessions,
/// customers) are added by the code that needs them.
/// </summary>
public interface IPaddleApiClient
{
    /// <summary>
    /// Creates a transaction for the customer to pay in a checkout. Its <see cref="PaddleTransaction.CheckoutUrl"/>
    /// is the default payment link with the transaction attached.
    /// </summary>
    Task<PaddleTransaction> CreateTransactionAsync(
        PaddleCreateTransactionRequest request,
        CancellationToken cancellationToken);

    Task<PaddleTransaction> GetTransactionAsync(string transactionId, CancellationToken cancellationToken);

    /// <summary>
    /// What updating the subscription would charge or credit now, without applying it.
    /// </summary>
    Task<PaddleSubscriptionUpdatePreview> PreviewSubscriptionUpdateAsync(
        string subscriptionId,
        PaddleSubscriptionUpdate update,
        CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the subscription's items. With <see cref="PaddlePaymentFailureMode.PreventChange"/> a declined
    /// charge leaves the subscription as it was and throws <see cref="PaddleApiException"/>.
    /// </summary>
    Task UpdateSubscriptionAsync(
        string subscriptionId,
        PaddleSubscriptionUpdate update,
        CancellationToken cancellationToken);

    /// <summary>
    /// Cancels the subscription at once (<c>effective_from: immediately</c>): it never charges again.
    /// </summary>
    Task CancelSubscriptionNowAsync(string subscriptionId, CancellationToken cancellationToken);

    /// <summary>
    /// A customer portal session (<c>POST customers/{id}/portal-sessions</c>): signed links to the customer's Paddle
    /// portal, where they cancel or resume a subscription, change the card and see invoices. The links are credentials:
    /// never log them.
    /// </summary>
    Task<PaddlePortalSession> CreatePortalSessionAsync(
        string customerId,
        IReadOnlyList<string> subscriptionIds,
        CancellationToken cancellationToken);
}

public sealed record PaddlePortalSession
{
    /// <summary>
    /// The portal's home page (<c>urls.general.overview</c>).
    /// </summary>
    public required string OverviewUrl { get; init; }

    /// <summary>
    /// The page of each subscription asked for (<c>urls.subscriptions[].view_subscription</c>), by subscription id.
    /// </summary>
    public required IReadOnlyDictionary<string, string> SubscriptionUrls { get; init; }
}

/// <summary>
/// A change of a subscription's items. The list replaces all the items the subscription has.
/// </summary>
public sealed record PaddleSubscriptionUpdate
{
    public required IReadOnlyList<PaddleTransactionItem> Items { get; init; }

    public required PaddleProrationBillingMode ProrationBillingMode { get; init; }

    public PaddlePaymentFailureMode OnPaymentFailure { get; init; } = PaddlePaymentFailureMode.PreventChange;
}

public enum PaddleProrationBillingMode
{
    ProratedImmediately,
    ProratedNextBillingPeriod,
    FullImmediately,
    FullNextBillingPeriod,
    DoNotBill,
}

public enum PaddlePaymentFailureMode
{
    PreventChange,
    ApplyChange,
}

/// <summary>
/// The overall result of a previewed update (<c>update_summary.result</c>): what the customer is charged now, tax
/// included, or credited.
/// </summary>
public sealed record PaddleSubscriptionUpdatePreview
{
    /// <summary>
    /// The amount charged now in minor units; negative for a credit, zero when nothing changes hands.
    /// </summary>
    public required long ChargeMinorUnits { get; init; }

    public required string CurrencyCode { get; init; }
}

public sealed record PaddleCreateTransactionRequest
{
    /// <summary>
    /// Catalog prices and their quantities, e.g. a tariff and its storage add-on.
    /// </summary>
    public required IReadOnlyList<PaddleTransactionItem> Items { get; init; }

    /// <summary>
    /// An existing Paddle customer (<c>ctm_...</c>), when the payer already has one. Without it the checkout asks
    /// for the customer's details.
    /// </summary>
    public string? CustomerId { get; init; }

    /// <summary>
    /// Our own references (payment id, service, paid entity, payer). Paddle returns them in every event about the
    /// transaction and copies them to the subscription it creates.
    /// </summary>
    public IReadOnlyDictionary<string, string>? CustomData { get; init; }
}

public sealed record PaddleTransactionItem(string PriceId, int Quantity);

/// <summary>
/// The parts of a Paddle transaction Billing reads.
/// </summary>
public sealed record PaddleTransaction
{
    /// <summary>
    /// The transaction id, <c>txn_...</c>.
    /// </summary>
    public required string Id { get; init; }

    public required PaddleTransactionStatus Status { get; init; }

    public string? CustomerId { get; init; }

    /// <summary>
    /// The subscription the transaction created or renews, when it is for recurring items.
    /// </summary>
    public string? SubscriptionId { get; init; }

    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Where the customer pays: the default payment link with <c>?_ptxn=</c> and the transaction id. Null when
    /// the transaction cannot be paid in a checkout.
    /// </summary>
    public string? CheckoutUrl { get; init; }

    public IReadOnlyDictionary<string, string>? CustomData { get; init; }
}

public enum PaddleTransactionStatus
{
    Draft,
    Ready,
    Billed,
    Paid,
    Completed,
    Canceled,
    PastDue,
}

/// <summary>
/// A call to the Paddle API that Paddle answered with an error.
/// </summary>
public sealed class PaddleApiException(
    string operation,
    HttpStatusCode statusCode,
    string? errorCode,
    string? detail,
    string? requestId,
    IReadOnlyList<PaddleFieldError> fieldErrors)
    : Exception(string.Format(Errors.ApiRequestFailed, operation, (int)statusCode, errorCode, detail, requestId))
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>
    /// Paddle's error code, e.g. <c>not_found</c> or <c>invalid_field</c>.
    /// </summary>
    public string? ErrorCode { get; } = errorCode;

    public string? Detail { get; } = detail;

    /// <summary>
    /// Paddle's id of the request, to quote to Paddle support.
    /// </summary>
    public string? RequestId { get; } = requestId;

    /// <summary>
    /// The invalid fields of a validation error.
    /// </summary>
    public IReadOnlyList<PaddleFieldError> FieldErrors { get; } = fieldErrors;
}

public sealed record PaddleFieldError(string? Field, string? Message);

public class PaddleApiClient(HttpClient httpClient, ILogger<PaddleApiClient> logger) : IPaddleApiClient
{
    /// <summary>
    /// The Paddle API version the request and response shapes here are written for.
    /// </summary>
    public const string ApiVersion = "1";

    private const string CreateTransactionOperation = "POST transactions";
    private const string GetTransactionOperation = "GET transactions/{id}";
    private const string PreviewSubscriptionUpdateOperation = "PATCH subscriptions/{id}/preview";
    private const string UpdateSubscriptionOperation = "PATCH subscriptions/{id}";
    private const string CancelSubscriptionOperation = "POST subscriptions/{id}/cancel";
    private const string CreatePortalSessionOperation = "POST customers/{id}/portal-sessions";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public async Task<PaddleTransaction> CreateTransactionAsync(
        PaddleCreateTransactionRequest request,
        CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Creating a Paddle transaction: prices {PriceIds}, customer {CustomerId}, custom data {CustomDataKeys}",
            string.Join(", ", request.Items.Select(x => $"{x.PriceId} x{x.Quantity}")),
            request.CustomerId,
            request.CustomData is null ? string.Empty : string.Join(", ", request.CustomData.Keys));

        var body = new TransactionRequestBody(
            request.Items.Select(x => new TransactionItemBody(x.PriceId, x.Quantity)).ToList(),
            request.CustomerId,
            request.CustomData);

        using var response = await httpClient.PostAsJsonAsync("transactions", body, JsonOptions, cancellationToken);

        var transaction = await ReadTransactionAsync(response, CreateTransactionOperation, cancellationToken);

        logger.LogInformation(
            "Paddle transaction {TransactionId} created with status {Status}, checkout url {CheckoutUrl}",
            transaction.Id,
            transaction.Status,
            transaction.CheckoutUrl);

        return transaction;
    }

    public async Task<PaddleTransaction> GetTransactionAsync(string transactionId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(
            $"transactions/{Uri.EscapeDataString(transactionId)}",
            cancellationToken);

        var transaction = await ReadTransactionAsync(response, GetTransactionOperation, cancellationToken);

        logger.LogInformation(
            "Paddle transaction {TransactionId} read: status {Status}, customer {CustomerId}, subscription {SubscriptionId}",
            transaction.Id,
            transaction.Status,
            transaction.CustomerId,
            transaction.SubscriptionId);

        return transaction;
    }

    public async Task<PaddleSubscriptionUpdatePreview> PreviewSubscriptionUpdateAsync(
        string subscriptionId,
        PaddleSubscriptionUpdate update,
        CancellationToken cancellationToken)
    {
        using var response = await SendSubscriptionUpdateAsync(
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}/preview",
            update,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateErrorAsync(response, PreviewSubscriptionUpdateOperation, cancellationToken);
        }

        var envelope = await response.Content.ReadFromJsonAsync<DataEnvelope<SubscriptionPreviewBody>>(
            JsonOptions,
            cancellationToken);

        var result = envelope?.Data?.UpdateSummary?.Result;
        if (result?.Amount is null || result.CurrencyCode is null)
        {
            throw new InvalidOperationException(string.Format(Errors.ApiResponseEmpty, PreviewSubscriptionUpdateOperation));
        }

        var amount = long.Parse(result.Amount, CultureInfo.InvariantCulture);
        var preview = new PaddleSubscriptionUpdatePreview
        {
            ChargeMinorUnits = result.Action == "credit" ? -amount : amount,
            CurrencyCode = result.CurrencyCode,
        };

        logger.LogInformation(
            "Paddle preview of updating subscription {SubscriptionId} to prices {PriceIds} ({ProrationBillingMode}): {Action} {Amount} {CurrencyCode}",
            subscriptionId,
            string.Join(", ", update.Items.Select(x => x.PriceId)),
            update.ProrationBillingMode,
            result.Action,
            result.Amount,
            result.CurrencyCode);

        return preview;
    }

    public async Task UpdateSubscriptionAsync(
        string subscriptionId,
        PaddleSubscriptionUpdate update,
        CancellationToken cancellationToken)
    {
        using var response = await SendSubscriptionUpdateAsync(
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}",
            update,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateErrorAsync(response, UpdateSubscriptionOperation, cancellationToken);
        }

        logger.LogInformation(
            "Paddle subscription {SubscriptionId} updated to prices {PriceIds} ({ProrationBillingMode}, on payment failure {OnPaymentFailure})",
            subscriptionId,
            string.Join(", ", update.Items.Select(x => x.PriceId)),
            update.ProrationBillingMode,
            update.OnPaymentFailure);
    }

    public async Task CancelSubscriptionNowAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}/cancel",
            new CancelBody("immediately"),
            JsonOptions,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateErrorAsync(response, CancelSubscriptionOperation, cancellationToken);
        }

        logger.LogInformation("Paddle subscription {SubscriptionId} cancelled immediately", subscriptionId);
    }

    public async Task<PaddlePortalSession> CreatePortalSessionAsync(
        string customerId,
        IReadOnlyList<string> subscriptionIds,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"customers/{Uri.EscapeDataString(customerId)}/portal-sessions",
            new PortalSessionRequestBody(subscriptionIds),
            JsonOptions,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateErrorAsync(response, CreatePortalSessionOperation, cancellationToken);
        }

        var envelope = await response.Content.ReadFromJsonAsync<DataEnvelope<PortalSessionBody>>(JsonOptions, cancellationToken);
        var urls = envelope?.Data?.Urls;
        if (urls?.General?.Overview is not { } overview)
        {
            throw new InvalidOperationException(string.Format(Errors.ApiResponseEmpty, CreatePortalSessionOperation));
        }

        // The links themselves are not logged: they open the customer's portal.
        logger.LogInformation(
            "Paddle portal session {SessionId} created for customer {CustomerId}, subscriptions {SubscriptionIds}",
            envelope!.Data!.Id,
            customerId,
            string.Join(", ", subscriptionIds));

        return new PaddlePortalSession
        {
            OverviewUrl = overview,
            SubscriptionUrls = (urls.Subscriptions ?? [])
                .Where(x => x.Id is not null && x.ViewSubscription is not null)
                .ToDictionary(x => x.Id!, x => x.ViewSubscription!),
        };
    }

    private Task<HttpResponseMessage> SendSubscriptionUpdateAsync(
        string path,
        PaddleSubscriptionUpdate update,
        CancellationToken cancellationToken)
    {
        var body = new SubscriptionUpdateBody(
            update.Items.Select(x => new TransactionItemBody(x.PriceId, x.Quantity)).ToList(),
            update.ProrationBillingMode,
            update.OnPaymentFailure);

        return httpClient.PatchAsJsonAsync(path, body, JsonOptions, cancellationToken);
    }

    private async Task<PaddleTransaction> ReadTransactionAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateErrorAsync(response, operation, cancellationToken);
        }

        var envelope = await response.Content.ReadFromJsonAsync<DataEnvelope<TransactionBody>>(
            JsonOptions,
            cancellationToken);

        var data = envelope?.Data ?? throw new InvalidOperationException(
            string.Format(Errors.ApiResponseEmpty, operation));

        return new PaddleTransaction
        {
            Id = data.Id,
            Status = data.Status,
            CustomerId = data.CustomerId,
            SubscriptionId = data.SubscriptionId,
            CurrencyCode = data.CurrencyCode,
            CheckoutUrl = data.Checkout?.Url,
            CustomData = data.CustomData,
        };
    }

    private async Task<PaddleApiException> CreateErrorAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        ErrorEnvelope? envelope = null;
        try
        {
            envelope = await response.Content.ReadFromJsonAsync<ErrorEnvelope>(JsonOptions, cancellationToken);
        }
        catch (JsonException)
        {
            // Not Paddle's error shape (e.g. a proxy's page): the status code is all there is.
        }

        var error = envelope?.Error;
        var fieldErrors = error?.Errors?.Select(x => new PaddleFieldError(x.Field, x.Message)).ToList()
            ?? [];

        logger.LogWarning(
            "Paddle API {Operation} failed with status {StatusCode}: {ErrorType} {ErrorCode} '{Detail}', invalid fields {Fields}, request id {RequestId}",
            operation,
            (int)response.StatusCode,
            error?.Type,
            error?.Code,
            error?.Detail,
            string.Join(", ", fieldErrors.Select(x => x.Field)),
            envelope?.Meta?.RequestId);

        return new PaddleApiException(
            operation,
            response.StatusCode,
            error?.Code,
            error?.Detail,
            envelope?.Meta?.RequestId,
            fieldErrors);
    }

    // The wire shapes, kept private: the rest of Billing sees only the records above.

    private sealed record TransactionRequestBody(
        IReadOnlyList<TransactionItemBody> Items,
        string? CustomerId,
        IReadOnlyDictionary<string, string>? CustomData);

    private sealed record TransactionItemBody(string PriceId, int Quantity);

    private sealed record DataEnvelope<T>(T? Data);

    private sealed record SubscriptionUpdateBody(
        IReadOnlyList<TransactionItemBody> Items,
        PaddleProrationBillingMode ProrationBillingMode,
        PaddlePaymentFailureMode OnPaymentFailure);

    private sealed record CancelBody(string EffectiveFrom);

    private sealed record PortalSessionRequestBody(IReadOnlyList<string> SubscriptionIds);

    private sealed record PortalSessionBody(string? Id, PortalUrlsBody? Urls);

    private sealed record PortalUrlsBody(PortalGeneralUrlsBody? General, IReadOnlyList<PortalSubscriptionUrlsBody>? Subscriptions);

    private sealed record PortalGeneralUrlsBody(string? Overview);

    private sealed record PortalSubscriptionUrlsBody(string? Id, string? ViewSubscription);

    private sealed record SubscriptionPreviewBody(UpdateSummaryBody? UpdateSummary);

    private sealed record UpdateSummaryBody(UpdateResultBody? Result);

    private sealed record UpdateResultBody(string? Action, string? Amount, string? CurrencyCode);

    private sealed record TransactionBody(
        string Id,
        PaddleTransactionStatus Status,
        string? CustomerId,
        string? SubscriptionId,
        string? CurrencyCode,
        CheckoutBody? Checkout,
        Dictionary<string, string>? CustomData);

    private sealed record CheckoutBody(string? Url);

    private sealed record ErrorEnvelope(ErrorBody? Error, MetaBody? Meta);

    private sealed record ErrorBody(
        string? Type,
        string? Code,
        string? Detail,
        IReadOnlyList<FieldErrorBody>? Errors);

    private sealed record FieldErrorBody(string? Field, string? Message);

    private sealed record MetaBody(string? RequestId);
}
