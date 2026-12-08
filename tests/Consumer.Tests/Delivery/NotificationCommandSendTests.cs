using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using Defra.WasteObligations.Consumer.Commands;
using Defra.WasteObligations.Consumer.Data;
using Defra.WasteObligations.Consumer.Delivery;
using Defra.WasteObligations.Consumer.Startup;
using Defra.WasteObligations.Consumer.Utils.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using NSubstitute;

namespace Defra.WasteObligations.Consumer.Tests.Delivery;

public sealed class NotificationCommandSendTests : IDisposable
{
    private const string QueueUrl = "commands.fifo";
    private const string Reference = "v1:82334b5671ae90cb56279cc2a9924a629589f6b31ef04a870af3c0a01a2fa095";
    private const string PrivateValues = "private-key recipient@example.com private-body template-1";
    private readonly ServiceProvider _metricServices = new ServiceCollection()
        .AddNotificationCommandMetrics()
        .BuildServiceProvider();

    public void Dispose() => _metricServices.Dispose();

    [Fact]
    public async Task WhenClaimAndSendSucceed_ShouldRecordAcceptanceBeforeDeletingAndExcludePrivateDataFromLogs()
    {
        var sqs = Sqs();
        var store = Store();
        var notify = Notify();
        var logger = new RecordingLogger();
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sqs.DeleteMessageAsync(QueueUrl, "receipt", Arg.Any<CancellationToken>())
            .Returns(new DeleteMessageResponse())
            .AndDoes(_ => deleted.TrySetResult());
        using var consumer = Consumer(sqs, store, notify, logger);

        await consumer.StartAsync(TestContext.Current.CancellationToken);
        await deleted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await consumer.StopAsync(TestContext.Current.CancellationToken);

        Received.InOrder(() =>
        {
            store.Claim(Arg.Any<NotificationCommand>(), Arg.Any<string>(), 90, Arg.Any<CancellationToken>());
            notify.Send(
                Arg.Is<NotificationCommand>(command => command.EmailAddress == "recipient@example.com"),
                Reference,
                Arg.Any<CancellationToken>()
            );
            store.RecordAcceptance(
                Arg.Any<NotificationCommand>(),
                Arg.Any<string>(),
                Arg.Any<NotifyAcceptance>(),
                Arg.Any<CancellationToken>()
            );
            sqs.DeleteMessageAsync(QueueUrl, "receipt", Arg.Any<CancellationToken>());
        });
        foreach (var value in PrivateValues.Split(' '))
            Assert.DoesNotContain(value, string.Join('\n', logger.Messages), StringComparison.Ordinal);
        await sqs.Received()
            .ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(request => request.VisibilityTimeout == 120),
                Arg.Any<CancellationToken>()
            );
        var claimOwner = store.ReceivedCalls().Single(call => call.GetMethodInfo().Name == "Claim").GetArguments()[1];
        var acceptanceOwner = store
            .ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == "RecordAcceptance")
            .GetArguments()[1];
        Assert.Equal(claimOwner, acceptanceOwner);
        Assert.True(Guid.TryParse((string)claimOwner!, out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WhenNotifyConfirmsAfterTimeoutLeaseBudgetOrShutdown_ShouldPreserveAcceptance(
        bool expireLease,
        bool shutdown
    )
    {
        var sqs = Sqs();
        var store = Store();
        var notify = Notify();
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        notify
            .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                sending.TrySetResult();
                if (shutdown)
                    await release.Task;
                else
                    await Task.Delay(expireLease ? 6100 : 1200, TestContext.Current.CancellationToken);
                Assert.True(call.Arg<CancellationToken>().IsCancellationRequested);

                return Acceptance();
            });
        store
            .RecordAcceptance(
                Arg.Any<NotificationCommand>(),
                Arg.Any<string>(),
                Arg.Any<NotifyAcceptance>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                Assert.False(call.Arg<CancellationToken>().IsCancellationRequested);
                recorded.TrySetResult();

                return true;
            });
        sqs.DeleteMessageAsync(QueueUrl, "receipt", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Assert.True(recorded.Task.IsCompletedSuccessfully);
                deleted.TrySetResult();

                return new DeleteMessageResponse();
            });
        using var consumer = Consumer(
            sqs,
            store,
            notify,
            new RecordingLogger(),
            new()
            {
                QueueUrl = QueueUrl,
                EmailDeliveryCutoverUtc = "2026-09-29T00:00:00Z",
                EvidenceDigestSecret = "test-secret",
                RecipientLaneSecret = "test-lane",
                WaitTimeSeconds = 0,
                ReceiveTimeoutSeconds = 1,
                CommandLeaseSeconds = 5,
                VisibilityTimeoutSeconds = 6,
                ClaimTimeoutSeconds = 1,
                NotifyTimeoutSeconds = 1,
                AcceptanceTimeoutSeconds = 1,
                DeleteTimeoutSeconds = 1,
                SafetyHeadroomSeconds = 1,
            }
        );

        await consumer.StartAsync(TestContext.Current.CancellationToken);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (shutdown)
        {
            var stopping = consumer.StopAsync(TestContext.Current.CancellationToken);
            release.TrySetResult();
            await stopping;
            Assert.True(recorded.Task.IsCompletedSuccessfully);
        }
        else
        {
            await deleted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await consumer.StopAsync(TestContext.Current.CancellationToken);
        }

        await notify.Received(1).Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sqs.Received(shutdown ? 0 : 1).DeleteMessageAsync(QueueUrl, "receipt", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(DeliveryClaimResult.ActiveClaim)]
    [InlineData(DeliveryClaimResult.Conflict)]
    [InlineData(DeliveryClaimResult.Unavailable)]
    public async Task WhenClaimIsUnavailable_ShouldNeitherSendNorDelete(DeliveryClaimResult claim)
    {
        var sqs = Sqs();
        var store = Store();
        store
            .Claim(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(claim);
        var notify = Notify();
        var logger = new RecordingLogger();
        using var consumer = Consumer(sqs, store, notify, logger);

        await RunUntilRetryWarning(consumer, logger);

        var reason = claim switch
        {
            DeliveryClaimResult.Conflict => "conflict",
            DeliveryClaimResult.ActiveClaim => "active-claim",
            _ => "store-error",
        };
        Assert.Contains(logger.Messages, message => message.Contains(reason, StringComparison.Ordinal));
        Assert.Empty(logger.Exceptions);

        await notify
            .DidNotReceive()
            .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sqs.DidNotReceive()
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("send")]
    [InlineData("persistence")]
    [InlineData("ownership")]
    public async Task WhenSendOrAcceptanceFails_ShouldWarnAndLeaveMessageWithSafeDependencyDetails(string failure)
    {
        var sqs = Sqs();
        var store = Store();
        var notify = Notify();
        if (failure == "send")
            notify
                .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<NotifyAcceptance>(new InvalidOperationException(PrivateValues)));
        if (failure == "persistence")
            store
                .RecordAcceptance(
                    Arg.Any<NotificationCommand>(),
                    Arg.Any<string>(),
                    Arg.Any<NotifyAcceptance>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(Task.FromException<bool>(new InvalidOperationException(PrivateValues)));
        if (failure == "ownership")
            store
                .RecordAcceptance(
                    Arg.Any<NotificationCommand>(),
                    Arg.Any<string>(),
                    Arg.Any<NotifyAcceptance>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(false);
        var logger = new RecordingLogger();
        using var consumer = Consumer(sqs, store, notify, logger);

        await RunUntilRetryWarning(consumer, logger);

        var reason = failure switch
        {
            "send" => "notify-indeterminate",
            "persistence" => "store-error",
            _ => "ownership-lost",
        };
        Assert.Contains(logger.Messages, message => message.Contains(reason, StringComparison.Ordinal));
        if (failure != "ownership")
            Assert.Contains(
                logger.Messages,
                message => message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal)
            );
        Assert.Empty(logger.Exceptions);

        await sqs.DidNotReceive()
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.DoesNotContain(PrivateValues, string.Join('\n', logger.Messages), StringComparison.Ordinal);
        Assert.DoesNotContain(
            logger.Exceptions,
            exception => exception.ToString().Contains(PrivateValues, StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenStoreOrUnexpectedCodeFails_ShouldWarnWithFixedReasonAndOriginalTypeWithoutPrivateDetails(
        bool storeError
    )
    {
        var sqs = Sqs();
        var store = Store();
        var notify = Notify();
        var metrics = Substitute.For<INotificationCommandMetrics>();
        if (storeError)
            store
                .Claim(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<DeliveryClaimResult>(new MongoException(PrivateValues)));
        else
            metrics
                .When(instrumentation => instrumentation.RecordReceived(Arg.Any<string>()))
                .Do(_ => throw new NullReferenceException(PrivateValues));
        var logger = new RecordingLogger();
        using var consumer = Consumer(sqs, store, notify, logger, metrics: metrics);

        await RunUntilRetryWarning(consumer, logger);

        Assert.Contains(
            logger.Messages,
            message =>
                message.Contains(
                    storeError ? "store-error (MongoException)" : "unexpected-error (NullReferenceException)",
                    StringComparison.Ordinal
                )
        );
        Assert.Empty(logger.Exceptions);
        foreach (var value in PrivateValues.Split(' '))
            Assert.DoesNotContain(value, string.Join(' ', logger.Messages), StringComparison.Ordinal);
        await notify
            .DidNotReceive()
            .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sqs.DidNotReceive()
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenDeleteFailsAfterAcceptance_ShouldDeleteTerminalRedeliveryWithoutSendingAgain()
    {
        var sqs = Sqs();
        sqs.ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromResult(new ReceiveMessageResponse { Messages = [Message()] }),
                _ => Task.FromResult(new ReceiveMessageResponse { Messages = [Message()] }),
                call => Wait(call.Arg<CancellationToken>())
            );
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sqs.DeleteMessageAsync(QueueUrl, "receipt", Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromException<DeleteMessageResponse>(new InvalidOperationException("Delete failed")),
                _ =>
                {
                    deleted.TrySetResult();
                    return Task.FromResult(new DeleteMessageResponse());
                }
            );
        var store = Store();
        store
            .Claim(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(DeliveryClaimResult.Claimed, DeliveryClaimResult.TerminalDuplicate);
        var notify = Notify();
        using var consumer = Consumer(sqs, store, notify, new RecordingLogger());

        await consumer.StartAsync(TestContext.Current.CancellationToken);
        await deleted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await consumer.StopAsync(TestContext.Current.CancellationToken);

        await notify.Received(1).Send(Arg.Any<NotificationCommand>(), Reference, Arg.Any<CancellationToken>());
        await store
            .Received(1)
            .RecordAcceptance(
                Arg.Any<NotificationCommand>(),
                Arg.Any<string>(),
                Arg.Any<NotifyAcceptance>(),
                Arg.Any<CancellationToken>()
            );
        var owners = store
            .ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == "Claim")
            .Select(call => call.GetArguments()[1])
            .ToArray();
        Assert.NotEqual(owners[0], owners[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenNotifyTimesOutOrHostStops_ShouldCancelActualRequestAndNeverDelete(bool shutdown)
    {
        using var measurements = new RecordingMeasurements();
        var sqs = Sqs();
        var store = Store();
        var notify = Notify();
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = false;
        notify
            .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                sending.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    throw;
                }

                return Acceptance();
            });
        var logger = new RecordingLogger();
        using var consumer = Consumer(
            sqs,
            store,
            notify,
            logger,
            new()
            {
                QueueUrl = QueueUrl,
                EmailDeliveryCutoverUtc = "2026-09-29T00:00:00Z",
                EvidenceDigestSecret = "test-secret",
                RecipientLaneSecret = "test-lane",
                NotifyTimeoutSeconds = 1,
            },
            measurements.Instrumentation
        );

        await consumer.StartAsync(TestContext.Current.CancellationToken);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (!shutdown)
            await logger.RetryWarning.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await consumer.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            1,
            Assert
                .Single(measurements.Events, measurement => measurement.Name == "NotificationCommandNotifySendFailure")
                .Value
        );
        Assert.DoesNotContain(
            measurements.Events,
            measurement => measurement.Name == "NotificationCommandNotifySendAccepted"
        );
        var duration = Assert.Single(
            measurements.Events,
            measurement => measurement.Name == "NotificationCommandNotifySendDuration"
        );
        Assert.Equal("MILLISECONDS", duration.Unit);
        Assert.True(duration.Value > 0);
        if (!shutdown)
            Assert.True(duration.Value >= 900);
        Assert.True(cancelled);
        Assert.Equal(!shutdown, logger.RetryWarning.Task.IsCompleted);
        await store
            .DidNotReceive()
            .RecordAcceptance(
                Arg.Any<NotificationCommand>(),
                Arg.Any<string>(),
                Arg.Any<NotifyAcceptance>(),
                Arg.Any<CancellationToken>()
            );
        await sqs.DidNotReceive()
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenReceiveOrClaimConfirmationArrivesAfterDeadline_ShouldNotSend(bool receive)
    {
        var sqs = Sqs();
        var store = Store();
        if (receive)
            sqs.ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    await Task.Delay(1200, TestContext.Current.CancellationToken);
                    return new ReceiveMessageResponse { Messages = [Message()] };
                });
        else
            store
                .Claim(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    await Task.Delay(1200, TestContext.Current.CancellationToken);
                    return DeliveryClaimResult.Claimed;
                });
        var notify = Notify();
        var logger = new RecordingLogger();
        using var consumer = Consumer(
            sqs,
            store,
            notify,
            logger,
            new()
            {
                QueueUrl = QueueUrl,
                EmailDeliveryCutoverUtc = "2026-09-29T00:00:00Z",
                EvidenceDigestSecret = "test-secret",
                RecipientLaneSecret = "test-lane",
                ReceiveTimeoutSeconds = 1,
                WaitTimeSeconds = 0,
                ClaimTimeoutSeconds = 1,
            }
        );

        await RunUntilRetryWarning(consumer, logger, receive ? LogLevel.Warning : LogLevel.Error);

        await notify
            .DidNotReceive()
            .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sqs.DidNotReceive()
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(5, 60)]
    [InlineData(60, 6)]
    public async Task WhenHostPausesAfterTimelyClaimUntilOwnershipExpires_ShouldNotSendPersistOrDelete(
        int commandLeaseSeconds,
        int visibilityTimeoutSeconds
    )
    {
        var token = TestContext.Current.CancellationToken;
        var handshakeTimeout = TimeSpan.FromSeconds(5);
        var reached = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var meter = _metricServices.GetRequiredService<IMeterFactory>().Create(Metrics.MeterName);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (
                ReferenceEquals(instrument.Meter, meter)
                && instrument.Name == MetricNames.NotificationCommandLeaseClaim
            )
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>(
            (_, value, tags, _) =>
            {
                if (!tags.ToArray().Any(tag => tag.Key == MetricTags.Outcome && Equals(tag.Value, "claimed")))
                    return;
                reached.TrySetResult(value);
                try
                {
                    // A synchronous observer pauses the consumer after Claim's timely result has been confirmed.
                    release.Task.WaitAsync(TimeSpan.FromSeconds(15), token).GetAwaiter().GetResult();
                }
                finally
                {
                    exited.TrySetResult();
                }
            }
        );
        listener.Start();
        var sqs = Sqs(PrivateValues);
        var store = Store();
        var notify = Notify();
        var logger = new RecordingLogger();
        using var consumer = Consumer(
            sqs,
            store,
            notify,
            logger,
            new()
            {
                QueueUrl = QueueUrl,
                EmailDeliveryCutoverUtc = "2026-09-29T00:00:00Z",
                EvidenceDigestSecret = "test-secret",
                RecipientLaneSecret = "test-lane",
                WaitTimeSeconds = 0,
                ReceiveTimeoutSeconds = 1,
                ClaimTimeoutSeconds = 1,
                NotifyTimeoutSeconds = 1,
                AcceptanceTimeoutSeconds = 1,
                DeleteTimeoutSeconds = 1,
                SafetyHeadroomSeconds = 1,
                CommandLeaseSeconds = commandLeaseSeconds,
                VisibilityTimeoutSeconds = visibilityTimeoutSeconds,
            }
        );

        try
        {
            await consumer.StartAsync(token);
            Assert.Equal(1, await reached.Task.WaitAsync(handshakeTimeout, token));
            await Task.Delay(
                TimeSpan.FromSeconds(Math.Min(commandLeaseSeconds, visibilityTimeoutSeconds))
                    + TimeSpan.FromMilliseconds(500),
                token
            );
            release.TrySetResult();
            await logger.RetryWarning.Task.WaitAsync(handshakeTimeout, token);
        }
        finally
        {
            release.TrySetResult();
            try
            {
                if (reached.Task.IsCompleted)
                    await exited.Task.WaitAsync(handshakeTimeout, token);
            }
            finally
            {
                using var stop = new CancellationTokenSource(handshakeTimeout);
                await consumer.StopAsync(stop.Token);
            }
        }

        await store
            .Received(1)
            .Claim(
                Arg.Any<NotificationCommand>(),
                Arg.Any<string>(),
                commandLeaseSeconds,
                Arg.Any<CancellationToken>()
            );
        await notify
            .DidNotReceive()
            .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await store
            .DidNotReceive()
            .RecordAcceptance(
                Arg.Any<NotificationCommand>(),
                Arg.Any<string>(),
                Arg.Any<NotifyAcceptance>(),
                Arg.Any<CancellationToken>()
            );
        await sqs.DidNotReceive()
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Empty(logger.Exceptions);
        Assert.Contains(
            logger.Messages,
            message => message.Contains("processing-timeout (TimeoutException)", StringComparison.Ordinal)
        );
        Assert.Contains(
            logger.Messages,
            message =>
                message.Contains(
                    $"for other from SQS message message-1 with Notify reference {Reference}",
                    StringComparison.Ordinal
                )
        );
        foreach (var value in PrivateValues.Split(' '))
        {
            Assert.DoesNotContain(value, string.Join('\n', logger.Messages), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task WhenAcceptanceConfirmationArrivesAfterItsDeadline_ShouldLeaveTheMessageUndeleted()
    {
        var sqs = Sqs();
        var store = Store();
        store
            .RecordAcceptance(
                Arg.Any<NotificationCommand>(),
                Arg.Any<string>(),
                Arg.Any<NotifyAcceptance>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                await Task.Delay(1200, TestContext.Current.CancellationToken);
                return true;
            });
        var notify = Notify();
        var logger = new RecordingLogger();
        using var consumer = Consumer(
            sqs,
            store,
            notify,
            logger,
            new()
            {
                QueueUrl = QueueUrl,
                EmailDeliveryCutoverUtc = "2026-09-29T00:00:00Z",
                EvidenceDigestSecret = "test-secret",
                RecipientLaneSecret = "test-lane",
                AcceptanceTimeoutSeconds = 1,
            }
        );

        await RunUntilRetryWarning(consumer, logger);

        await notify.Received(1).Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sqs.DidNotReceive()
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("accepted", "claimed", 1, 0, 0)]
    [InlineData("send-failed", "claimed", 0, 1, 0)]
    [InlineData("acceptance-failed", "claimed", 1, 0, 0)]
    [InlineData("active-claim", "active-claim", 0, 0, 0)]
    [InlineData("terminal-duplicate", "terminal-duplicate", 0, 0, 1)]
    [InlineData("claim-failed", "failure", 0, 0, 0)]
    [InlineData("suppressed", null, 0, 0, 0)]
    [InlineData("suppressed-duplicate", null, 0, 0, 1)]
    public async Task WhenCommandProcessingProducesAnOutcome_ShouldPublishOnlyItsObservableDeliveryMetrics(
        string condition,
        string? claimOutcome,
        int acceptedSends,
        int failedSends,
        int duplicates
    )
    {
        using var measurements = new RecordingMeasurements();
        var sqs = Sqs("metrics-test", condition.StartsWith("suppressed", StringComparison.Ordinal));
        var store = Store();
        var notify = Notify();
        if (condition == "send-failed")
            notify
                .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<NotifyAcceptance>(new InvalidOperationException(PrivateValues)));
        if (condition == "acceptance-failed")
            store
                .RecordAcceptance(
                    Arg.Any<NotificationCommand>(),
                    Arg.Any<string>(),
                    Arg.Any<NotifyAcceptance>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(false);
        if (condition == "active-claim")
            store
                .Claim(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(DeliveryClaimResult.ActiveClaim);
        if (condition == "terminal-duplicate")
            store
                .Claim(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(DeliveryClaimResult.TerminalDuplicate);
        if (condition == "claim-failed")
            store
                .Claim(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<DeliveryClaimResult>(new InvalidOperationException(PrivateValues)));
        if (condition == "suppressed-duplicate")
            store
                .RecordSuppression(Arg.Any<NotificationCommand>(), Arg.Any<CancellationToken>())
                .Returns(SuppressionClaimResult.TerminalDuplicate);
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sqs.DeleteMessageAsync(QueueUrl, "receipt", Arg.Any<CancellationToken>())
            .Returns(new DeleteMessageResponse())
            .AndDoes(_ => deleted.TrySetResult());
        var logger = new RecordingLogger();
        using var consumer = Consumer(
            sqs,
            store,
            notify,
            logger,
            metrics: measurements.Instrumentation,
            journeyMetrics: measurements.JourneyInstrumentation
        );

        await consumer.StartAsync(TestContext.Current.CancellationToken);
        await (
            condition is "send-failed" or "acceptance-failed" or "active-claim" or "claim-failed"
                ? logger.RetryWarning.Task
                : deleted.Task
        ).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await consumer.StopAsync(TestContext.Current.CancellationToken);

        var events = measurements.Events;
        var failures = events
            .Where(measurement => measurement.Name == MetricNames.NotificationProcessingFailure)
            .ToArray();
        var expectedStage = condition switch
        {
            "send-failed" => "send",
            "acceptance-failed" => "record-acceptance",
            "active-claim" or "claim-failed" => "claim",
            _ => null,
        };
        if (expectedStage is null)
            Assert.Empty(failures);
        else
        {
            var failure = Assert.Single(failures);
            Assert.Contains(failure.Tags, tag => tag.Key == MetricTags.Consumer && Equals(tag.Value, "delivery"));
            Assert.Contains(failure.Tags, tag => tag.Key == MetricTags.Stage && Equals(tag.Value, expectedStage));
        }
        Assert.Equal(
            1,
            Assert.Single(events, measurement => measurement.Name == MetricNames.NotificationConsumerPoll).Value
        );
        var policy = Assert.Single(
            events,
            measurement => measurement.Name == MetricNames.NotificationDeliveryCutoverConfigured
        );
        Assert.Equal(1, policy.Value);
        Assert.Equal("NONE", policy.Unit);
        Assert.Equal(
            1,
            events
                .Where(measurement => measurement.Name == "NotificationCommandReceived")
                .Sum(measurement => measurement.Value)
        );
        Assert.Equal(
            acceptedSends,
            events
                .Where(measurement => measurement.Name == "NotificationCommandNotifySendAccepted")
                .Sum(measurement => measurement.Value)
        );
        Assert.Equal(
            failedSends,
            events
                .Where(measurement => measurement.Name == "NotificationCommandNotifySendFailure")
                .Sum(measurement => measurement.Value)
        );
        Assert.Equal(
            duplicates,
            events
                .Where(measurement => measurement.Name == "NotificationCommandDuplicateSuppressed")
                .Sum(measurement => measurement.Value)
        );
        var claims = events.Where(measurement => measurement.Name == "NotificationCommandLeaseClaim").ToArray();
        if (claimOutcome is null)
            Assert.Empty(claims);
        else
            Assert.Equal(claimOutcome, Assert.Single(claims).Tags.Single(tag => tag.Key == "Outcome").Value);
        var claimDurations = events
            .Where(measurement => measurement.Name == "NotificationCommandLeaseClaimDuration")
            .ToArray();
        Assert.Equal(claimOutcome is null ? 0 : 1, claimDurations.Length);
        var sendDurations = events
            .Where(measurement => measurement.Name == "NotificationCommandNotifySendDuration")
            .ToArray();
        Assert.Equal(acceptedSends + failedSends, sendDurations.Length);
        Assert.All(
            claimDurations.Concat(sendDurations),
            measurement =>
            {
                Assert.Equal("MILLISECONDS", measurement.Unit);
                Assert.True(measurement.Value >= 0);
            }
        );
        var acceptanceLatencies = events
            .Where(measurement =>
                measurement.Name == MetricNames.NotificationCommandOutcomeLatency
                && measurement.Tags.Any(tag => tag.Key == MetricTags.Outcome && Equals(tag.Value, "delivery-accepted"))
            )
            .ToArray();
        Assert.Equal(acceptedSends, acceptanceLatencies.Length);
        Assert.All(
            acceptanceLatencies,
            measurement =>
            {
                Assert.Equal("SECONDS", measurement.Unit);
                Assert.True(measurement.Value >= 0);
            }
        );
        Assert.All(
            events.Where(measurement =>
                !measurement.Name.EndsWith("Duration", StringComparison.Ordinal)
                && measurement.Name != MetricNames.NotificationCommandOutcomeLatency
                && measurement.Name != MetricNames.NotificationDeliveryCutoverConfigured
            ),
            measurement => Assert.Equal("COUNT", measurement.Unit)
        );
        Assert.All(
            events,
            measurement =>
                Assert.All(
                    measurement.Tags,
                    tag =>
                        Assert.True(
                            tag.Key
                                is "Service"
                                    or "NotificationType"
                                    or "Outcome"
                                    or "Consumer"
                                    or "Stage"
                                    or "Severity"
                        )
                )
        );
        foreach (var value in PrivateValues.Split(' '))
            Assert.DoesNotContain(
                value,
                string.Join(' ', events.SelectMany(measurement => measurement.Tags).Select(tag => tag.Value)),
                StringComparison.Ordinal
            );
        Assert.All(
            events,
            measurement =>
                Assert.Equal(
                    "waste-obligations-notifications",
                    Assert.Single(measurement.Tags, tag => tag.Key == "Service").Value
                )
        );
        Assert.All(
            events.SelectMany(measurement => measurement.Tags).Where(tag => tag.Key == "NotificationType"),
            tag => Assert.Equal("metrics-test", tag.Value)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenNotificationTypeContainsPrivateText_ShouldKeepCommandIdentityAndUseFallbackDiagnostics(
        bool sendFails
    )
    {
        using var measurements = new RecordingMeasurements();
        var sqs = Sqs(PrivateValues);
        var store = Store();
        var notify = Notify();
        if (sendFails)
            notify
                .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<NotifyAcceptance>(new InvalidOperationException(PrivateValues)));
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sqs.DeleteMessageAsync(QueueUrl, "receipt", Arg.Any<CancellationToken>())
            .Returns(new DeleteMessageResponse())
            .AndDoes(_ => deleted.TrySetResult());
        var logger = new RecordingLogger();
        using var consumer = Consumer(sqs, store, notify, logger, metrics: measurements.Instrumentation);

        await consumer.StartAsync(TestContext.Current.CancellationToken);
        await (sendFails ? logger.RetryWarning.Task : deleted.Task).WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );
        await consumer.StopAsync(TestContext.Current.CancellationToken);

        await store
            .Received(1)
            .Claim(
                Arg.Is<NotificationCommand>(command => command.NotificationType == PrivateValues),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
        Assert.Contains(
            logger.Messages,
            message => message.Contains("for other from SQS message", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(PrivateValues, string.Join(' ', logger.Messages), StringComparison.Ordinal);
        Assert.Single(measurements.Events, measurement => measurement.Name == "NotificationCommandReceived");
        Assert.Single(measurements.Events, measurement => measurement.Name == "NotificationCommandLeaseClaim");
        Assert.Single(measurements.Events, measurement => measurement.Name == "NotificationCommandLeaseClaimDuration");
        Assert.Single(
            measurements.Events,
            measurement =>
                measurement.Name
                == (sendFails ? "NotificationCommandNotifySendFailure" : "NotificationCommandNotifySendAccepted")
        );
        Assert.Single(measurements.Events, measurement => measurement.Name == "NotificationCommandNotifySendDuration");
        Assert.All(
            measurements.Events.SelectMany(measurement => measurement.Tags).Where(tag => tag.Key == "NotificationType"),
            tag => Assert.Equal("other", tag.Value)
        );
        foreach (var value in PrivateValues.Split(' '))
            Assert.DoesNotContain(
                value,
                string.Join(
                    ' ',
                    measurements.Events.SelectMany(measurement => measurement.Tags).Select(tag => tag.Value)
                ),
                StringComparison.Ordinal
            );
    }

    [Fact]
    public void WhenMetricsHostsAreDisposedIndependently_ShouldKeepMeasurementsWithinTheirOwningHost()
    {
        using var first = new RecordingMeasurements();
        using var second = new RecordingMeasurements();
        Assert.Same(first.Instrumentation, first.ResolveInstrumentation());
        Assert.Same(second.Instrumentation, second.ResolveInstrumentation());

        first.Instrumentation.RecordReceived("metrics-test");
        Assert.Single(first.Events);
        Assert.Empty(second.Events);

        first.DisposeHost();
        first.Instrumentation.RecordSendFailure("metrics-test");
        second.Instrumentation.RecordReceived("metrics-test");
        second.Instrumentation.RecordSendFailure("metrics-test");

        Assert.Single(first.Events);
        Assert.Equal(
            ["NotificationCommandReceived", "NotificationCommandNotifySendFailure"],
            second.Events.Select(measurement => measurement.Name)
        );
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("2026-09-29T00:00:00Z", 1)]
    public async Task WhenDeliveryPollIsEmpty_ShouldReportActivityAndCutoverPolicy(string? cutover, int expectedPolicy)
    {
        using var measurements = new RecordingMeasurements();
        var nextReceive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqs = Substitute.For<IAmazonSQS>();
        var receives = 0;
        sqs.ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (Interlocked.Increment(ref receives) == 1)
                    return new ReceiveMessageResponse { Messages = [] };

                nextReceive.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());

                return new ReceiveMessageResponse();
            });
        using var consumer = Consumer(
            sqs,
            Store(),
            Notify(),
            new RecordingLogger(),
            new NotificationCommandDeliveryOptions
            {
                QueueUrl = QueueUrl,
                EmailDeliveryCutoverUtc = cutover,
                EvidenceDigestSecret = "test-secret",
                RecipientLaneSecret = "test-lane",
            },
            journeyMetrics: measurements.JourneyInstrumentation
        );

        await consumer.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await nextReceive.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            await consumer.StopAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(
            1,
            Assert
                .Single(measurements.Events, measurement => measurement.Name == MetricNames.NotificationConsumerPoll)
                .Value
        );
        Assert.Equal(
            expectedPolicy,
            Assert
                .Single(
                    measurements.Events,
                    measurement => measurement.Name == MetricNames.NotificationDeliveryCutoverConfigured
                )
                .Value
        );
        Assert.DoesNotContain(
            measurements.Events,
            measurement => measurement.Name == MetricNames.NotificationProcessingFailure
        );
    }

    private sealed class RecordingMeasurements : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<Measurement> _events = new();
        private readonly ServiceProvider _services = new ServiceCollection()
            .AddNotificationCommandMetrics()
            .BuildServiceProvider();
        public INotificationCommandMetrics Instrumentation { get; }
        public INotificationJourneyMetrics JourneyInstrumentation =>
            _services.GetRequiredService<INotificationJourneyMetrics>();
        public Measurement[] Events => _events.ToArray();

        public RecordingMeasurements()
        {
            var meter = _services.GetRequiredService<IMeterFactory>().Create(Metrics.MeterName);
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>(
                (instrument, value, tags, _) => Record(instrument, value, tags)
            );
            _listener.SetMeasurementEventCallback<double>(
                (instrument, value, tags, _) => Record(instrument, value, tags)
            );
            _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.Start();
            Instrumentation = _services.GetRequiredService<INotificationCommandMetrics>();
        }

        public INotificationCommandMetrics ResolveInstrumentation() =>
            _services.GetRequiredService<INotificationCommandMetrics>();

        public void DisposeHost() => _services.Dispose();

        private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            _events.Enqueue(new(instrument.Name, value, instrument.Unit, tags.ToArray()));
        }

        public void Dispose()
        {
            _listener.Dispose();
            _services.Dispose();
        }
    }

    private sealed record Measurement(string Name, double Value, string? Unit, KeyValuePair<string, object?>[] Tags);

    private static async Task RunUntilRetryWarning(
        NotificationCommandConsumer consumer,
        RecordingLogger logger,
        LogLevel expectedLevel = LogLevel.Error
    )
    {
        await consumer.StartAsync(TestContext.Current.CancellationToken);
        await logger.ConsumptionFailure.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await consumer.StopAsync(TestContext.Current.CancellationToken);
        var failures = logger
            .Messages.Zip(logger.Levels)
            .Where(entry =>
                entry.First.StartsWith("Notification command consumption failed", StringComparison.Ordinal)
            );
        Assert.Equal(expectedLevel, Assert.Single(failures).Second);
    }

    private NotificationCommandConsumer Consumer(
        IAmazonSQS sqs,
        INotificationDeliveryRecordStore store,
        INotifyEmailClient notify,
        RecordingLogger logger,
        NotificationCommandDeliveryOptions? options = null,
        INotificationCommandMetrics? metrics = null,
        INotificationJourneyMetrics? journeyMetrics = null
    )
    {
        var readiness = new ApplicationStartup();
        readiness.MarkStarted();
        var factory = Substitute.For<INotificationDeliveryRecordStoreFactory>();
        factory.GetRecordStore().Returns(store);
        var digest = new NotificationCommandDigest(
            Options.Create(
                new NotificationCommandDeliveryOptions
                {
                    QueueUrl = QueueUrl,
                    EmailDeliveryCutoverUtc = "2026-09-29T00:00:00Z",
                    EvidenceDigestSecret = "test-secret",
                    RecipientLaneSecret = "test-lane",
                }
            )
        );

        return new(
            sqs,
            Options.Create(
                options
                    ?? new()
                    {
                        QueueUrl = QueueUrl,
                        EmailDeliveryCutoverUtc = "2026-09-29T00:00:00Z",
                        EvidenceDigestSecret = "test-secret",
                        RecipientLaneSecret = "test-lane",
                        PollIntervalSeconds = 1,
                        DiagnosticNotificationTypes = ["metrics-test"],
                    }
            ),
            factory,
            readiness,
            metrics ?? _metricServices.GetRequiredService<INotificationCommandMetrics>(),
            logger,
            notify,
            digest,
            TimeProvider.System,
            journeyMetrics ?? _metricServices.GetRequiredService<INotificationJourneyMetrics>()
        );
    }

    private static IAmazonSQS Sqs(string notificationType = "submitted", bool beforeCutover = false)
    {
        var sqs = Substitute.For<IAmazonSQS>();
        sqs.ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                _ =>
                    Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages =
                            [
                                Message(
                                    notificationType,
                                    beforeCutover ? "2026-09-28T00:00:00Z" : "2026-09-29T00:00:00Z"
                                ),
                            ],
                        }
                    ),
                call => Wait(call.Arg<CancellationToken>())
            );

        return sqs;
    }

    private static INotificationDeliveryRecordStore Store()
    {
        var store = Substitute.For<INotificationDeliveryRecordStore>();
        store
            .Claim(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(DeliveryClaimResult.Claimed);
        store
            .RecordAcceptance(
                Arg.Any<NotificationCommand>(),
                Arg.Any<string>(),
                Arg.Any<NotifyAcceptance>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);

        return store;
    }

    private static INotifyEmailClient Notify()
    {
        var notify = Substitute.For<INotifyEmailClient>();
        notify
            .Send(Arg.Any<NotificationCommand>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Acceptance());

        return notify;
    }

    private static NotifyAcceptance Acceptance() =>
        new("01234567-89ab-cdef-0123-456789abcdef", Reference, "template-1", 1);

    private static Message Message(string notificationType = "submitted", string timestamp = "2026-09-29T00:00:00Z") =>
        new()
        {
            MessageId = "message-1",
            ReceiptHandle = "receipt",
            Body = JsonSerializer.Serialize(
                new
                {
                    schemaVersion = 1,
                    idempotencyKey = "private-key",
                    actionOccurredAtUtc = timestamp,
                    notificationType,
                    emailAddress = " Recipient@Example.com ",
                    templateId = "template-1",
                    personalisation = new { body = "private-body" },
                }
            ),
        };

    private static async Task<ReceiveMessageResponse> Wait(CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);

        return new();
    }

    private sealed class RecordingLogger : ILogger<NotificationCommandConsumer>
    {
        public List<string> Messages { get; } = [];
        public List<LogLevel> Levels { get; } = [];
        public List<Exception> Exceptions { get; } = [];
        public TaskCompletionSource RetryWarning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ConsumptionFailure { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var message = formatter(state, exception);
            Messages.Add(message);
            Levels.Add(logLevel);
            if (message.StartsWith("Notification command consumption failed", StringComparison.Ordinal))
                ConsumptionFailure.TrySetResult();
            if (exception is not null)
                Exceptions.Add(exception);
            if (logLevel >= LogLevel.Warning)
                RetryWarning.TrySetResult();
        }
    }
}
