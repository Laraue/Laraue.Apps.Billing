using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Laraue.Apps.Billing.DataAccess;
using Laraue.Apps.Billing.Services;
using Laraue.Apps.Billing.DataAccess.Entities;
using Laraue.Apps.Billing.Services.Payments;
// The generated proto service is also called `PaymentService` - alias it to keep names unambiguous.
using ContractsPaymentService = Laraue.Apps.Billing.Internal.Contracts.PaymentService;

namespace Laraue.Apps.Billing.InternalApiServices;

/// <summary>
/// gRPC-facing adapter over <see cref="ICorePaymentService"/>: translates the wire contract (string
/// ids, proto enums) to the domain types. No business logic and no knowledge of any payment
/// provider. Exceptions of the core service (<see cref="Laraue.Core.Exceptions.Web.BadRequestException"/>)
/// are translated into status codes by <c>Laraue.Grpc.Server</c>'s exception interceptor.
/// </summary>
public sealed class PaymentGrpcService(
    DatabaseContext dbContext,
    ICorePaymentService corePaymentService,
    ISubscriptionChangeService subscriptionChangeService)
    : ContractsPaymentService.PaymentServiceBase
{
    public override Task<Internal.Contracts.CreateCheckoutResponse> CreatePersonalCheckout(
        Internal.Contracts.CreatePersonalCheckoutRequest request,
        ServerCallContext context)
    {
        var userId = GrpcParsing.ParseGuid(request.UserId, nameof(request.UserId));

        return CreateCheckoutAsync(
            context,
            paidEntityId: userId,
            isOrganization: false,
            ownerId: userId,
            request.Kind,
            request.ItemId,
            request.CurrencyCode,
            request.ReturnUrl,
            request.Storage);
    }

    public override Task<Internal.Contracts.CreateCheckoutResponse> CreateOrganizationCheckout(
        Internal.Contracts.CreateOrganizationCheckoutRequest request,
        ServerCallContext context)
    {
        return CreateCheckoutAsync(
            context,
            paidEntityId: GrpcParsing.ParseGuid(request.OrganizationId, nameof(request.OrganizationId)),
            isOrganization: true,
            ownerId: GrpcParsing.ParseGuid(request.UserId, nameof(request.UserId)),
            request.Kind,
            request.ItemId,
            request.CurrencyCode,
            request.ReturnUrl,
            request.Storage);
    }

    private async Task<Internal.Contracts.CreateCheckoutResponse> CreateCheckoutAsync(
        ServerCallContext context,
        Guid paidEntityId,
        bool isOrganization,
        Guid ownerId,
        Internal.Contracts.PaymentItemKind kind,
        string itemId,
        string currencyCode,
        string returnUrl,
        Internal.Contracts.StorageCheckout? storage)
    {
        PaymentCheckout checkout;
        try
        {
            checkout = await corePaymentService.CreateAsync(
                new CreatePaymentRequest
                {
                    ServiceId = GrpcParsing.ReadDomainServiceId(context),
                    Kind = ToDomainKind(kind),
                    ItemId = GrpcParsing.ParseGuid(itemId, nameof(itemId)),
                    PaidEntityId = paidEntityId,
                    IsOrganization = isOrganization,
                    OwnerId = ownerId,
                    CurrencyCode = currencyCode,
                    ReturnUrl = string.IsNullOrEmpty(returnUrl) ? null : returnUrl,
                    StorageAddonId = string.IsNullOrEmpty(storage?.AddonId)
                        ? null
                        : GrpcParsing.ParseGuid(storage.AddonId, nameof(storage.AddonId)),
                    StorageUsageBytes = storage is { HasUsageBytes: true } ? storage.UsageBytes : null,
                },
                context.CancellationToken);
        }
        catch (StorageOverLimitException ex)
        {
            // An expected answer, not an error: the caller tells the customer how much to delete.
            return new Internal.Contracts.CreateCheckoutResponse
            {
                StorageOverLimit = new Internal.Contracts.StorageOverLimit
                {
                    UsageBytes = ex.UsageBytes,
                    QuotaBytes = ex.QuotaBytes,
                },
            };
        }

        return new Internal.Contracts.CreateCheckoutResponse
        {
            PaymentId = checkout.PaymentId.ToString(),
            Url = checkout.Url,
        };
    }

    public override Task<Internal.Contracts.ChangeSubscriptionResponse> ChangePersonalSubscription(
        Internal.Contracts.ChangePersonalSubscriptionRequest request,
        ServerCallContext context)
        => ChangeAsync(context, ToPersonalChange(request, context), preview: false);

    public override Task<Internal.Contracts.ChangeSubscriptionResponse> ChangeOrganizationSubscription(
        Internal.Contracts.ChangeOrganizationSubscriptionRequest request,
        ServerCallContext context)
        => ChangeAsync(context, ToOrganizationChange(request, context), preview: false);

    public override Task<Internal.Contracts.ChangeSubscriptionResponse> PreviewPersonalSubscriptionChange(
        Internal.Contracts.ChangePersonalSubscriptionRequest request,
        ServerCallContext context)
        => ChangeAsync(context, ToPersonalChange(request, context), preview: true);

    public override Task<Internal.Contracts.ChangeSubscriptionResponse> PreviewOrganizationSubscriptionChange(
        Internal.Contracts.ChangeOrganizationSubscriptionRequest request,
        ServerCallContext context)
        => ChangeAsync(context, ToOrganizationChange(request, context), preview: true);

    public override Task<Internal.Contracts.ManagementUrlResponse> GetPersonalManagementUrl(
        Internal.Contracts.GetPersonalManagementUrlRequest request,
        ServerCallContext context)
        => GetManagementUrlAsync(context, GrpcParsing.ParseGuid(request.UserId, nameof(request.UserId)));

    public override Task<Internal.Contracts.ManagementUrlResponse> GetOrganizationManagementUrl(
        Internal.Contracts.GetOrganizationManagementUrlRequest request,
        ServerCallContext context)
        => GetManagementUrlAsync(context, GrpcParsing.ParseGuid(request.OrganizationId, nameof(request.OrganizationId)));

    private async Task<Internal.Contracts.ManagementUrlResponse> GetManagementUrlAsync(ServerCallContext context, Guid paidEntityId)
    {
        var url = await subscriptionChangeService.GetManagementUrlAsync(
            GrpcParsing.ReadDomainServiceId(context),
            paidEntityId,
            context.CancellationToken);

        return new Internal.Contracts.ManagementUrlResponse { Url = url ?? string.Empty };
    }

    private static ChangeSubscriptionRequest ToPersonalChange(
        Internal.Contracts.ChangePersonalSubscriptionRequest request,
        ServerCallContext context) => new()
    {
        ServiceId = GrpcParsing.ReadDomainServiceId(context),
        PaidEntityId = GrpcParsing.ParseGuid(request.UserId, nameof(request.UserId)),
        IsOrganization = false,
        TariffId = GrpcParsing.ParseGuid(request.TariffId, nameof(request.TariffId)),
        StorageAddonId = ParseAddonId(request.Storage),
        StorageUsageBytes = request.Storage is { HasUsageBytes: true } ? request.Storage.UsageBytes : null,
    };

    private static ChangeSubscriptionRequest ToOrganizationChange(
        Internal.Contracts.ChangeOrganizationSubscriptionRequest request,
        ServerCallContext context) => new()
    {
        ServiceId = GrpcParsing.ReadDomainServiceId(context),
        PaidEntityId = GrpcParsing.ParseGuid(request.OrganizationId, nameof(request.OrganizationId)),
        IsOrganization = true,
        TariffId = GrpcParsing.ParseGuid(request.TariffId, nameof(request.TariffId)),
        StorageAddonId = ParseAddonId(request.Storage),
        StorageUsageBytes = request.Storage is { HasUsageBytes: true } ? request.Storage.UsageBytes : null,
    };

    private static Guid? ParseAddonId(Internal.Contracts.StorageCheckout? storage)
        => string.IsNullOrEmpty(storage?.AddonId) ? null : GrpcParsing.ParseGuid(storage.AddonId, nameof(storage.AddonId));

    private async Task<Internal.Contracts.ChangeSubscriptionResponse> ChangeAsync(
        ServerCallContext context,
        ChangeSubscriptionRequest request,
        bool preview)
    {
        // The change locks the paid entity and writes several rows: one transaction, committed here.
        var result = await dbContext.Database.InTransactionAsync(
            () => preview
                ? subscriptionChangeService.PreviewAsync(request, context.CancellationToken)
                : subscriptionChangeService.ChangeAsync(request, context.CancellationToken),
            context.CancellationToken);

        var response = new Internal.Contracts.ChangeSubscriptionResponse
        {
            Outcome = result.Outcome switch
            {
                SubscriptionChangeOutcome.Applied => Internal.Contracts.SubscriptionChangeOutcome.Applied,
                SubscriptionChangeOutcome.Scheduled => Internal.Contracts.SubscriptionChangeOutcome.Scheduled,
                SubscriptionChangeOutcome.Unchanged => Internal.Contracts.SubscriptionChangeOutcome.Unchanged,
                _ => Internal.Contracts.SubscriptionChangeOutcome.Refused,
            },
            ChargedMinorUnits = result.ChargedMinorUnits,
            CurrencyCode = result.CurrencyCode ?? string.Empty,
            Refusal = result.Refusal switch
            {
                SubscriptionChangeRefusal.ItemNotForSale => Internal.Contracts.SubscriptionChangeRefusal.ItemNotForSale,
                SubscriptionChangeRefusal.NoRenewingPlan => Internal.Contracts.SubscriptionChangeRefusal.NoRenewingPlan,
                SubscriptionChangeRefusal.RenewalCancelled => Internal.Contracts.SubscriptionChangeRefusal.RenewalCancelled,
                SubscriptionChangeRefusal.StorageOverLimit => Internal.Contracts.SubscriptionChangeRefusal.StorageOverLimit,
                SubscriptionChangeRefusal.ProviderRefused => Internal.Contracts.SubscriptionChangeRefusal.ProviderRefused,
                _ => Internal.Contracts.SubscriptionChangeRefusal.Unspecified,
            },
        };

        if (result.EffectiveAt is { } effectiveAt)
        {
            response.EffectiveAt = Timestamp.FromDateTime(DateTime.SpecifyKind(effectiveAt, DateTimeKind.Utc));
        }

        if (result is { StorageUsageBytes: { } usage, StorageQuotaBytes: { } quota })
        {
            response.StorageOverLimit = new Internal.Contracts.StorageOverLimit { UsageBytes = usage, QuotaBytes = quota };
        }

        return response;
    }

    private static PaymentKind ToDomainKind(Internal.Contracts.PaymentItemKind kind) => kind switch
    {
        Internal.Contracts.PaymentItemKind.Subscription => PaymentKind.Subscription,
        Internal.Contracts.PaymentItemKind.TokenPack => PaymentKind.TokenPack,
        _ => throw new RpcException(new Status(StatusCode.InvalidArgument, $"Unknown item kind '{kind}'.")),
    };
}
