using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using abaci_bot.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace abaci_bot.Services;

/// <summary>
/// File-backed atomic durable inbox storing accepted webhook deliveries under
/// <c>{StateDirectory}/webhook-inbox/</c> with strict entry-count, disk-byte, and poison-quarantine bounds.
/// </summary>
public sealed class FileWebhookInboxStore : IWebhookInboxStore
{
    internal const string InboxFolderName = "webhook-inbox";
    internal const string QuarantineFolderName = "quarantine";
    internal const int MaxQuarantineFiles = 50;
    internal const long MaxQuarantineBytes = 16L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly string _inboxDirectory;
    private readonly string _quarantineDirectory;
    private readonly int _maxCapacity;
    private readonly long _maxInboxBytes;
    private readonly ILogger<FileWebhookInboxStore>? _logger;
    private readonly object _syncLock = new();
    private readonly Dictionary<string, long> _pendingFileSizes = new(StringComparer.Ordinal);
    private long _pendingBytes;
    private int _quarantinedCount;

    public FileWebhookInboxStore(
        IBotStateStore botStateStore,
        IOptions<WebhookDispatcherOptions> dispatcherOptions,
        ILogger<FileWebhookInboxStore>? logger = null)
        : this(
            Path.Combine(botStateStore.StateDirectory, InboxFolderName),
            Math.Max(1, dispatcherOptions.Value.Capacity) + Math.Max(0, dispatcherOptions.Value.MaxConcurrency),
            dispatcherOptions.Value.MaxInboxBytes,
            logger)
    {
    }

    internal FileWebhookInboxStore(
        string inboxDirectory,
        int maxCapacity = 256,
        long maxInboxBytes = 64L * 1024 * 1024,
        ILogger<FileWebhookInboxStore>? logger = null)
    {
        _inboxDirectory = inboxDirectory;
        _quarantineDirectory = Path.Combine(inboxDirectory, QuarantineFolderName);
        _maxCapacity = Math.Max(1, maxCapacity);
        _maxInboxBytes = Math.Max(1024, maxInboxBytes);
        _logger = logger;

        lock (_syncLock)
        {
            InitializeStateLocked();
        }
    }

    public WebhookInboxPersistResult TryPersist(PersistedWebhookDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        if (string.IsNullOrWhiteSpace(delivery.DeliveryId))
        {
            throw new ArgumentException("DeliveryId must not be blank.", nameof(delivery));
        }

        var path = GetPendingPath(delivery.DeliveryId);
        var fileName = Path.GetFileName(path);
        var serialized = JsonSerializer.SerializeToUtf8Bytes(delivery, JsonOptions);

        lock (_syncLock)
        {
            Directory.CreateDirectory(_inboxDirectory);
            if (_pendingFileSizes.ContainsKey(fileName) || File.Exists(path))
            {
                return WebhookInboxPersistResult.Duplicate;
            }

            if (_pendingFileSizes.Count >= _maxCapacity || _pendingBytes + serialized.LongLength > _maxInboxBytes)
            {
                return WebhookInboxPersistResult.CapacityExceeded;
            }

            WriteAtomicLocked(path, serialized);
            _pendingFileSizes[fileName] = serialized.LongLength;
            _pendingBytes += serialized.LongLength;
            return WebhookInboxPersistResult.Persisted;
        }
    }

    public bool ContainsPending(string deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
        {
            return false;
        }

        var path = GetPendingPath(deliveryId);
        lock (_syncLock)
        {
            return _pendingFileSizes.ContainsKey(Path.GetFileName(path)) || File.Exists(path);
        }
    }

    public void UpdateRetryState(string deliveryId, int nextAttempt, DateTimeOffset? nextEligibleAtUtc)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
        {
            return;
        }

