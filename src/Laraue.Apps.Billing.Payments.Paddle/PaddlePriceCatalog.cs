using Laraue.Apps.Billing.DataAccess;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.Payments.Paddle.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Laraue.Apps.Billing.Payments.Paddle;

/// <summary>
/// Which Paddle catalog price each item we sell is charged with (<see cref="PaddleOptions.Prices"/>). Our own tables
/// stay the source of truth for the amount: the Paddle price is created by hand with the same USD amount.
/// </summary>
public interface IPaddlePriceCatalog
{
    /// <summary>
    /// The Paddle price id of a tariff, storage add-on or token pack. Throws for an item without one: a
    /// configuration error, which <see cref="FindMissingPricesAsync"/> reports before any customer runs into it.
    /// </summary>
    string GetPriceId(Guid itemId);

    /// <summary>
    /// The items on sale that have no Paddle price: every active paid tariff, active storage add-on and active
    /// token pack, for the configured service scope. Empty when the configuration is complete.
    /// </summary>
    Task<IReadOnlyList<PaddleUnpricedItem>> FindMissingPricesAsync(CancellationToken cancellationToken);
}

/// <summary>
/// An item on sale without a Paddle price.
/// </summary>
public sealed record PaddleUnpricedItem(PaddleItemKind Kind, Guid Id, string Title);

public enum PaddleItemKind
{
    Tariff,
    StorageAddon,
    TokenPack,
}

public class PaddlePriceCatalog(DatabaseContext context, IOptions<PaddleOptions> options) : IPaddlePriceCatalog
{
    public string GetPriceId(Guid itemId)
    {
        return options.Value.ItemPrices.TryGetValue(itemId, out var priceId)
            ? priceId
            : throw new InvalidOperationException(string.Format(Errors.PriceNotMapped, itemId));
    }

    public async Task<IReadOnlyList<PaddleUnpricedItem>> FindMissingPricesAsync(CancellationToken cancellationToken)
    {
        var activeTariffs = context.Tariffs.Where(x => x.IsActive && !x.IsFree);
        var activeAddons = context.StorageAddons.Where(x => x.IsActive);
        if (options.Value.ValidateBoardsCatalogOnly)
        {
            activeTariffs = activeTariffs.Where(x => context.LaraueBoardsPersonalTariffs.Any(p => p.Id == x.Id)
                || context.LaraueBoardsTeamTariffs.Any(t => t.Id == x.Id));
            activeAddons = activeAddons.Where(x => x.ServiceId == ServiceId.LaraueBoards);
        }

        var tariffs = await activeTariffs
            .Select(x => new PaddleUnpricedItem(PaddleItemKind.Tariff, x.Id, x.Title))
            .ToListAsync(cancellationToken);

        var storageAddons = await activeAddons
            .Select(x => new PaddleUnpricedItem(PaddleItemKind.StorageAddon, x.Id, x.Title))
            .ToListAsync(cancellationToken);

        var tokenPacks = await context.TokenPacks
            .Where(x => x.IsActive)
            .Select(x => new PaddleUnpricedItem(PaddleItemKind.TokenPack, x.Id, x.Title))
            .ToListAsync(cancellationToken);

        var prices = options.Value.ItemPrices;

        return tariffs
            .Concat(storageAddons)
            .Concat(tokenPacks)
            .Where(x => !prices.ContainsKey(x.Id))
            .ToList();
    }
}
