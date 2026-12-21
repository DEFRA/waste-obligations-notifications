using Defra.WasteObligations.Consumer.Consumers;
using Defra.WasteObligations.Consumer.Services.Http;
using Microsoft.Extensions.Options;

namespace Defra.WasteObligations.Consumer.Services.WasteObligations;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddWasteObligationsClient(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        services
            .AddOptions<WasteObligationsOptions>()
            .Bind(configuration.GetSection(WasteObligationsOptions.SectionName))
            // Disabled analytics must permit empty read credentials; validate enabled access below.
            .Validate<IOptions<AnalyticsEventConsumerOptions>>(
                (options, analytics) => !analytics.Value.ProcessingEnabled || options.HasReadAccess,
                "Waste Obligations read access requires HTTPS or loopback HTTP and configured Basic credentials when analytics processing is enabled"
            )
            .ValidateOnStart();

        services
            .AddHttpClient<IWasteObligationsClient, WasteObligationsClient>(
                (provider, client) =>
                {
                    var options = provider.GetRequiredService<IOptions<WasteObligationsOptions>>().Value;
                    if (options.HasReadAccess)
                    {
                        var address = new UriBuilder(options.BaseAddress);
                        if (!address.Path.EndsWith('/'))
                            address.Path += "/";

                        client.BaseAddress = address.Uri;
                    }

                    client.Timeout = Timeout.InfiniteTimeSpan;
                }
            )
            .ConfigurePrimaryHttpMessageHandler(() => DownstreamHttpHandler.Create(useProxy: false))
            .AddDownstreamResilience<WasteObligationsOptions>(WasteObligationsOptions.SectionName);

        return services;
    }
}
