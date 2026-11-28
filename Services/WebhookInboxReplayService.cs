using System.Text.Json;
using System.Threading.Channels;
using abaci_bot.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace abaci_bot.Services;

/// <summary>
/// Pushes persisted webhook deliveries that could not be immediately enqueued into the in-process
/// deferred replay loop so transient contention drains without waiting for a process restart.
/// </summary>
public interface IWebhookDeferredReplaySink
{
    void EnqueueDeferred(PersistedWebhookDelivery delivery);
}

/// <summary>
/// Thread-safe unbounded channel bridging <see cref="GitHubWebhookProcessor"/> overflow persistence
/// into <see cref="WebhookInboxReplayService"/> without circular dependency injection.
/// </summary>
public sealed class WebhookDeferredReplayChannel : IWebhookDeferredReplaySink
{
    private readonly Channel<PersistedWebhookDelivery> _channel =
        Channel.CreateUnbounded<PersistedWebhookDelivery>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    public void EnqueueDeferred(PersistedWebhookDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        _channel.Writer.TryWrite(delivery);
    }

    internal ChannelReader<PersistedWebhookDelivery> Reader => _channel.Reader;

    internal void Complete() => _channel.Writer.TryComplete();
}

/// <summary>
/// Replays acknowledged but unfinished webhook deliveries persisted in <see cref="IWebhookInboxStore"/>
/// back into <see cref="GitHubWebhookProcessor"/> at startup and during transient overflow while
/// preserving live webhook headroom.
/// </summary>
public sealed class WebhookInboxReplayService : IHostedService, IDisposable
{
    private readonly IWebhookInboxStore _inboxStore;
    private readonly GitHubWebhookProcessor _processor;
    private readonly ILogger<WebhookInboxReplayService>? _logger;
    private readonly WebhookDispatcherOptions _options;
    private readonly WebhookDispatcher? _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly WebhookDeferredReplayChannel? _deferredChannel;
    private readonly CancellationTokenSource _drainCts = new();
    private Task? _deferredDrainTask;

