using Microsoft.Extensions.Options;

namespace abaci_bot.Options;

/// <summary>
/// Startup validator for <see cref="PackageUpdateOptions"/>.
/// Enforces fail-fast bounds checking so misconfigured settings do not cause destructive bulk operations.
/// </summary>
public class PackageUpdateOptionsValidator : IValidateOptions<PackageUpdateOptions>
{
    public ValidateOptionsResult Validate(string? name, PackageUpdateOptions options)
    {
        var failures = new List<string>();

        if (options.CheckIntervalHours <= 0 || options.CheckIntervalHours > 8760)
        {
            failures.Add($"{nameof(options.CheckIntervalHours)} must be between 1 and 8760 (got {options.CheckIntervalHours}).");
        }

        if (options.MaxCandidatesPerSweep <= 0)
        {
            failures.Add($"{nameof(options.MaxCandidatesPerSweep)} must be positive (got {options.MaxCandidatesPerSweep}).");
        }

        if (options.MaxConcurrentPullRequests <= 0)
        {
            failures.Add($"{nameof(options.MaxConcurrentPullRequests)} must be positive (got {options.MaxConcurrentPullRequests}).");
        }

        if (options.FailedPrTtlDays is < 1 or > 363)
        {
            failures.Add($"{nameof(options.FailedPrTtlDays)} must be between 1 and 363 (got {options.FailedPrTtlDays}).");
        }

        if (options.CooldownHours < 0 || options.CooldownHours > 8760)
        {
            failures.Add($"{nameof(options.CooldownHours)} must be between 0 and 8760 (got {options.CooldownHours}).");
        }

        if (options.MaxConsecutiveFailures <= 0)
        {
            failures.Add($"{nameof(options.MaxConsecutiveFailures)} must be positive (got {options.MaxConsecutiveFailures}).");
        }

        if (options.GiveUpIssueCooldownDays <= 0 || options.GiveUpIssueCooldownDays > 3650)
        {
            failures.Add($"{nameof(options.GiveUpIssueCooldownDays)} must be between 1 and 3650 (got {options.GiveUpIssueCooldownDays}).");
        }

        if (options.MinRateLimitRemaining < 0)
        {
            failures.Add($"{nameof(options.MinRateLimitRemaining)} cannot be negative (got {options.MinRateLimitRemaining}).");
        }

        if (options.RequestThrottleMilliseconds < 0)
        {
            failures.Add($"{nameof(options.RequestThrottleMilliseconds)} cannot be negative (got {options.RequestThrottleMilliseconds}).");
        }

        if (options.MaxArchiveBytes < 0)
        {
            failures.Add($"{nameof(options.MaxArchiveBytes)} cannot be negative (got {options.MaxArchiveBytes}).");
        }

        if (!IsValidOwnerRepo(options.TargetRepository))
        {
            failures.Add($"{nameof(options.TargetRepository)} must be in 'owner/repo' format (got '{options.TargetRepository}').");
        }

        if (options.Lookout != null &&
            (options.Lookout.StaleThresholdHours <= 0 || options.Lookout.StaleThresholdHours > 8760))
        {
            failures.Add($"{nameof(options.Lookout.StaleThresholdHours)} must be between 1 and 8760 (got {options.Lookout.StaleThresholdHours}).");
        }

        if (options.RustCratePoller != null)
        {
            if (options.RustCratePoller.MaxCratesPerSweep <= 0)
            {
                failures.Add($"{nameof(options.RustCratePoller.MaxCratesPerSweep)} must be positive (got {options.RustCratePoller.MaxCratesPerSweep}).");
            }

            if (options.RustCratePoller.RequestDelayMilliseconds < 0)
            {
                failures.Add($"{nameof(options.RustCratePoller.RequestDelayMilliseconds)} cannot be negative (got {options.RustCratePoller.RequestDelayMilliseconds}).");
            }
        }

        DocumentationLinkValidator.Validate(options.DocumentationLinks, nameof(options.DocumentationLinks), failures);

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }

    internal static bool IsValidOwnerRepo(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var parts = value.Trim().Split('/');
        return parts.Length == 2
            && parts[0].Length > 0
            && parts[1].Length > 0
            && !parts[0].Any(char.IsWhiteSpace)
            && !parts[1].Any(char.IsWhiteSpace);
    }
}
