using System.ComponentModel.DataAnnotations;

namespace Laraue.Apps.Billing.DataAccess.Entities;

/// <summary>
/// The provider's own customer that stands for one of our payers (a user), so the payer's next purchases and
/// subscriptions go to the same customer at the provider (e.g. one Paddle customer, one customer portal).
/// </summary>
public class PaymentProviderCustomer
{
    public Guid Id { get; set; }

    /// <summary>
    /// Code of the provider, as in <see cref="Payment.Provider"/>.
    /// </summary>
    [MaxLength(32)]
    public required string Provider { get; set; }

    /// <summary>
    /// Our payer, as in <see cref="Payment.OwnerId"/>. One customer per payer and provider.
    /// </summary>
    public Guid OwnerId { get; set; }

    /// <summary>
    /// The provider's id of the customer; opaque to everything except that provider.
    /// </summary>
    [MaxLength(128)]
    public required string ProviderCustomerId { get; set; }

    public DateTime CreatedAt { get; set; }
}
