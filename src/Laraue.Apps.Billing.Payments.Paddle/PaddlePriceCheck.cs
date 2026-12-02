using Laraue.Apps.Billing.Payments.Paddle.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Laraue.Apps.Billing.Payments.Paddle;

/// <summary>
/// Stops a host that registers Paddle when an item on sale has no Paddle price, so a missing price is found at
/// deploy time rather than by a customer at checkout. Runs when the host starts, after its migrations.
/// </summary>
public sealed class PaddlePriceCheck(
    IServiceScopeFactory scopeFactory,
    ILogger<PaddlePriceCheck> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IPaddlePriceCatalog>();

        var missing = await catalog.FindMissingPricesAsync(cancellationToken);
        if (missing.Count == 0)
        {
            logger.LogInformation("Every item on sale has a Paddle price");
            return;
        }

        var items = string.Join(", ", missing.Select(x => $"{x.Kind} '{x.Title}' {x.Id}"));

        logger.LogError("Items on sale without a Paddle price, the host will not start: {Items}", items);

        throw new InvalidOperationException(string.Format(Errors.PricesMissing, items));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
