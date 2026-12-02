using Microsoft.Extensions.Options;

namespace abaci_bot.Options;

/// <summary>
/// Startup validator for <see cref="SpdxComplianceOptions"/>.
/// Enforces positive concurrency and bounded finite refresh intervals before startup completes.
/// </summary>
public class SpdxComplianceOptionsValidator : IValidateOptions<SpdxComplianceOptions>
{
    public ValidateOptionsResult Validate(string? name, SpdxComplianceOptions options)
    {
        var failures = new List<string>();

        if (options.MaxDegreeOfParallelism < 1)
        {
            failures.Add($"{nameof(options.MaxDegreeOfParallelism)} must be >= 1 (got {options.MaxDegreeOfParallelism}).");
        }

        if (!double.IsFinite(options.AutoUpdateIntervalHours) ||
            options.AutoUpdateIntervalHours < 0 ||
            options.AutoUpdateIntervalHours > 8760)
        {
            failures.Add($"{nameof(options.AutoUpdateIntervalHours)} must be finite and within 0..8760 (got {options.AutoUpdateIntervalHours}).");
        }

        DocumentationLinkValidator.Validate(options.DocumentationLinks, nameof(options.DocumentationLinks), failures);

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}
