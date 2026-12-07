using System.Text.RegularExpressions;
using Xunit;

namespace abaci_bot.Tests;

/// <summary>
/// Automated style and structural gates enforcing docs/style-guide.md
/// (Google Developer Documentation Style Guide and The Good Docs Project).
/// </summary>
public class DocumentationStyleTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static readonly Regex BannedWordsRegex = new(
        @"(?<!\w)(?:e\.g\.|i\.e\.|simply|just|easy|easily|obviously|whitelist|blacklist)(?!\w)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ApprovedRootDocs = new(StringComparer.OrdinalIgnoreCase)
    {
        "docs/index.md",
        "docs/quickstart.md",
        "docs/style-guide.md"
    };

    private static readonly HashSet<string> ApprovedSubdirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "concepts",
        "guides",
        "reference",
        "internals"
    };

    private static readonly HashSet<string> AllowedGerundHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "Troubleshooting"
    };

    private static List<string> GetAllDocumentationFiles()
    {
        var files = new List<string> { Path.Combine(RepoRoot, "README.md") };
        files.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "docs"), "*.md", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.Ordinal));
        return files;
    }

    [Fact]
    public void DocumentationTree_MatchesApprovedStructure()
    {
        Assert.False(Directory.Exists(Path.Combine(RepoRoot, "docs", "modules")),
            "Legacy docs/modules/ directory must not exist.");
        Assert.False(Directory.Exists(Path.Combine(RepoRoot, "docs", "advanced")),
            "Legacy docs/advanced/ directory must not exist.");

        var files = GetAllDocumentationFiles();
        Assert.True(files.Count <= 18, $"Expected <= 18 documentation files, found {files.Count}.");

        var indexPath = Path.Combine(RepoRoot, "docs", "index.md");
        Assert.True(File.Exists(indexPath), "docs/index.md must exist.");
        var indexLinks = Regex.Matches(File.ReadAllText(indexPath), @"\[[^\]]+\]\(([^)#]+)")
            .Select(m => m.Groups[1].Value.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var failures = new List<string>();
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            if (string.Equals(rel, "README.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!rel.StartsWith("docs/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var underDocs = rel["docs/".Length..];
            var segments = underDocs.Split('/');
            if (segments.Length == 1)
            {
                if (!ApprovedRootDocs.Contains(rel))
                {
                    failures.Add($"Unapproved root doc '{rel}'.");
                }
            }
            else if (segments.Length == 2)
            {
                if (!ApprovedSubdirectories.Contains(segments[0]))
                {
                    failures.Add($"Unapproved subdirectory in '{rel}'.");
                }
            }
            else
            {
                failures.Add($"Unexpected nested documentation path '{rel}'.");
            }

            if (!string.Equals(rel, "docs/index.md", StringComparison.OrdinalIgnoreCase) &&
                !indexLinks.Contains(underDocs))
            {
                failures.Add($"Orphan documentation page '{rel}' is not linked from docs/index.md.");
            }
        }

        Assert.True(failures.Count == 0, "Documentation tree violations:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EveryMarkdownDoc_HasSingleH1_AndValidHeadingHierarchy()
    {
        var failures = new List<string>();

        foreach (var file in GetAllDocumentationFiles())
        {
            var rel = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            var h1Count = 0;
            var prevLevel = 0;
            var inFence = false;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }

                if (inFence)
                {
                    continue;
                }

                var match = Regex.Match(line, @"^(#{1,6})\s+(.+)$");
                if (!match.Success)
                {
                    continue;
                }

                var level = match.Groups[1].Value.Length;
                if (level == 1)
                {
                    h1Count++;
                }

                if (prevLevel > 0 && level > prevLevel + 1)
                {
                    failures.Add($"{rel}:{i + 1}: skipped heading level from H{prevLevel} to H{level} ('{line}')");
                }

                prevLevel = level;
            }

            if (h1Count != 1)
            {
                failures.Add($"{rel}: expected exactly 1 H1 heading, found {h1Count}.");
            }
        }

        Assert.True(failures.Count == 0, "Heading hierarchy violations:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void Headings_FollowStyleConventions()
    {
        var failures = new List<string>();

        foreach (var file in GetAllDocumentationFiles())
        {
            var rel = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            var inFence = false;
            var lines = File.ReadAllLines(file);

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }

                if (inFence)
                {
                    continue;
                }

                var match = Regex.Match(line, @"^(#{1,6})\s+(.+?)\s*$");
                if (!match.Success)
                {
                    continue;
                }

                var level = match.Groups[1].Value.Length;
                var title = match.Groups[2].Value;
                if (Regex.IsMatch(title, @"^\d+\.?\s+"))
                {
                    failures.Add($"{rel}:{i + 1}: heading must not start with a number ('{title}')");
                }

                if (title.EndsWith('.') || title.EndsWith(':'))
                {
                    failures.Add($"{rel}:{i + 1}: heading must not end with punctuation ('{title}')");
                }

                if (level <= 2)
                {
                    var trimmedTitle = title.StartsWith("Optional:", StringComparison.OrdinalIgnoreCase)
                        ? title["Optional:".Length..].TrimStart()
                        : title;
                    var firstWord = Regex.Match(trimmedTitle, @"^[A-Za-z]+").Value;
                    if (firstWord.EndsWith("ing", StringComparison.OrdinalIgnoreCase) &&
                        !AllowedGerundHeadings.Contains(firstWord))
                    {
                        failures.Add($"{rel}:{i + 1}: H{level} heading must not start with -ing verb '{firstWord}' ('{title}')");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, "Heading style violations:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void ProseLines_RespectMaxLength()
    {
        const int maxLength = 200;
        var failures = new List<string>();

        foreach (var file in GetAllDocumentationFiles())
        {
            var rel = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            var inFence = false;
            var lines = File.ReadAllLines(file);

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }

                if (inFence ||
                    line.TrimStart().StartsWith('|') ||
                    line.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("https://", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("](", StringComparison.Ordinal))
                {
                    continue;
                }

                if (line.Length > maxLength)
                {
                    failures.Add($"{rel}:{i + 1}: prose line length {line.Length} exceeds {maxLength}");
                }
            }
        }

        Assert.True(failures.Count == 0, "Prose line length violations:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void Prose_AvoidsBannedWordsAndLatinAbbreviations()
    {
        var failures = new List<string>();

        foreach (var file in GetAllDocumentationFiles())
        {
            var rel = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            if (string.Equals(rel, "docs/style-guide.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var inFence = false;
            var lines = File.ReadAllLines(file);

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }

                if (inFence)
                {
                    continue;
                }

                var withoutInlineCode = Regex.Replace(line, @"`[^`]*`", string.Empty);
                foreach (Match match in BannedWordsRegex.Matches(withoutInlineCode))
                {
                    failures.Add($"{rel}:{i + 1}: banned word '{match.Value}' in \"{line.Trim()}\"");
                }
            }
        }

        Assert.True(failures.Count == 0, "Banned word violations:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void OptionsReference_AvoidsEmptyZeroBoilerplate()
    {
        var path = Path.Combine(RepoRoot, "docs", "reference", "options.md");
        Assert.True(File.Exists(path), "docs/reference/options.md must exist.");

        var text = File.ReadAllText(path);
        Assert.DoesNotContain("Empty/zero:", text, StringComparison.OrdinalIgnoreCase);
    }
}
