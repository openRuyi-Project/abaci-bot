using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace abaci_bot.Services;

/// <summary>
/// Exception thrown when the bounded webhook dispatcher channel or durable inbox is saturated
/// so ingestion can fail fast with HTTP 503.
/// </summary>
public sealed class WebhookDispatcherOverloadedException : Exception
{
    public WebhookDispatcherOverloadedException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Live queue, worker, and durable inbox health snapshot surfaced under <c>/health?verbose=true</c>.
/// </summary>
public sealed record WebhookDispatcherHealthSnapshot(
    int Capacity,
    int ReservedSlots,
    int QueuedCount,
    int ActiveCount,
    int DelayedRetryCount,
    int ConfiguredWorkers,
    int AliveWorkers,
    DateTimeOffset? LastCompletedAtUtc,
    int InboxPendingCount,
    long InboxPendingBytes,
    int InboxQuarantinedCount);

/// <summary>
/// Asynchronous dispatcher decoupling HTTP webhook acknowledgment from governance pipeline execution.
/// </summary>
public interface IWebhookDispatcher
{
    bool TryEnqueue(
        string deliveryId,
        string eventSummary,
        Func<CancellationToken, ValueTask> work,
        Action? onPermanentFailure = null);

    bool TryEnqueue(
        string deliveryId,
        string eventSummary,
        Func<CancellationToken, ValueTask> work,
        Action? onPermanentFailure,
        Action? onCompleted,
        Action<int, DateTimeOffset?>? onRetryScheduled,
        Action? onShutdownInterrupted,
        int initialAttempt = 1,
        TimeSpan? initialDelay = null) =>
        TryEnqueue(deliveryId, eventSummary, work, onPermanentFailure);
}

/// <summary>
/// Bounded background channel dispatcher that reserves unified capacity across queued, active, and
/// delayed-retry deliveries, retries transient failures cleanly without silent channel drops, shields
/// worker loops against unhandled exceptions, preserves unfinished durable inbox items across shutdown,
/// and surfaces live metrics into <see cref="RuntimeHealthState"/> and <see cref="HealthResponseBuilder"/>.
/// </summary>
public sealed class WebhookDispatcher : IHostedService, IDisposable, IWebhookDispatcher
{
    private readonly record struct WebhookWorkItem(
        string DeliveryId,
        string EventSummary,
        Func<CancellationToken, ValueTask> Work,
        Action? OnPermanentFailure,
        Action? OnCompleted,
        Action<int, DateTimeOffset?>? OnRetryScheduled,
        Action? OnShutdownInterrupted,
        int Attempt = 1);

    private readonly Channel<WebhookWorkItem> _channel;
    private readonly CancellationTokenSource _drainCts = new();
    private readonly CancellationTokenSource _delayedRetryCts = new();
    private readonly ConcurrentDictionary<long, Task> _pendingDelayedRetries = new();
    private readonly ILogger<WebhookDispatcher>? _logger;
    private readonly RuntimeHealthState? _runtimeHealth;
    private readonly IWebhookInboxStore? _inboxStore;
    private readonly TimeProvider _timeProvider;
    private readonly int _capacity;
    private readonly int _maxConcurrency;
    private readonly int _maxAttempts;
    private readonly Func<int, TimeSpan> _retryDelaySelector;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly TimeSpan _inlineRetryBlockThreshold;
    private readonly TimeSpan _maxRateLimitDelay;
    private Task? _workersTask;
    private long _delayedRetrySequence;
    private long _lastCompletedUnixMs = -1;
    private int _reservedSlots;
    private int _activeCount;
    private int _delayedCount;
    private int _aliveWorkers;
    private int _disposed;

