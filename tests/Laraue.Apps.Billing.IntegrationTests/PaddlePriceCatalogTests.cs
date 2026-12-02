using Laraue.Apps.Billing.DataAccess.Data;
using Laraue.Apps.Billing.IntegrationTests.Infrastructure;
using Laraue.Apps.Billing.Payments.Paddle;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Laraue.Apps.Billing.IntegrationTests;

public class PaddlePriceCatalogTests(WebApiTestHost host) : BillingIntegrationTest(host)
{
    private static readonly Guid PersonalPlusTariffId = new("e8e4b409-366d-4803-b116-76c1a4a6c8f1");
    private static readonly Guid PersonalFreeTariffId = new("bd5f3457-601d-4ef1-92b2-47353f6b5a8f");
    private static readonly Guid Addon10GbId = StorageAddonsData.Addons[0].Id;
    private static readonly Guid SmallTokenPackId = TokenPacksData.Packs[0].Id;

    private PaddlePriceCatalog CreateCatalog(Dictionary<Guid, string> prices, bool validateBoardsCatalogOnly = false) => new(
        Context,
        Options.Create(new PaddleOptions { ValidateBoardsCatalogOnly = validateBoardsCatalogOnly, Prices = prices.ToDictionary(x => x.Key.ToString(), x => x.Value) }));

    /// <summary>
    /// A price id for every tariff, add-on and pack in the database, sold or not.
    /// </summary>
    private async Task<Dictionary<Guid, string>> PriceEverythingAsync()
    {
        var ids = (await Context.Tariffs.Select(x => x.Id).ToListAsync())
            .Concat(await Context.StorageAddons.Select(x => x.Id).ToListAsync())
            .Concat(await Context.TokenPacks.Select(x => x.Id).ToListAsync());

        return ids.ToDictionary(x => x, x => $"pri_{x:N}"[..30]);
    }

    [Fact]
    public async Task FindMissingPrices_ShouldFindNothing_WhenEveryItemHasAPrice()
    {
        var catalog = CreateCatalog(await PriceEverythingAsync());

        Assert.Empty(await catalog.FindMissingPricesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FindMissingPrices_ShouldNameEachItemOnSaleWithoutAPrice_Always()
    {
        var prices = await PriceEverythingAsync();
        prices.Remove(PersonalPlusTariffId);
        prices.Remove(Addon10GbId);
        prices.Remove(SmallTokenPackId);

        var missing = await CreateCatalog(prices).FindMissingPricesAsync(CancellationToken.None);

        Assert.Equal(3, missing.Count);
        Assert.Contains(new PaddleUnpricedItem(PaddleItemKind.Tariff, PersonalPlusTariffId, "Plus"), missing);
        Assert.Contains(new PaddleUnpricedItem(PaddleItemKind.StorageAddon, Addon10GbId, "+10 GB"), missing);
        Assert.Contains(new PaddleUnpricedItem(PaddleItemKind.TokenPack, SmallTokenPackId, "Small"), missing);
    }

    [Fact]
    public async Task FindMissingPrices_ShouldNotAskForAPrice_WhenTheTariffIsFree()
    {
        var prices = await PriceEverythingAsync();
        prices.Remove(PersonalFreeTariffId);

        Assert.Empty(await CreateCatalog(prices).FindMissingPricesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ValidationForBoards_ShouldRequireAllEightBoardsPrices()
    {
        var missing = await CreateCatalog([], validateBoardsCatalogOnly: true).FindMissingPricesAsync(CancellationToken.None);
        Assert.Equal(3, missing.Count(x => x.Kind == PaddleItemKind.Tariff));
        Assert.Equal(2, missing.Count(x => x.Kind == PaddleItemKind.StorageAddon));
        Assert.Equal(3, missing.Count(x => x.Kind == PaddleItemKind.TokenPack));
        Assert.DoesNotContain(missing, x => x.Title == "Pro");
    }

    [Fact]
    public void GetPriceId_ShouldReturnTheConfiguredPrice_WhenTheItemHasOne()
    {
        var catalog = CreateCatalog(new Dictionary<Guid, string> { [PersonalPlusTariffId] = "pri_plus" });

        Assert.Equal("pri_plus", catalog.GetPriceId(PersonalPlusTariffId));
    }

    [Fact]
    public void GetPriceId_ShouldThrow_WhenTheItemHasNoPrice()
    {
        var catalog = CreateCatalog([]);

        Assert.Throws<InvalidOperationException>(() => catalog.GetPriceId(PersonalPlusTariffId));
    }
}