        var path = GetPendingPath(deliveryId);
        var fileName = Path.GetFileName(path);
        lock (_syncLock)
        {
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                var bytes = File.ReadAllBytes(path);
                var existing = JsonSerializer.Deserialize<PersistedWebhookDelivery>(bytes, JsonOptions);
                if (existing == null)
                {
                    return;
                }

                var updated = existing with
                {
                    NextAttempt = Math.Max(1, nextAttempt),
                    NextEligibleAtUtc = nextEligibleAtUtc
                };
                var updatedBytes = JsonSerializer.SerializeToUtf8Bytes(updated, JsonOptions);
                WriteAtomicLocked(path, updatedBytes);

                if (_pendingFileSizes.TryGetValue(fileName, out var oldBytes))
                {
                    _pendingBytes += updatedBytes.LongLength - oldBytes;
                }
                else
                {
                    _pendingBytes += updatedBytes.LongLength;
                }
                _pendingFileSizes[fileName] = updatedBytes.LongLength;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to update durable inbox retry metadata for delivery '{DeliveryId}'.", deliveryId);
            }
        }
    }

    public void MarkCompleted(string deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
        {
            return;
        }

        var path = GetPendingPath(deliveryId);
        var fileName = Path.GetFileName(path);
        lock (_syncLock)
        {
            if (File.Exists(path))
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to delete completed durable inbox file '{Path}' for delivery '{DeliveryId}'.", path, deliveryId);
                    return;
                }
            }

            if (_pendingFileSizes.Remove(fileName, out var oldBytes))
            {
                _pendingBytes = Math.Max(0, _pendingBytes - oldBytes);
            }
        }
    }

    public void Quarantine(string deliveryId, string reason)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
        {
            return;
        }

        var pendingPath = GetPendingPath(deliveryId);
        lock (_syncLock)
        {
            if (!File.Exists(pendingPath))
            {
                return;
            }

            MoveFileToQuarantineLocked(pendingPath, reason);
        }
    }

    public IReadOnlyList<PersistedWebhookDelivery> LoadPendingOrdered()
    {
        lock (_syncLock)
        {
            if (!Directory.Exists(_inboxDirectory))
            {
                return Array.Empty<PersistedWebhookDelivery>();
            }

            var loaded = new List<PersistedWebhookDelivery>();
            foreach (var file in Directory.EnumerateFiles(_inboxDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var bytes = File.ReadAllBytes(file);
                    var item = JsonSerializer.Deserialize<PersistedWebhookDelivery>(bytes, JsonOptions);
                    if (item == null ||
                        string.IsNullOrWhiteSpace(item.DeliveryId) ||
                        string.IsNullOrWhiteSpace(item.EventName) ||
                        item.RawBody == null)
                    {
                        MoveFileToQuarantineLocked(file, "Corrupt or incomplete persisted webhook envelope.");
                        continue;
                    }

                    if (item.Headers == null)
                    {
                        item = item with { Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
                    }

                    loaded.Add(item);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Quarantining unreadable persisted webhook delivery file '{File}'.", file);
                    MoveFileToQuarantineLocked(file, $"Unreadable persisted payload: {ex.Message}");
                }
            }

            loaded.Sort(static (a, b) =>
            {
                var cmp = a.ReceivedAtUtc.CompareTo(b.ReceivedAtUtc);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.DeliveryId, b.DeliveryId);
            });
            return loaded;
        }
    }

    public WebhookInboxStats GetStats()
    {
        lock (_syncLock)
        {
            return new WebhookInboxStats(_pendingFileSizes.Count, _pendingBytes, _quarantinedCount);
        }
    }

    private string GetPendingPath(string deliveryId)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(deliveryId.Trim().ToLowerInvariant()));
        var hex = Convert.ToHexString(hashBytes);
        return Path.Combine(_inboxDirectory, $"{hex}.json");
    }

    private void InitializeStateLocked()
    {
        Directory.CreateDirectory(_inboxDirectory);
        Directory.CreateDirectory(_quarantineDirectory);

        CleanupTempFilesLocked(_inboxDirectory);
        CleanupTempFilesLocked(_quarantineDirectory);

        _pendingFileSizes.Clear();
        _pendingBytes = 0;
        foreach (var file in Directory.EnumerateFiles(_inboxDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var size = new FileInfo(file).Length;
                _pendingFileSizes[Path.GetFileName(file)] = size;
                _pendingBytes += size;
            }
            catch
            {
                // Ignore transient stat errors
            }
        }

        _quarantinedCount = Directory.EnumerateFiles(_quarantineDirectory, "*.json", SearchOption.TopDirectoryOnly).Count();
    }

    private static void CleanupTempFilesLocked(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var tempFile in Directory.EnumerateFiles(directory, "*.tmp", SearchOption.TopDirectoryOnly))
        {
            TryDeleteFile(tempFile);
        }
    }

    private static void WriteAtomicLocked(string destinationPath, byte[] bytes)
    {
        var tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            WriteBytesRestricted(tempPath, bytes, FileMode.CreateNew, flushToDisk: true);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static void WriteBytesRestricted(string path, byte[] bytes, FileMode mode, bool flushToDisk)
    {
        var streamOptions = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
        {
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var fs = new FileStream(path, streamOptions);
        fs.Write(bytes, 0, bytes.Length);
        if (flushToDisk)
        {
            fs.Flush(flushToDisk: true);
        }
    }

    private void MoveFileToQuarantineLocked(string pendingPath, string reason)
    {
        var fileName = Path.GetFileName(pendingPath);
        if (_pendingFileSizes.Remove(fileName, out var oldBytes))
        {
            _pendingBytes = Math.Max(0, _pendingBytes - oldBytes);
        }

        try
        {
            Directory.CreateDirectory(_quarantineDirectory);
            var baseName = Path.GetFileNameWithoutExtension(pendingPath);
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            var destJson = Path.Combine(_quarantineDirectory, $"{stamp}_{baseName}.json");
            var destReason = Path.Combine(_quarantineDirectory, $"{stamp}_{baseName}.reason.txt");

            File.Move(pendingPath, destJson, overwrite: true);
            WriteBytesRestricted(
                destReason,
                Encoding.UTF8.GetBytes(reason ?? "Permanent webhook failure"),
                FileMode.Create,
                flushToDisk: false);
            PruneQuarantineLocked();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to move poison webhook file '{Path}' to quarantine; removing.", pendingPath);
            TryDeleteFile(pendingPath);
        }
    }

    private void PruneQuarantineLocked()
    {
        if (!Directory.Exists(_quarantineDirectory))
        {
            _quarantinedCount = 0;
            return;
        }

        var jsonFiles = Directory.EnumerateFiles(_quarantineDirectory, "*.json", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .ToList();

        var keptCount = 0;
        long keptBytes = 0;
        foreach (var file in jsonFiles)
        {
            var reasonPath = Path.ChangeExtension(file.FullName, ".reason.txt");
            var entryBytes = file.Length + (File.Exists(reasonPath) ? new FileInfo(reasonPath).Length : 0);
            if (keptCount < MaxQuarantineFiles && keptBytes + entryBytes <= MaxQuarantineBytes)
            {
                keptCount++;
                keptBytes += entryBytes;
                continue;
            }

            TryDeleteFile(file.FullName);
            TryDeleteFile(reasonPath);
        }

        _quarantinedCount = keptCount;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