    public WebhookDispatcher(
        ILogger<WebhookDispatcher>? logger = null,
        RuntimeHealthState? runtimeHealth = null,
        int capacity = 256,
        int maxConcurrency = 4,
        int maxAttempts = 3,
        Func<int, TimeSpan>? retryDelaySelector = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        TimeSpan? inlineRetryBlockThreshold = null,
        TimeSpan? maxRateLimitDelay = null,
        IWebhookInboxStore? inboxStore = null,
        TimeProvider? timeProvider = null)
    {
        _logger = logger;
        _runtimeHealth = runtimeHealth;
        _inboxStore = inboxStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _capacity = Math.Max(1, capacity);
        _maxConcurrency = Math.Max(1, maxConcurrency);
        _maxAttempts = Math.Max(1, maxAttempts);
        _retryDelaySelector = retryDelaySelector ?? DefaultRetryDelay;
        _delayAsync = delayAsync ?? Task.Delay;
        _inlineRetryBlockThreshold = inlineRetryBlockThreshold ?? TimeSpan.FromSeconds(15);
        _maxRateLimitDelay = maxRateLimitDelay ?? TimeSpan.FromMinutes(65);
        _channel = Channel.CreateBounded<WebhookWorkItem>(new BoundedChannelOptions(_capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
    }

    internal static ValueTask<bool> HandleWebhookExceptionAsync(Exception ex, HttpContext httpContext)
    {
        if (ex is WebhookDispatcherOverloadedException && !httpContext.Response.HasStarted)
        {
            httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            httpContext.Response.Headers.RetryAfter = "5";
            return ValueTask.FromResult(true);
        }

        return ValueTask.FromResult(false);
    }

    public WebhookDispatcherHealthSnapshot GetHealthSnapshot()
    {
        var reserved = Math.Max(0, Volatile.Read(ref _reservedSlots));
        var active = Math.Max(0, Volatile.Read(ref _activeCount));
        var delayed = Math.Max(0, Volatile.Read(ref _delayedCount));
        var queued = _channel.Reader.CanCount
            ? _channel.Reader.Count
            : Math.Max(0, reserved - active - delayed);
        var alive = Math.Max(0, Volatile.Read(ref _aliveWorkers));
        var completedMs = Volatile.Read(ref _lastCompletedUnixMs);
        DateTimeOffset? lastCompleted = completedMs >= 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(completedMs)
            : null;
        var inboxStats = _inboxStore?.GetStats() ?? new WebhookInboxStats(0, 0, 0);

        return new WebhookDispatcherHealthSnapshot(
            Capacity: _capacity,
            ReservedSlots: reserved,
            QueuedCount: queued,
            ActiveCount: active,
            DelayedRetryCount: delayed,
            ConfiguredWorkers: _maxConcurrency,
            AliveWorkers: alive,
            LastCompletedAtUtc: lastCompleted,
            InboxPendingCount: inboxStats.PendingCount,
            InboxPendingBytes: inboxStats.PendingBytes,
            InboxQuarantinedCount: inboxStats.QuarantinedCount);
    }

    public bool TryEnqueue(
        string deliveryId,
        string eventSummary,
        Func<CancellationToken, ValueTask> work,
        Action? onPermanentFailure = null) =>
        TryEnqueue(
            deliveryId,
            eventSummary,
            work,
            onPermanentFailure,
            onCompleted: null,
            onRetryScheduled: null,
            onShutdownInterrupted: null);

    public bool TryEnqueue(
        string deliveryId,
        string eventSummary,
        Func<CancellationToken, ValueTask> work,
        Action? onPermanentFailure,
        Action? onCompleted,
        Action<int, DateTimeOffset?>? onRetryScheduled,
        Action? onShutdownInterrupted,
        int initialAttempt = 1,
        TimeSpan? initialDelay = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (Volatile.Read(ref _disposed) != 0 || _drainCts.IsCancellationRequested)
        {
            return false;
        }

        if (!TryReserveSlot())
        {
            return false;
        }

        var item = new WebhookWorkItem(
            string.IsNullOrWhiteSpace(deliveryId) ? "<unknown>" : deliveryId,
            string.IsNullOrWhiteSpace(eventSummary) ? "webhook" : eventSummary,
            work,
            onPermanentFailure,
            onCompleted,
            onRetryScheduled,
            onShutdownInterrupted,
            Math.Max(1, initialAttempt));

        if (initialDelay.HasValue && initialDelay.Value > TimeSpan.Zero)
        {
            ScheduleDelayedRetry(item, initialDelay.Value, notifyInbox: false);
            return true;
        }

        if (!_channel.Writer.TryWrite(item))
        {
            ReleaseSlot();
            return false;
        }

        return true;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _aliveWorkers, _maxConcurrency);
        var workers = new Task[_maxConcurrency];
        for (int i = 0; i < _maxConcurrency; i++)
        {
            workers[i] = Task.Run(() => RunWorkerAsync(_drainCts.Token), CancellationToken.None);
        }

        _workersTask = Task.WhenAll(workers);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _channel.Writer.TryComplete();
        try
        {
            _delayedRetryCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            if (_workersTask != null)
            {
                using var cancelDrain = cancellationToken.Register(() =>
                {
                    try { _drainCts.Cancel(); } catch (ObjectDisposedException) { }
                });
                await _workersTask.ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseRemainingQueuedClaims();
            var pendingDelayed = _pendingDelayedRetries.Values.ToArray();
            if (pendingDelayed.Length > 0)
            {
                await Task.WhenAll(pendingDelayed).ConfigureAwait(false);
            }
        }
    }

    private void ReleaseRemainingQueuedClaims()
    {
        while (_channel.Reader.TryRead(out var dropped))
        {
            _logger?.LogWarning(
                "Webhook delivery '{DeliveryId}' ({EventSummary}) was still queued when host shutdown forced cancellation; releasing in-memory claim.",
                dropped.DeliveryId, dropped.EventSummary);
            InvokeShutdownCallback(dropped);
            ReleaseSlot();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _delayedRetryCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _drainCts.Cancel(); } catch (ObjectDisposedException) { }
        _delayedRetryCts.Dispose();
        _drainCts.Dispose();
    }

    private bool TryReserveSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _reservedSlots);
            if (current >= _capacity)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _reservedSlots, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseSlot()
    {
        var remaining = Interlocked.Decrement(ref _reservedSlots);
        if (remaining < 0)
        {
            Interlocked.Exchange(ref _reservedSlots, 0);
        }
    }

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var item))
                {
                    Interlocked.Increment(ref _activeCount);
                    try
                    {
                        await ExecuteWorkItemWithRetryAsync(item, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        InvokeShutdownCallback(item);
                        ReleaseSlot();
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(
                            ex,
                            "Unhandled exception escaped webhook delivery '{DeliveryId}' ({EventSummary}); releasing slot and continuing worker.",
                            item.DeliveryId, item.EventSummary);
                        _runtimeHealth?.RecordError(
                            nameof(WebhookDispatcher),
                            ex,
                            $"Unhandled exception for '{item.DeliveryId}' ({item.EventSummary})");
                        InvokePermanentFailureCallback(item);
                        ReleaseSlot();
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeCount);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown
        }
        finally
        {
            Interlocked.Decrement(ref _aliveWorkers);
        }
    }

