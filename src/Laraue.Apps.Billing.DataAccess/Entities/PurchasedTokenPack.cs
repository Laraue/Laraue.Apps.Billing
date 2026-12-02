namespace Laraue.Apps.Billing.DataAccess.Entities;

public class PurchasedTokenPack
{
    public Guid Id { get; set; }
    
    public Guid PaidEntityId { get; set; }
    
    public Guid TokenPackId { get; set; }
    public TokenPack? TokenPack { get; set; }
    
    public DateTime PurchasedAt { get; set; }

    /// <summary>
    /// The payment the pack was bought with, so a refund of that payment finds it. Null for packs bought before
    /// it was recorded.
    /// </summary>
    public Guid? PaymentId { get; set; }
    public DateTime ExpiredAt { get; set; }
}