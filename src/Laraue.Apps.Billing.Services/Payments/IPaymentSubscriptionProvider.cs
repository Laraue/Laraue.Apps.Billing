namespace Laraue.Apps.Billing.Services.Payments;

/// <summary>
/// A provider that renews plans by itself (e.g. Paddle) also changes what its subscription charges for. Billing decides
/// what a change means (an upgrade now, a downgrade at the end of the period) and tells the provider only which items
/// the subscription has from now on and whether to charge the difference now.
/// </summary>
public interface IPaymentSubscriptionProvider : IPaymentProvider
{
    /// <summary>
    /// What applying <paramref name="change"/> with <see cref="ProviderPlanChange.ChargeNow"/> would charge the customer
    /// now, in minor units of the subscription's currency, tax included; negative for a credit. Nothing is applied.
    /// </summary>
    Task<ProviderChargePreview> PreviewChangeAsync(ProviderPlanChange change, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the subscription's items. With <see cref="ProviderPlanChange.ChargeNow"/> the prorated difference is
    /// charged now and a declined charge leaves the subscription unchanged (the result says so); otherwise nothing is
    /// charged and the next renewal charges the new items.
    /// </summary>
    Task<ProviderPlanChangeResult> ApplyChangeAsync(ProviderPlanChange change, CancellationToken cancellationToken);

    /// <summary>
    /// Stops the subscription at once, so it never charges again (its plan was refunded or charged back).
    /// </summary>
    Task CancelNowAsync(string providerSubscriptionId, CancellationToken cancellationToken);

    /// <summary>
    /// A short-lived link to the provider's page where the customer manages the subscription themselves: cancel or
    /// resume it, change the card, see invoices. A credential: never log it.
    /// </summary>
    Task<string> GetManagementUrlAsync(
        string providerCustomerId,
        string providerSubscriptionId,
        CancellationToken cancellationToken);
}

public sealed record ProviderPlanChange
{
    public required string ProviderSubscriptionId { get; init; }

    /// <summary>
    /// The subscription's items from now on, as our own item ids (tariff and add-on).
    /// </summary>
    public required IReadOnlyList<Guid> ItemIds { get; init; }

    /// <summary>
    /// Charge the prorated difference now (an upgrade), or charge nothing now (a downgrade that waits for the next
    /// renewal, or an upgrade too small to charge).
    /// </summary>
    public required bool ChargeNow { get; init; }
}

/// <param name="ChargeMinorUnits">Charged now, tax included; negative for a credit.</param>
public sealed record ProviderChargePreview(long ChargeMinorUnits, string CurrencyCode);

/// <param name="Applied">Whether the provider changed the subscription.</param>
/// <param name="RefusalCode">The provider's reason when it did not (e.g. a declined card), for the logs.</param>
public sealed record ProviderPlanChangeResult(bool Applied, string? RefusalCode);
