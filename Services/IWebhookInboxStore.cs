namespace abaci_bot.Services;

/// <summary>
/// Persisted raw webhook delivery envelope stored atomically on disk before HTTP 2xx acknowledgment.
/// </summary>
public sealed record PersistedWebhookDelivery(
    string DeliveryId,
    string EventName,
    string EventSummary,
    Dictionary<string, string> Headers,
    string RawBody,
    DateTimeOffset ReceivedAtUtc,
    int NextAttempt = 1,
    DateTimeOffset? NextEligibleAtUtc = null);

/// <summary>
/// Outcome when attempting to persist an incoming webhook delivery into the durable inbox.
/// </summary>
public enum WebhookInboxPersistResult
{
    Persisted,
    Duplicate,
    CapacityExceeded
}

/// <summary>
/// Point-in-time counts and byte consumption for the durable webhook inbox and quarantine directory.
/// </summary>
public sealed record WebhookInboxStats(
    int PendingCount,
    long PendingBytes,
    int QuarantinedCount);

/// <summary>
/// Durable persistence contract for acknowledged webhook deliveries across crashes, restarts,
/// and bounded rate-limit retries.
/// </summary>
public interface IWebhookInboxStore
{
    WebhookInboxPersistResult TryPersist(PersistedWebhookDelivery delivery);
    bool ContainsPending(string deliveryId);
    void UpdateRetryState(string deliveryId, int nextAttempt, DateTimeOffset? nextEligibleAtUtc);
    void MarkCompleted(string deliveryId);
    void Quarantine(string deliveryId, string reason);
    IReadOnlyList<PersistedWebhookDelivery> LoadPendingOrdered();
    WebhookInboxStats GetStats();
}
