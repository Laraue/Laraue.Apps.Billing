using Laraue.Apps.Billing.DataAccess;
using Laraue.Apps.Billing.DataAccess.Entities;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Billing.Services.Payments;

/// <summary>
/// Which tariffs a service sells to a user or an organization. Shared by the checkout and the plan change, so a
/// service is added in one place ("Adding a product" in AGENTS.md).
/// </summary>
internal static class SaleableTariffs
{
    /// <summary>
    /// Whether <paramref name="tariffId"/> is a tariff of the service for that kind of payer: a team tariff for an
    /// organization, a personal one for a user. Says nothing about whether it is active or paid.
    /// </summary>
    public static async Task<bool> BelongsToServiceAsync(
        DatabaseContext context,
        ServiceId serviceId,
        bool isOrganization,
        Guid tariffId,
        CancellationToken cancellationToken)
    {
        return serviceId switch
        {
            ServiceId.LaraueBoards when isOrganization => await context.LaraueBoardsTeamTariffs
                .AnyAsync(x => x.Id == tariffId, cancellationToken),
            ServiceId.LaraueBoards => await context.LaraueBoardsPersonalTariffs
                .AnyAsync(x => x.Id == tariffId, cancellationToken),
            ServiceId.MarkdownTranslator when !isOrganization => await context.MarkdownTranslatorPersonalTariffs
                .AnyAsync(x => x.Id == tariffId, cancellationToken),
            _ => false,
        };
    }
}
