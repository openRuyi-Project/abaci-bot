using abaci_bot.Options;
using abaci_bot.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace abaci_bot.Tests;

public class WebhookInboxStoreTests
{
    [Fact]
    public void TryPersist_AtomicPersistDuplicateAndBounds_EnforcedCorrectly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"abaci_inbox_bounds_{Guid.NewGuid():N}");
        try
        {
            var store = new FileWebhookInboxStore(tempDir, maxCapacity: 2, maxInboxBytes: 2048, NullLogger<FileWebhookInboxStore>.Instance);
            var now = new DateTimeOffset(2026, 11, 29, 1, 0, 0, TimeSpan.Zero);

            var d1 = new PersistedWebhookDelivery(
                "del-1", "pull_request", "pull_request.opened",
                new Dictionary<string, string> { ["X-Hub-Signature-256"] = "sha256=abc" },
                """{"action":"opened"}""",
                now);
            var d2 = new PersistedWebhookDelivery(
                "del-2", "workflow_run", "workflow_run.completed",
                new Dictionary<string, string>(),
                """{"action":"completed"}""",
                now.AddSeconds(1));
            var d3 = new PersistedWebhookDelivery(
                "del-3", "pull_request", "pull_request.synchronize",
                new Dictionary<string, string>(),
                """{"action":"synchronize"}""",
                now.AddSeconds(2));

            Assert.Equal(WebhookInboxPersistResult.Persisted, store.TryPersist(d1));
            Assert.Equal(WebhookInboxPersistResult.Duplicate, store.TryPersist(d1));
            Assert.True(store.ContainsPending("del-1"));

            Assert.Equal(WebhookInboxPersistResult.Persisted, store.TryPersist(d2));
            Assert.Equal(WebhookInboxPersistResult.CapacityExceeded, store.TryPersist(d3));

            var stats = store.GetStats();
            Assert.Equal(2, stats.PendingCount);
            Assert.True(stats.PendingBytes > 0);
            Assert.Equal(0, stats.QuarantinedCount);

            // Large payload exceeding maxInboxBytes is rejected even when entry count < maxCapacity.
            store.MarkCompleted("del-1");
            Assert.False(store.ContainsPending("del-1"));
            var huge = new PersistedWebhookDelivery(
                "del-huge", "pull_request", "pull_request.opened",
                new Dictionary<string, string>(),
                new string('x', 4096),
                now.AddSeconds(3));
            Assert.Equal(WebhookInboxPersistResult.CapacityExceeded, store.TryPersist(huge));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void LoadPendingOrdered_UpdatesRetryStateQuarantinesCorruptAndOrdersByTimestamp()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"abaci_inbox_order_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new FileWebhookInboxStore(tempDir, maxCapacity: 10, maxInboxBytes: 1024 * 1024, NullLogger<FileWebhookInboxStore>.Instance);
            var baseTime = new DateTimeOffset(2026, 11, 29, 1, 0, 0, TimeSpan.Zero);

            Assert.Equal(WebhookInboxPersistResult.Persisted, store.TryPersist(new PersistedWebhookDelivery(
                "del-later", "pull_request", "pull_request.opened",
                new Dictionary<string, string>(), """{"later":true}""", baseTime.AddMinutes(5))));
            Assert.Equal(WebhookInboxPersistResult.Persisted, store.TryPersist(new PersistedWebhookDelivery(
                "del-earlier", "pull_request", "pull_request.opened",
                new Dictionary<string, string>(), """{"earlier":true}""", baseTime)));

            store.UpdateRetryState("del-earlier", 2, baseTime.AddMinutes(10));
            File.WriteAllText(Path.Combine(tempDir, "corrupt.json"), "{broken json");

            var pending = store.LoadPendingOrdered();
            Assert.Equal(2, pending.Count);
            Assert.Equal("del-earlier", pending[0].DeliveryId);
            Assert.Equal(2, pending[0].NextAttempt);
            Assert.Equal(baseTime.AddMinutes(10), pending[0].NextEligibleAtUtc);
            Assert.Equal("del-later", pending[1].DeliveryId);

            store.Quarantine("del-later", "Poison payload");
            var stats = store.GetStats();
            Assert.Equal(1, stats.PendingCount);
            Assert.Equal(2, stats.QuarantinedCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void WebhookDispatcherOptionsValidator_ValidatesAllBounds()
    {
        var validator = new WebhookDispatcherOptionsValidator();
        Assert.True(validator.Validate(null, new WebhookDispatcherOptions()).Succeeded);

        var invalid = new WebhookDispatcherOptions
        {
            Capacity = 0,
            MaxConcurrency = 0,
            MaxAttempts = 0,
            InlineRetryBlockThresholdSeconds = -1,
            MaxRateLimitDelayMinutes = 0,
            MaxInboxBytes = 1024,
            ShutdownTimeoutSeconds = 0
        };
        var result = validator.Validate(null, invalid);
        Assert.True(result.Failed);
        Assert.Equal(7, result.Failures.Count());
    }
}
