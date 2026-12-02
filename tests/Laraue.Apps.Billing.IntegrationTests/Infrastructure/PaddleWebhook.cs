using System.Text;
using System.Text.Json;
using Laraue.Apps.Billing.Payments.Paddle;

namespace Laraue.Apps.Billing.IntegrationTests.Infrastructure;

/// <summary>
/// Builds Paddle webhook bodies shaped like the sandbox's and posts them to the notify address, signed with the
/// test host's secret (<c>Payments:Paddle:WebhookSecret</c> in the tests' appsettings.json).
/// </summary>
public static class PaddleWebhook
{
    public const string NotifyUrl = "/api/payments/paddle/notify";
    public const string Secret = "pdl_ntfset_tests_secret";

    /// <summary>
    /// The test host's Paddle prices (tests' appsettings.json).
    /// </summary>
    public const string PlusPriceId = "pri_boardsplus0000000000000000";
    public const string TeamPriceId = "pri_boardsteam0000000000000000";
    public const string SmallPackPriceId = "pri_packsmall00000000000000000";
    public const string BusinessPriceId = "pri_boardsbusiness000000000000";
    public const string Storage10GbPriceId = "pri_storage10gb000000000000000";

    public static Task<HttpResponseMessage> PostAsync(
        HttpClient client,
        string body,
        string secret = Secret,
        DateTime? signedAt = null)
    {
        var ts = new DateTimeOffset(signedAt ?? DateTime.UtcNow).ToUnixTimeSeconds().ToString();
        var request = new HttpRequestMessage(HttpMethod.Post, NotifyUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(PaddleSignature.HeaderName, $"ts={ts};h1={PaddleSignature.Compute(ts, body, secret)}");

        return client.SendAsync(request);
    }

    /// <summary>
    /// <c>transaction.completed</c> of a checkout we created (origin <c>api</c>, our payment id in custom_data).
    /// </summary>
    public static string TransactionCompleted(
        string eventId,
        string transactionId,
        Guid paymentId,
        string? subscriptionId,
        string? customerId,
        params string[] priceIds)
    {
        return Event(eventId, "transaction.completed", DateTime.UtcNow, new
        {
            id = transactionId,
            status = "completed",
            origin = "api",
            customer_id = customerId,
            subscription_id = subscriptionId,
            currency_code = "USD",
            custom_data = new Dictionary<string, string> { [PaddlePaymentProvider.PaymentIdKey] = paymentId.ToString() },
            items = priceIds.Select(x => new { price = new { id = x }, quantity = 1 }).ToArray(),
        });
    }

    /// <summary>
    /// <c>transaction.completed</c> of a period Paddle charged by itself (origin <c>subscription_recurring</c>).
    /// </summary>
    public static string Renewal(
        string eventId,
        string transactionId,
        string subscriptionId,
        DateTime periodEndsAt,
        params string[] priceIds)
    {
        return Event(eventId, "transaction.completed", DateTime.UtcNow, new
        {
            id = transactionId,
            status = "completed",
            origin = "subscription_recurring",
            customer_id = "ctm_1",
            subscription_id = subscriptionId,
            currency_code = "USD",
            billing_period = new { starts_at = periodEndsAt.AddMonths(-1), ends_at = periodEndsAt },
            items = priceIds.Select(x => new { price = new { id = x }, quantity = 1 }).ToArray(),
        });
    }

    /// <summary>
    /// <c>transaction.completed</c> of a charge outside the renewals (origin <c>subscription_update</c>): it carries the
    /// subscription's custom_data, i.e. the first checkout's payment id, like the sandbox's.
    /// </summary>
    public static string UpdateCharge(
        string eventId,
        string transactionId,
        string subscriptionId,
        long totalMinorUnits,
        Guid firstPaymentId,
        params string[] priceIds)
    {
        return Event(eventId, "transaction.completed", DateTime.UtcNow, new
        {
            id = transactionId,
            status = "completed",
            origin = "subscription_update",
            customer_id = "ctm_1",
            subscription_id = subscriptionId,
            currency_code = "USD",
            custom_data = new Dictionary<string, string> { [PaddlePaymentProvider.PaymentIdKey] = firstPaymentId.ToString() },
            details = new { totals = new { total = totalMinorUnits.ToString(), subtotal = totalMinorUnits.ToString() } },
            items = priceIds.Select(x => new { price = new { id = x }, quantity = 1 }).ToArray(),
        });
    }

    /// <summary>
    /// <c>adjustment.created</c> / <c>adjustment.updated</c>: a refund, credit or chargeback of a transaction.
    /// </summary>
    public static string Adjustment(
        string eventId,
        string eventType,
        string action,
        string type,
        string status,
        string transactionId,
        string? subscriptionId)
    {
        return Event(eventId, eventType, DateTime.UtcNow, new
        {
            id = $"adj_{eventId}",
            action,
            type,
            status,
            transaction_id = transactionId,
            subscription_id = subscriptionId,
            customer_id = "ctm_1",
            currency_code = "USD",
            totals = new { total = "400", subtotal = "339", tax = "61" },
        });
    }

    public static string SubscriptionEvent(
        string eventId,
        string eventType,
        string subscriptionId,
        string status = "active",
        string? scheduledAction = null,
        string? transactionId = null,
        DateTime? occurredAt = null)
    {
        return Event(eventId, eventType, occurredAt ?? DateTime.UtcNow, new
        {
            id = subscriptionId,
            status,
            customer_id = "ctm_1",
            transaction_id = transactionId,
            scheduled_change = scheduledAction is null
                ? null
                : new { action = scheduledAction, effective_at = DateTime.UtcNow.AddDays(10) },
        });
    }

    public static string Event(string eventId, string eventType, DateTime occurredAt, object data)
    {
        return JsonSerializer.Serialize(new
        {
            event_id = eventId,
            event_type = eventType,
            occurred_at = occurredAt,
            notification_id = $"ntf_{eventId}",
            data,
        });
    }
}
