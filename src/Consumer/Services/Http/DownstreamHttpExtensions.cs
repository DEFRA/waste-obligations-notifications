using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Telemetry;

namespace Defra.WasteObligations.Consumer.Services.Http;

public static class DownstreamHttpExtensions
{
    public static IHttpClientBuilder ConfigureDownstream<TOptions>(
        this IHttpClientBuilder builder,
        string name,
        bool useProxy,
        bool renewPooledConnections = true
    )
        where TOptions : DownstreamOptions
    {
        builder.ConfigureHttpClient(
            (provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<TOptions>>().Value;
                if (DownstreamOptions.SecureAddress(options.BaseAddress))
                {
                    var address = new UriBuilder(options.BaseAddress);
                    if (!address.Path.EndsWith('/'))
                        address.Path += "/";

                    client.BaseAddress = address.Uri;
                }

                if (client.BaseAddress?.Scheme == "https")
                    client.DefaultRequestVersion = HttpVersion.Version20;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                client.Timeout = Timeout.InfiniteTimeSpan;
            }
        );
        builder.ConfigurePrimaryHttpMessageHandler(() =>
            DownstreamHttpHandler.Create(useProxy, renewPooledConnections)
        );
        return builder.AddDownstreamResilience<TOptions>(name);
    }

    public static IHttpClientBuilder AddDownstreamResilience<TOptions>(this IHttpClientBuilder builder, string name)
        where TOptions : DownstreamOptions
    {
        builder
            .Services.AddOptions<TOptions>()
            .Validate(
                x => x.OnRetrySeverity is LogLevel.None or LogLevel.Debug or LogLevel.Information or LogLevel.Warning,
                $"{name}:OnRetrySeverity must be None, Debug, Information or Warning"
            );

        // HTTP and Polly's default logs can include raw exception messages.
        builder.RemoveAllLoggers();
        builder.AddResilienceHandler(
            name,
            (pipeline, context) =>
            {
                var options = context.ServiceProvider.GetRequiredService<IOptions<TOptions>>().Value;
                var telemetry = new TelemetryOptions { LoggerFactory = NullLoggerFactory.Instance };
                if (options.OnRetrySeverity != LogLevel.None)
                {
                    var logger = context.ServiceProvider.GetRequiredService<ILogger<DownstreamRetryListener>>();
                    telemetry.TelemetryListeners.Add(
                        new DownstreamRetryListener(logger, name, options.OnRetrySeverity)
                    );
                }

                pipeline
                    .ConfigureTelemetry(telemetry)
                    .AddTimeout(options.TotalRequestTimeout)
                    .AddRetry(options.Retry)
                    .AddTimeout(options.AttemptTimeout);
            }
        );

        return builder;
    }
}
