using Microsoft.Extensions.Options;

namespace abaci_bot.Options;

/// <summary>
/// Startup validator for <see cref="CveSecurityOptions"/>.
/// Ensures HTTP timeout and cache durations are valid and finite before startup completes.
/// </summary>
public class CveSecurityOptionsValidator : IValidateOptions<CveSecurityOptions>
{
    public ValidateOptionsResult Validate(string? name, CveSecurityOptions options)
    {
        var failures = new List<string>();

        if (!double.IsFinite(options.RequestTimeoutSeconds) ||
            options.RequestTimeoutSeconds < 0.1 ||
            options.RequestTimeoutSeconds > 300)
        {
            failures.Add($"{nameof(options.RequestTimeoutSeconds)} must be finite and within 0.1..300 (got {options.RequestTimeoutSeconds}).");
        }

        if (!double.IsFinite(options.CacheExpirationHours) ||
            options.CacheExpirationHours < 0 ||
            options.CacheExpirationHours > 8760)
        {
            failures.Add($"{nameof(options.CacheExpirationHours)} must be finite and within 0..8760 (got {options.CacheExpirationHours}).");
        }

        if (!double.IsFinite(options.UnknownCacheExpirationHours) ||
            options.UnknownCacheExpirationHours < 0 ||
            options.UnknownCacheExpirationHours > 8760)
        {
            failures.Add($"{nameof(options.UnknownCacheExpirationHours)} must be finite and within 0..8760 (got {options.UnknownCacheExpirationHours}).");
        }

        DocumentationLinkValidator.Validate(options.DocumentationLinks, nameof(options.DocumentationLinks), failures);

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}
