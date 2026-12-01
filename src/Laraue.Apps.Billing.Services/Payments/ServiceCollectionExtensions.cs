using Laraue.Apps.Billing.Services.Metrics;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.DateTime.Services.Impl;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Laraue.Apps.Billing.Services.Payments;

public static class ServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the provider-agnostic payment services. A host also registers the provider it
        /// uses, e.g. <c>AddPaddlePaymentProvider</c>, and sets <c>Payments:DefaultProvider</c>.
        /// </summary>
        public IServiceCollection AddPaymentServices(IConfiguration configuration)
        {
            services.TryAddSingleton<IDateTimeProvider, DateTimeProvider>();
            services.AddBillingMetrics();

            services
                .AddOptions<PaymentsOptions>()
                .Bind(configuration.GetSection(PaymentsOptions.SectionName))
                .ValidateDataAnnotations();

            services.TryAddScoped<IStorageQuotaService, StorageQuotaService>();
            // Scoped like the providers it holds: a provider may depend on scoped or transient services (e.g. a typed
            // HTTP client), which a singleton would capture.
            services.TryAddScoped<IPaymentProviderRegistry, PaymentProviderRegistry>();
            services.TryAddScoped<IPaymentFulfillment, PaymentFulfillmentService>();
            services.TryAddScoped<IProviderSubscriptionEvents, ProviderSubscriptionEvents>();
            services.TryAddScoped<ISubscriptionChangeService, SubscriptionChangeService>();
            services.TryAddScoped<ICorePaymentService, CorePaymentService>();

            return services;
        }
    }
}
