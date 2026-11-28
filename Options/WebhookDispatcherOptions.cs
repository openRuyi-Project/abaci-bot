namespace abaci_bot.Options;

/// <summary>
/// Configuration options for the bounded asynchronous webhook dispatcher, durable inbox persistence,
/// and graceful shutdown drain timeout.
/// </summary>
public class WebhookDispatcherOptions
{
    [ConfigField(
        Description = "Maximum total number of queued, active, and delayed-retry webhook deliveries tracked simultaneously (including persisted inbox items).",
        Unit = "deliveries",
        Range = "1..10000",
        EmptyBehavior = "Startup validation rejects values below 1 or above 10000; default 256.")]
    public int Capacity { get; set; } = 256;

    [ConfigField(
        Description = "Maximum number of background webhook worker tasks executing deliveries concurrently.",
        Unit = "workers",
        Range = "1..64",
        EmptyBehavior = "Startup validation rejects values below 1 or above 64; default 4.")]
    public int MaxConcurrency { get; set; } = 4;

    [ConfigField(
        Description = "Maximum total delivery attempts (initial attempt plus retries) for transient errors and rate limits.",
        Unit = "attempts",
        Range = "1..10",
        EmptyBehavior = "Startup validation rejects values below 1 or above 10; default 3.")]
    public int MaxAttempts { get; set; } = 3;

    [ConfigField(
        Description = "Retry delays up to this threshold run inline inside the worker; longer delays move to delayed timer scheduling while retaining their reserved capacity slot.",
        Unit = "seconds",
        Range = "0..300",
        EmptyBehavior = "0 moves every non-zero retry delay to delayed timer scheduling without holding the worker.")]
    public int InlineRetryBlockThresholdSeconds { get; set; } = 15;

    [ConfigField(
        Description = "Upper clamp applied to parsed rate-limit Reset / Retry-After delays before rescheduling.",
        Unit = "minutes",
        Range = "1..180",
        EmptyBehavior = "Startup validation rejects values below 1 or above 180; default 65.")]
    public int MaxRateLimitDelayMinutes { get; set; } = 65;

    [ConfigField(
        Description = "Maximum cumulative disk space permitted for pending durable webhook inbox files under BotState:StateDirectory/webhook-inbox.",
        Unit = "bytes",
        Range = "65536..1073741824",
        EmptyBehavior = "Startup validation rejects values below 65536 or above 1073741824 (1 GiB); default 67108864 (64 MiB).")]
    public long MaxInboxBytes { get; set; } = 64L * 1024 * 1024;

    [ConfigField(
        Description = "Host shutdown grace timeout allocated for draining active webhook workers cleanly before persisted unfinished deliveries are left on disk for startup replay.",
        Unit = "seconds",
        Range = "1..300",
        EmptyBehavior = "Startup validation rejects values below 1 or above 300; default 45.")]
    public int ShutdownTimeoutSeconds { get; set; } = 45;

    [ConfigField(
        Description = "Maximum age in hours for persisted durable webhook inbox entries to be replayed at startup before being quarantined as stale.",
        Unit = "hours",
        Range = "0..720",
        EmptyBehavior = "0 disables replay age expiration.")]
    public int MaxReplayAgeHours { get; set; } = 72;
}
