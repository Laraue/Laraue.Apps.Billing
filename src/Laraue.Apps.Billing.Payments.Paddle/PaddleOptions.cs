using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace Laraue.Apps.Billing.Payments.Paddle;

/// <summary>
/// The <c>Payments:Paddle</c> section. Secrets (<see cref="ApiKey"/>, <see cref="ClientToken"/>,
/// <see cref="WebhookSecret"/>) come from the deployment's secrets, never from a checked-in file.
/// </summary>
public partial class PaddleOptions : IValidatableObject
{
    public const string SectionName = "Payments:Paddle";

    /// <summary>
    /// The only currency the Paddle checkout is set up for: its catalog prices are in USD.
    /// </summary>
    public const string SupportedCurrency = "USD";

    public bool BoardsOnly { get; set; }

    /// <summary>When set, only this owner can start a checkout during the controlled production rollout.</summary>
    public Guid? CheckoutOwnerId { get; set; }

    /// <summary>
    /// Which Paddle environment to talk to. It picks the API address, so sandbox keys can never be
    /// sent to live by a mistyped URL.
    /// </summary>
    [Required]
    public PaddleEnvironment? Environment { get; set; }

    /// <summary>
    /// A server-side API key of the <see cref="Environment"/> (<c>pdl_sdbx_apikey_...</c> or
    /// <c>pdl_live_apikey_...</c>).
    /// </summary>
    [Required]
    public string? ApiKey { get; set; }

    /// <summary>
    /// The client-side token Paddle.js is initialised with. Public by design: the frontend gets it.
    /// </summary>
    [Required]
    public string? ClientToken { get; set; }

    /// <summary>
    /// The secret of the notification destination, used to verify the webhook signature.
    /// </summary>
    [Required]
    public string? WebhookSecret { get; set; }

    /// <summary>
    /// ISO 4217 codes of the currencies the Paddle account charges in. Only <see cref="SupportedCurrency"/> so far.
    /// </summary>
    [Required]
    [MinLength(1)]
    public string[] Currencies { get; set; } = [];

    /// <summary>
    /// Our item id (a tariff, a storage add-on or a token pack) to the Paddle catalog price id it is sold
    /// with. Sandbox and live have different ids, so each environment's configuration has its own map. The keys
    /// are strings because configuration binding cannot fill a dictionary keyed by <see cref="Guid"/>; each must
    /// be a GUID. Read the map through <see cref="ItemPrices"/>.
    /// </summary>
    [Required]
    public Dictionary<string, string> Prices { get; set; } = [];

    /// <summary>
    /// <see cref="Prices"/> by our item id. A key that is not a GUID is left out (and refused by validation).
    /// </summary>
    public IReadOnlyDictionary<Guid, string> ItemPrices => Prices
        .Select(x => (IsGuid: Guid.TryParse(x.Key, out var itemId), ItemId: itemId, PriceId: x.Value))
        .Where(x => x.IsGuid)
        .ToDictionary(x => x.ItemId, x => x.PriceId);

    /// <summary>
    /// How far a webhook's signature timestamp may be from our clock. Paddle's SDKs use five seconds; an older
    /// delivery is refused, Paddle retries it with a fresh signature.
    /// </summary>
    public TimeSpan SignatureTolerance { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The base address of the Paddle API of <see cref="Environment"/>.
    /// </summary>
    public Uri ApiBaseAddress => Environment switch
    {
        PaddleEnvironment.Live => new Uri("https://api.paddle.com/"),
        _ => new Uri("https://sandbox-api.paddle.com/"),
    };

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var currency in Currencies.Where(x => !string.Equals(x, SupportedCurrency, StringComparison.OrdinalIgnoreCase)))
        {
            yield return new ValidationResult(
                $"Currency '{currency}' is not supported by the Paddle provider, only {SupportedCurrency}.",
                [nameof(Currencies)]);
        }

        // A key of the other environment would fail on every call; better to stop at startup.
        var expectedKeyPrefix = Environment == PaddleEnvironment.Live ? "pdl_live_apikey_" : "pdl_sdbx_apikey_";
        if (ApiKey is not null && Environment is not null && !ApiKey.StartsWith(expectedKeyPrefix, StringComparison.Ordinal))
        {
            yield return new ValidationResult(
                $"{nameof(ApiKey)} is not a {Environment} API key: it must start with '{expectedKeyPrefix}'.",
                [nameof(ApiKey)]);
        }

        foreach (var itemId in Prices.Keys.Where(x => !Guid.TryParse(x, out _)))
        {
            yield return new ValidationResult(
                $"The item id '{itemId}' in {nameof(Prices)} is not a GUID.",
                [nameof(Prices)]);
        }

        foreach (var (itemId, priceId) in Prices.Where(x => x.Value is null || !PriceIdPattern().IsMatch(x.Value)))
        {
            yield return new ValidationResult(
                $"The Paddle price id '{priceId}' of item {itemId} is not a price id (pri_ followed by 26 characters).",
                [nameof(Prices)]);
        }

        // A webhook's price id is turned back into our item, which must be unambiguous.
        foreach (var duplicate in Prices.GroupBy(x => x.Value).Where(x => x.Count() > 1))
        {
            yield return new ValidationResult(
                $"The Paddle price id '{duplicate.Key}' is mapped to several items: {string.Join(", ", duplicate.Select(x => x.Key))}.",
                [nameof(Prices)]);
        }

        if (SignatureTolerance <= TimeSpan.Zero)
        {
            yield return new ValidationResult(
                $"{nameof(SignatureTolerance)} must be positive.",
                [nameof(SignatureTolerance)]);
        }
    }

    /// <summary>
    /// Our item id of a Paddle price id, the reverse of <see cref="Prices"/>. Null for a price we do not sell.
    /// </summary>
    public Guid? FindItemId(string priceId)
    {
        foreach (var (itemId, mappedPriceId) in ItemPrices)
        {
            if (mappedPriceId == priceId)
            {
                return itemId;
            }
        }

        return null;
    }

    [GeneratedRegex("^pri_[a-z0-9]{26}$")]
    private static partial Regex PriceIdPattern();
}

public enum PaddleEnvironment
{
    Sandbox,
    Live,
}
