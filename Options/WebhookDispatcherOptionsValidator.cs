using Microsoft.Extensions.Options;

namespace abaci_bot.Options;

/// <summary>
/// Startup validator for <see cref="WebhookDispatcherOptions"/>.
/// </summary>
public class WebhookDispatcherOptionsValidator : IValidateOptions<WebhookDispatcherOptions>
{
    public ValidateOptionsResult Validate(string? name, WebhookDispatcherOptions options)
    {
        var failures = new List<string>();

        if (options.Capacity is < 1 or > 10000)
        {
            failures.Add($"{nameof(options.Capacity)} must be between 1 and 10000 (got {options.Capacity}).");
        }

        if (options.MaxConcurrency is < 1 or > 64)
        {
            failures.Add($"{nameof(options.MaxConcurrency)} must be between 1 and 64 (got {options.MaxConcurrency}).");
        }

        if (options.MaxAttempts is < 1 or > 10)
        {
            failures.Add($"{nameof(options.MaxAttempts)} must be between 1 and 10 (got {options.MaxAttempts}).");
        }

        if (options.InlineRetryBlockThresholdSeconds is < 0 or > 300)
        {
            failures.Add($"{nameof(options.InlineRetryBlockThresholdSeconds)} must be between 0 and 300 (got {options.InlineRetryBlockThresholdSeconds}).");
        }

        if (options.MaxRateLimitDelayMinutes is < 1 or > 180)
        {
            failures.Add($"{nameof(options.MaxRateLimitDelayMinutes)} must be between 1 and 180 (got {options.MaxRateLimitDelayMinutes}).");
        }

        if (options.MaxInboxBytes is < 65536 or > 1073741824L)
        {
            failures.Add($"{nameof(options.MaxInboxBytes)} must be between 65536 and 1073741824 bytes (got {options.MaxInboxBytes}).");
        }

        if (options.ShutdownTimeoutSeconds is < 1 or > 300)
        {
            failures.Add($"{nameof(options.ShutdownTimeoutSeconds)} must be between 1 and 300 (got {options.ShutdownTimeoutSeconds}).");
        }

        if (options.MaxReplayAgeHours is < 0 or > 720)
        {
            failures.Add($"{nameof(options.MaxReplayAgeHours)} must be between 0 and 720 (got {options.MaxReplayAgeHours}).");
        }

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}