    private async Task ExecuteWorkItemWithRetryAsync(WebhookWorkItem item, CancellationToken stoppingToken)
    {
        if (item.Attempt > _maxAttempts)
        {
            _logger?.LogError(
                "Webhook delivery '{DeliveryId}' ({EventSummary}) exceeded max attempts ({Attempt}/{MaxAttempts}); releasing slot.",
                item.DeliveryId, item.EventSummary, item.Attempt, _maxAttempts);
            InvokePermanentFailureCallback(item);
            ReleaseSlot();
            return;
        }

        for (int attempt = item.Attempt; attempt <= _maxAttempts; attempt++)
        {
            try
            {
                stoppingToken.ThrowIfCancellationRequested();
                await item.Work(stoppingToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _lastCompletedUnixMs, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
                InvokeCompletedCallback(item);
                ReleaseSlot();
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger?.LogWarning(
                    "Webhook delivery '{DeliveryId}' ({EventSummary}) interrupted by host shutdown; releasing in-memory claim.",
                    item.DeliveryId, item.EventSummary);
                InvokeShutdownCallback(item);
                ReleaseSlot();
                return;
            }
            catch (Exception ex) when (attempt >= _maxAttempts || SafeIsNonRetriable(ex))
            {
                _logger?.LogError(
                    ex,
                    "Webhook delivery '{DeliveryId}' ({EventSummary}) failed permanently on attempt {Attempt}/{MaxAttempts}; releasing slot.",
                    item.DeliveryId, item.EventSummary, attempt, _maxAttempts);
                _runtimeHealth?.RecordError(
                    nameof(WebhookDispatcher),
                    ex,
                    $"Webhook delivery '{item.DeliveryId}' ({item.EventSummary}) failed");
                InvokePermanentFailureCallback(item);
                ReleaseSlot();
                return;
            }
            catch (Exception ex)
            {
                var delay = SafeComputeRetryDelay(attempt, ex, out var rateLimitType);
                if (delay > _inlineRetryBlockThreshold)
                {
                    _logger?.LogWarning(
                        ex,
                        "Webhook delivery '{DeliveryId}' ({EventSummary}) hit {FailureKind} on attempt {Attempt}/{MaxAttempts}; scheduling capacity-reserved delayed retry in {DelayMs}ms.",
                        item.DeliveryId, item.EventSummary, rateLimitType ?? "long retry delay", attempt, _maxAttempts, (int)delay.TotalMilliseconds);
                    ScheduleDelayedRetry(item with { Attempt = attempt + 1 }, delay, notifyInbox: true);
                    return;
                }

                _logger?.LogWarning(
                    ex,
                    "Webhook delivery '{DeliveryId}' ({EventSummary}) failed transiently on attempt {Attempt}/{MaxAttempts}; retrying in {DelayMs}ms.",
                    item.DeliveryId, item.EventSummary, attempt, _maxAttempts, (int)delay.TotalMilliseconds);
                SafeNotifyRetryScheduled(item, attempt + 1, _timeProvider.GetUtcNow() + delay);
                try
                {
                    if (delay > TimeSpan.Zero)
                    {
                        await _delayAsync(delay, stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    InvokeShutdownCallback(item);
                    ReleaseSlot();
                    return;
                }
                catch (ObjectDisposedException)
                {
                    _logger?.LogWarning(
                        "Webhook dispatcher disposed during inline retry delay for delivery '{DeliveryId}' ({EventSummary}); preserving durable inbox entry for replay.",
                        item.DeliveryId, item.EventSummary);
                    InvokeShutdownCallback(item);
                    ReleaseSlot();
                    return;
                }
                catch (Exception delayEx)
                {
                    _logger?.LogWarning(
                        delayEx,
                        "Inline retry delay infrastructure failure for webhook delivery '{DeliveryId}' ({EventSummary}); preserving durable inbox entry for replay.",
                        item.DeliveryId, item.EventSummary);
                    _runtimeHealth?.RecordError(
                        nameof(WebhookDispatcher),
                        delayEx,
                        $"Inline retry delay failed for '{item.DeliveryId}'");
                    InvokeShutdownCallback(item);
                    ReleaseSlot();
                    return;
                }
            }
        }
    }

    private bool SafeIsNonRetriable(Exception ex)
    {
        try
        {
            return TransientErrorPolicy.IsNonRetriable(ex);
        }
        catch (Exception policyEx)
        {
            _logger?.LogWarning(policyEx, "Exception classification failed unexpectedly; treating error as transient.");
            return false;
        }
    }

    private TimeSpan SafeComputeRetryDelay(int attempt, Exception ex, out string? rateLimitType)
    {
        try
        {
            var baseDelay = _retryDelaySelector(attempt);
            if (TransientErrorPolicy.TryGetRateLimitInfo(ex, out var retryAfter, out var detectedType))
            {
                rateLimitType = detectedType;
                var effectiveRateLimit = retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero
                    ? retryAfter.Value
                    : TimeSpan.FromSeconds(60);
                if (effectiveRateLimit > _maxRateLimitDelay)
                {
                    effectiveRateLimit = _maxRateLimitDelay;
                }

                return effectiveRateLimit > baseDelay ? effectiveRateLimit : baseDelay;
            }

            rateLimitType = null;
            return baseDelay;
        }
        catch (Exception delayEx)
        {
            _logger?.LogWarning(delayEx, "Failed to compute webhook retry delay; falling back to default delay.");
            rateLimitType = null;
            return DefaultRetryDelay(attempt);
        }
    }

    private void ScheduleDelayedRetry(WebhookWorkItem nextItem, TimeSpan delay, bool notifyInbox)
    {
        if (notifyInbox)
        {
            SafeNotifyRetryScheduled(nextItem, nextItem.Attempt, _timeProvider.GetUtcNow() + delay);
        }

        var id = Interlocked.Increment(ref _delayedRetrySequence);
        Interlocked.Increment(ref _delayedCount);
        var completionTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDelayedRetries[id] = completionTcs.Task;

        _ = Task.Run(async () =>
        {
            try
            {
                await _delayAsync(delay, _delayedRetryCts.Token).ConfigureAwait(false);
                // Slot remains reserved across the delay, so WriteAsync awaits capacity rather than dropping via TryWrite.
                await _channel.Writer.WriteAsync(nextItem, _delayedRetryCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger?.LogWarning(
                    "Delayed retry for webhook delivery '{DeliveryId}' ({EventSummary}) interrupted by host shutdown; releasing in-memory claim.",
                    nextItem.DeliveryId, nextItem.EventSummary);
                InvokeShutdownCallback(nextItem);
                ReleaseSlot();
            }
            catch (ChannelClosedException)
            {
                _logger?.LogWarning(
                    "Webhook dispatcher closed before delayed retry for delivery '{DeliveryId}' ({EventSummary}) could re-enqueue; releasing in-memory claim.",
                    nextItem.DeliveryId, nextItem.EventSummary);
                InvokeShutdownCallback(nextItem);
                ReleaseSlot();
            }
            catch (ObjectDisposedException)
            {
                _logger?.LogWarning(
                    "Webhook dispatcher disposed during delayed retry for delivery '{DeliveryId}' ({EventSummary}); preserving durable inbox entry for replay.",
                    nextItem.DeliveryId, nextItem.EventSummary);
                InvokeShutdownCallback(nextItem);
                ReleaseSlot();
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    ex,
                    "Delayed retry infrastructure failure for webhook delivery '{DeliveryId}' ({EventSummary}); preserving durable inbox entry for replay and releasing slot.",
                    nextItem.DeliveryId, nextItem.EventSummary);
                _runtimeHealth?.RecordError(
                    nameof(WebhookDispatcher),
                    ex,
                    $"Delayed retry failed for '{nextItem.DeliveryId}'");
                InvokeShutdownCallback(nextItem);
                ReleaseSlot();
            }
            finally
            {
                Interlocked.Decrement(ref _delayedCount);
                _pendingDelayedRetries.TryRemove(id, out _);
                completionTcs.TrySetResult();
            }
        }, CancellationToken.None);
    }

    private void SafeNotifyRetryScheduled(WebhookWorkItem item, int nextAttempt, DateTimeOffset? nextEligibleAtUtc)
    {
        try
        {
            item.OnRetryScheduled?.Invoke(nextAttempt, nextEligibleAtUtc);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to update retry state for webhook delivery '{DeliveryId}'.", item.DeliveryId);
        }
    }

    private void InvokeCompletedCallback(WebhookWorkItem item)
    {
        try
        {
            item.OnCompleted?.Invoke();
        }
        catch (Exception callbackEx)
        {
            _logger?.LogWarning(
                callbackEx,
                "Failed to mark durable inbox completion for webhook '{DeliveryId}'.",
                item.DeliveryId);
        }
    }

    private void InvokePermanentFailureCallback(WebhookWorkItem item)
    {
        try
        {
            item.OnPermanentFailure?.Invoke();
        }
        catch (Exception callbackEx)
        {
            _logger?.LogWarning(
                callbackEx,
                "Failed to release delivery claim for webhook '{DeliveryId}' after failure.",
                item.DeliveryId);
        }
    }

    private void InvokeShutdownCallback(WebhookWorkItem item)
    {
        try
        {
            if (item.OnShutdownInterrupted != null)
            {
                item.OnShutdownInterrupted.Invoke();
            }
            else
            {
                item.OnPermanentFailure?.Invoke();
            }
        }
        catch (Exception callbackEx)
        {
            _logger?.LogWarning(
                callbackEx,
                "Failed to release in-memory delivery claim for webhook '{DeliveryId}' during shutdown.",
                item.DeliveryId);
        }
    }

    private static TimeSpan DefaultRetryDelay(int attempt) => attempt switch
    {
        1 => TimeSpan.FromSeconds(2),
        2 => TimeSpan.FromSeconds(6),
        _ => TimeSpan.FromSeconds(15)
    };
}
