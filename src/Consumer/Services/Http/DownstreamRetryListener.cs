using Polly.Retry;
using Polly.Telemetry;

namespace Defra.WasteObligations.Consumer.Services.Http;

internal sealed class DownstreamRetryListener(
    ILogger<DownstreamRetryListener> logger,
    string integration,
    LogLevel level
) : TelemetryListener
{
    public override void Write<TResult, TArgs>(in TelemetryEventArguments<TResult, TArgs> args)
    {
        // The consumer reports terminal failures with the message and acknowledgement context.
        if (args.Arguments is not OnRetryArguments<HttpResponseMessage> retry || !logger.IsEnabled(level))
            return;

        var outcome = retry.Outcome;
        logger.Log(
            level,
            "{Integration} HTTP attempt {Attempt} failed after {DurationMs} ms ({StatusCode}, {ExceptionType}). Retrying in {DelayMs} ms",
            integration,
            retry.AttemptNumber + 1,
            retry.Duration.TotalMilliseconds,
            (int?)outcome.Result?.StatusCode,
            outcome.Exception?.GetType().Name,
            retry.RetryDelay.TotalMilliseconds
        );
    }
}
