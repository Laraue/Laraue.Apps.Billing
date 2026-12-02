using System.Net.Http.Headers;
using Laraue.Apps.Billing.Services.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Laraue.Apps.Billing.Payments.Paddle;

public static class ServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Binds <c>Payments:Paddle</c> (<see cref="PaddleOptions"/>, validated on first use) and registers the Paddle
        /// API client and the price catalog, without making Paddle a payment provider.
        /// </summary>
        public IServiceCollection AddPaddle(IConfiguration configuration)
        {
            var section = configuration.GetSection(PaddleOptions.SectionName);
            var optionsBuilder = services.AddOptions<PaddleOptions>();
            if (section.GetValue<PaddleEnvironment?>(nameof(PaddleOptions.Environment)) == PaddleEnvironment.Sandbox)
            {
                optionsBuilder.Bind(configuration.GetSection("Payments:PaddleSandbox"));
            }
            optionsBuilder.Bind(section).ValidateDataAnnotations();

            services
                .AddHttpClient<IPaddleApiClient, PaddleApiClient>((serviceProvider, client) =>
                {
                    var options = serviceProvider.GetRequiredService<IOptions<PaddleOptions>>().Value;

                    client.BaseAddress = options.ApiBaseAddress;
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
                    client.DefaultRequestHeaders.Add("Paddle-Version", PaddleApiClient.ApiVersion);
                });

            services.AddScoped<IPaddlePriceCatalog, PaddlePriceCatalog>();

            return services;
        }

        /// <summary>
        /// Registers Paddle as a payment provider (<see cref="AddPaddle"/> plus the provider), and checks at start
        /// that every item on sale has a Paddle price.
        /// </summary>
        public IServiceCollection AddPaddlePaymentProvider(IConfiguration configuration)
        {
            if (!configuration.GetValue<bool>("Payments:Paddle:Enabled"))
            {
                return services;
            }

            services.AddPaddle(configuration);
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IPaymentProvider, PaddlePaymentProvider>());
            services.AddHostedService<PaddlePriceCheck>();

            return services;
        }
    }
}
