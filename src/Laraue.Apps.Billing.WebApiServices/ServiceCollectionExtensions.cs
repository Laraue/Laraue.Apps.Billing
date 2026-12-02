using Laraue.Apps.Billing.Payments.Paddle;
using Laraue.Apps.Billing.Services;
using Laraue.Apps.Billing.Services.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Laraue.Apps.Billing.WebApiServices;

public static class ServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddWebApiServices(IConfiguration configuration)
        {
            services.AddScoped<ICurrencyRateService, CurrencyRateService>();
            services.AddScoped<ITariffService, TariffService>();
            services.AddScoped<ITokenPackService, TokenPackService>();

            services
                .AddOptions<PaymentRedirectsOptions>()
                .Bind(configuration.GetSection(PaymentRedirectsOptions.SectionName))
                .ValidateDataAnnotations();

            services.AddPaymentServices(configuration);
            services.AddScoped<IPaymentsService, PaymentsService>();

            // Paddle is the only payment provider (BRD-394 decision 15).
            services.AddPaddlePaymentProvider(configuration);

            return services;
        }
    }
}