    public WebhookInboxReplayService(
        IWebhookInboxStore inboxStore,
        GitHubWebhookProcessor processor,
        ILogger<WebhookInboxReplayService>? logger = null,
        IOptions<WebhookDispatcherOptions>? options = null,
        WebhookDispatcher? dispatcher = null,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        WebhookDeferredReplayChannel? deferredChannel = null)
    {
        _inboxStore = inboxStore;
        _processor = processor;
        _logger = logger;
        _options = options?.Value ?? new WebhookDispatcherOptions();
        _dispatcher = dispatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delayAsync = delayAsync ?? Task.Delay;
        _deferredChannel = deferredChannel;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var startupBudget = Math.Max(1, _options.Capacity - _options.MaxConcurrency);
        var pending = _inboxStore.LoadPendingOrdered();
        var deferred = new List<PersistedWebhookDelivery>();

        if (pending.Count > 0)
        {
            var now = _timeProvider.GetUtcNow();
            var eligible = new List<PersistedWebhookDelivery>(pending.Count);
            var maxAge = _options.MaxReplayAgeHours > 0
                ? TimeSpan.FromHours(_options.MaxReplayAgeHours)
                : (TimeSpan?)null;

            foreach (var delivery in pending)
            {
                if (maxAge.HasValue && now - delivery.ReceivedAtUtc > maxAge.Value)
                {
                    _logger?.LogWarning(
                        "Quarantining stale persisted webhook delivery '{DeliveryId}' ({EventSummary}) older than MaxReplayAgeHours ({MaxReplayAgeHours}h).",
                        delivery.DeliveryId,
                        delivery.EventSummary,
                        _options.MaxReplayAgeHours);
                    _inboxStore.Quarantine(
                        delivery.DeliveryId,
                        $"Persisted webhook delivery exceeded MaxReplayAgeHours ({_options.MaxReplayAgeHours}h).");
                    continue;
                }

                eligible.Add(delivery);
            }

            if (eligible.Count > 0)
            {
                _logger?.LogInformation("Replaying {Count} persisted unfinished webhook delivery(ies) from durable inbox.", eligible.Count);

                var replayed = 0;
                for (int i = 0; i < eligible.Count; i++)
                {
                    var delivery = eligible[i];
                    if (replayed >= startupBudget)
                    {
                        for (int j = i; j < eligible.Count; j++)
                        {
                            deferred.Add(eligible[j]);
                        }
                        break;
                    }

                    try
                    {
                        await _processor.ReplayPersistedDeliveryAsync(delivery, cancellationToken).ConfigureAwait(false);
                        replayed++;
                    }
                    catch (WebhookDispatcherOverloadedException ex)
                    {
                        _logger?.LogWarning(
                            ex,
                            "Webhook dispatcher reached capacity while replaying persisted delivery '{DeliveryId}'; deferring remaining {DeferredCount} deliveries.",
                            delivery.DeliveryId,
                            eligible.Count - i);
                        for (int j = i; j < eligible.Count; j++)
                        {
                            deferred.Add(eligible[j]);
                        }
                        break;
                    }
                    catch (Exception ex) when (IsPayloadPoisonException(ex))
                    {
                        _logger?.LogError(
                            ex,
                            "Quarantining corrupted persisted webhook delivery '{DeliveryId}' ({EventSummary}) that failed startup replay.",
                            delivery.DeliveryId,
                            delivery.EventSummary);
                        _inboxStore.Quarantine(delivery.DeliveryId, $"Startup replay failed: {ex.Message}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger?.LogWarning(
                            ex,
                            "Infrastructure error replaying persisted webhook delivery '{DeliveryId}' ({EventSummary}); leaving entry in durable inbox.",
                            delivery.DeliveryId,
                            delivery.EventSummary);
                    }
                }

                _logger?.LogInformation("Queued {Replayed}/{Total} persisted webhook deliveries from durable inbox.", replayed, eligible.Count);
            }
        }

        if (_deferredChannel != null || deferred.Count > 0)
        {
            var activeChannel = _deferredChannel ?? new WebhookDeferredReplayChannel();
            foreach (var item in deferred)
            {
                activeChannel.EnqueueDeferred(item);
            }

            if (_deferredChannel == null)
            {
                activeChannel.Complete();
            }

            if (deferred.Count > 0)
            {
                _logger?.LogInformation(
                    "Deferred {DeferredCount} persisted webhook deliveries to preserve {Headroom} live concurrency slots (startup budget {Budget}/{Capacity}).",
                    deferred.Count,
                    _options.MaxConcurrency,
                    startupBudget,
                    _options.Capacity);
            }

            var drainToken = _drainCts.Token;
            _deferredDrainTask = Task.Run(() => DrainDeferredLoopAsync(activeChannel, startupBudget, drainToken), CancellationToken.None);
        }
    }

    private static bool IsPayloadPoisonException(Exception ex) =>
        ex is JsonException or FormatException or InvalidOperationException or ArgumentException;

    private async Task DrainDeferredLoopAsync(
        WebhookDeferredReplayChannel channel,
        int startupBudget,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var delivery in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (!_inboxStore.ContainsPending(delivery.DeliveryId))
                    {
                        break;
                    }

                    if (_dispatcher != null && _dispatcher.GetHealthSnapshot().ReservedSlots >= startupBudget)
                    {
                        await _delayAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        await _processor.ReplayPersistedDeliveryAsync(delivery, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (WebhookDispatcherOverloadedException)
                    {
                        await _delayAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsPayloadPoisonException(ex))
                    {
                        _logger?.LogError(
                            ex,
                            "Quarantining corrupted persisted webhook delivery '{DeliveryId}' ({EventSummary}) that failed deferred replay.",
                            delivery.DeliveryId,
                            delivery.EventSummary);
                        _inboxStore.Quarantine(delivery.DeliveryId, $"Deferred replay failed: {ex.Message}");
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(
                            ex,
                            "Infrastructure error during deferred replay of delivery '{DeliveryId}' ({EventSummary}); leaving entry in durable inbox.",
                            delivery.DeliveryId,
                            delivery.EventSummary);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown cancellation
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _deferredChannel?.Complete();
        try
        {
            _drainCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (_deferredDrainTask != null)
        {
            try
            {
                await _deferredDrainTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public void Dispose()
    {
        _drainCts.Dispose();
    }
}
