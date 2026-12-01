using System.ComponentModel.DataAnnotations;

namespace Laraue.Apps.Billing.DataAccess.Entities;

public class Subscription
{
    public required Guid Id { get; set; }
    
    public ServiceId ServiceId { get; set; }
    public Service? Service { get; set; }
    
    public Guid TariffId { get; set; }
    public Tariff? Tariff { get; set; }
    
    /// <summary>
    /// Use who paid for this subscription.
    /// </summary>
    public Guid OwnerId { get; set; }
    
    /// <summary>
    /// Identifier of the entity that has been paid.
    /// E.g. userId or organizationId.
    /// </summary>
    public Guid PaidEntityId { get; set; }

    /// <summary>
    /// Extra storage on top of the tariff's, paid together with it. Null when none was bought.
    /// </summary>
    public Guid? StorageAddonId { get; set; }
    public StorageAddon? StorageAddon { get; set; }

    public int? Seats { get; set; }
    
    public SubscriptionStatus Status { get; set; }
    
    public DateTime CurrentPeriodStartedAt { get; set; }

    /// <summary>
    /// Null means the subscription never expires on its own (a <see cref="BillingPeriod.Forever"/>
    /// tariff, e.g. Free) - there's nothing to renew, so there's no real date to store here.
    /// </summary>
    public DateTime? CurrentPeriodFinishesAt { get; set; }

    /// <summary>
    /// Code of the provider that renews this plan by itself (e.g. <c>paddle</c>), as in <see cref="Payment.Provider"/>.
    /// Null for a plan paid period by period (the plans paid through Robokassa before it was dropped) and for Free.
    /// </summary>
    [MaxLength(32)]
    public string? Provider { get; set; }

    /// <summary>
    /// The provider's own id of the subscription it renews. Unique per <see cref="Provider"/>; opaque to everything
    /// except that provider.
    /// </summary>
    [MaxLength(128)]
    public string? ProviderSubscriptionId { get; set; }

    /// <summary>
    /// Whether the provider will charge the next period by itself. False once the customer cancelled the
    /// renewal: the plan then runs to <see cref="CurrentPeriodFinishesAt"/> and lapses.
    /// </summary>
    public bool AutoRenews { get; set; }

    /// <summary>
    /// When the provider event last applied to this subscription happened, so an older event that arrives late is
    /// not applied over a newer one.
    /// </summary>
    public DateTime? ProviderUpdatedAt { get; set; }

    /// <summary>
    /// A downgrade waits for the end of the paid period: the plan the next period will be on. The provider already
    /// charges the next renewal for it, and that renewal switches <see cref="TariffId"/>/<see cref="StorageAddonId"/>
    /// to <see cref="ScheduledTariffId"/>/<see cref="ScheduledStorageAddonId"/>.
    /// </summary>
    public bool HasScheduledChange { get; set; }

    public Guid? ScheduledTariffId { get; set; }

    /// <summary>
    /// The add-on of the scheduled plan; null for none (meaningful only while <see cref="HasScheduledChange"/>).
    /// </summary>
    public Guid? ScheduledStorageAddonId { get; set; }
}

public enum SubscriptionStatus
{
    Active,
    Cancelled,
}