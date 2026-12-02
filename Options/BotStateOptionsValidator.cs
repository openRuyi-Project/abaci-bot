using Microsoft.Extensions.Options;

namespace abaci_bot.Options;

/// <summary>
/// Startup validator for <see cref="BotStateOptions"/>.
/// </summary>
public class BotStateOptionsValidator : IValidateOptions<BotStateOptions>
{
    public ValidateOptionsResult Validate(string? name, BotStateOptions options)
    {
        var failures = new List<string>();

        if (!string.IsNullOrWhiteSpace(options.StateDirectory) &&
            !Path.IsPathRooted(options.StateDirectory.Trim()))
        {
            failures.Add($"{nameof(options.StateDirectory)} must be an absolute path when specified (got '{options.StateDirectory}').");
        }

        if (options.LocaleRetentionDays <= 0 || options.LocaleRetentionDays > 3650)
        {
            failures.Add($"{nameof(options.LocaleRetentionDays)} must be between 1 and 3650 (got {options.LocaleRetentionDays}).");
        }

        if (!IsSupportedLocale(options.DefaultLocale))
        {
            failures.Add($"{nameof(options.DefaultLocale)} must be 'en', 'zh', or an 'en-*' / 'zh-*' locale tag (got '{options.DefaultLocale}').");
        }

        if (options.EphemeralReplyDeleteMinutes < 0 || options.EphemeralReplyDeleteMinutes > 1440)
        {
            failures.Add($"{nameof(options.EphemeralReplyDeleteMinutes)} must be between 0 and 1440 (got {options.EphemeralReplyDeleteMinutes}).");
        }

        if (!Enum.IsDefined(options.EphemeralReplyAction))
        {
            failures.Add($"{nameof(options.EphemeralReplyAction)} must be 'Delete' or 'Minimize' (got '{options.EphemeralReplyAction}').");
        }

        ValidateLocaleMap(options.RepositoryForcedLocales, nameof(options.RepositoryForcedLocales), failures);
        ValidateLocaleMap(options.RepositoryDefaultLocales, nameof(options.RepositoryDefaultLocales), failures);
        DocumentationLinkValidator.Validate(options.GeneralDocumentationLinks, nameof(options.GeneralDocumentationLinks), failures);

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }

    private static void ValidateLocaleMap(
        Dictionary<string, string>? map,
        string propertyName,
        List<string> failures)
    {
        if (map == null)
        {
            return;
        }

        foreach (var (repo, locale) in map)
        {
            if (string.IsNullOrWhiteSpace(repo) || repo.Split('/').Length != 2)
            {
                failures.Add($"{propertyName} contains invalid repository key '{repo}'; expected 'owner/repo'.");
            }

            if (!IsSupportedLocale(locale))
            {
                failures.Add($"{propertyName}['{repo}'] must be 'en', 'zh', or an 'en-*' / 'zh-*' locale tag (got '{locale}').");
            }
        }
    }

    internal static bool IsSupportedLocale(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale))
        {
            return false;
        }

        var normalized = locale.Trim().ToLowerInvariant();
        if (normalized is "en" or "zh")
        {
            return true;
        }

        if (!normalized.StartsWith("en-", StringComparison.Ordinal) &&
            !normalized.StartsWith("zh-", StringComparison.Ordinal))
        {
            return false;
        }

        var subtags = normalized.Split('-');
        var inPrivateUse = false;
        for (var i = 1; i < subtags.Length; i++)
        {
            var tag = subtags[i];
            if (tag.Length is < 1 or > 8)
            {
                return false;
            }

            foreach (var ch in tag)
            {
                if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')))
                {
                    return false;
                }
            }

            if (!inPrivateUse)
            {
                if (string.Equals(tag, "x", StringComparison.Ordinal))
                {
                    if (i == subtags.Length - 1)
                    {
                        return false;
                    }

                    inPrivateUse = true;
                }
                else if (tag.Length == 1 && (i == subtags.Length - 1 || subtags[i + 1].Length < 2))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
