using System.Reflection;
using System.Text.RegularExpressions;
using abaci_bot.Modules;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace abaci_bot.Tests;

/// <summary>
/// Keeps the human-facing documentation mechanically aligned with the code.
/// These tests only read repository files; they do not need a network or a running bot.
/// </summary>
public class DocumentationContractTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void RelativeLinksInDocumentation_Resolve()
    {
        var documents = new List<string> { Path.Combine(RepoRoot, "README.md") };
        documents.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "docs"), "*.md", SearchOption.AllDirectories));

        var failures = new List<string>();
        foreach (var document in documents)
        {
            var text = File.ReadAllText(document);
            foreach (Match match in Regex.Matches(text, @"\[[^\]]*\]\(([^)]+)\)"))
            {
                var target = match.Groups[1].Value.Trim();
                if (target.StartsWith('#')
                    || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var parts = target.Split('#', 2);
                var pathPart = parts[0];
                var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(document)!, pathPart));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    failures.Add($"{Path.GetRelativePath(RepoRoot, document)} -> {target}");
                    continue;
                }

                if (parts.Length == 2 && File.Exists(resolved) && resolved.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                {
                    if (!ReadAnchors(resolved).Contains(parts[1], StringComparer.OrdinalIgnoreCase))
                    {
                        failures.Add($"{Path.GetRelativePath(RepoRoot, document)} -> {target} (missing anchor)");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, "Unresolved documentation links:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void CodeLinksToRepositoryDocs_Resolve()
    {
        var failures = new List<string>();
        var urlPattern = new Regex(
            @"https://github\.com/openRuyi-Project/abaci-bot/blob/master/(?<path>[^""\s#]+)(#(?<anchor>[^""\s]+))?");

        foreach (var file in Directory.GetFiles(RepoRoot, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(RepoRoot, file);
            if (relative.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                || relative.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || relative.Contains($"{Path.DirectorySeparatorChar}.workbuddy{Path.DirectorySeparatorChar}"))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (Match match in urlPattern.Matches(text))
            {
                var path = Path.Combine(RepoRoot, match.Groups["path"].Value.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path))
                {
                    failures.Add($"{relative} -> {match.Value} (missing file)");
                    continue;
                }

                var anchor = match.Groups["anchor"].Value;
                if (!string.IsNullOrEmpty(anchor)
                    && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    && !ReadAnchors(path).Contains(anchor, StringComparer.OrdinalIgnoreCase))
                {
                    failures.Add($"{relative} -> {match.Value} (missing anchor)");
                }
            }
        }

        Assert.True(failures.Count == 0, "Code documentation links do not resolve:\n" + string.Join("\n", failures));
    }

    private static HashSet<string> ReadAnchors(string markdownPath)
    {
        var anchors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(markdownPath))
        {
            var match = Regex.Match(line, @"^#{1,6}\s+(?<title>.+?)\s*$");
            if (!match.Success)
            {
                continue;
            }

            anchors.Add(Slugify(match.Groups["title"].Value));
        }

        return anchors;
    }

    private static string Slugify(string title)
    {
        var slug = title.ToLowerInvariant();
        slug = Regex.Replace(slug, @"[^a-z0-9\s_-]", string.Empty);
        return slug.Replace(' ', '-');
    }

    [Fact]
    public void LabelProvisioningCommands_CoverEveryManagedLabel()
    {
        var labels = ManagedLabels();
        var docs = File.ReadAllText(Path.Combine(RepoRoot, "docs", "concepts", "labels.md"));
        var commands = Regex.Matches(docs, @"gh label create ""([^""]+)""")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        // Type: Build Failure is a reserved constant and intentionally has no label.
        var expected = labels.Where(label => label != "Type: Build Failure").ToHashSet(StringComparer.Ordinal);

        Assert.True(
            expected.SetEquals(commands),
            "Provisioning commands and managed labels differ.\n" +
            $"Missing commands: {string.Join(", ", expected.Except(commands))}\n" +
            $"Unknown commands: {string.Join(", ", commands.Except(expected))}");
    }

    [Fact]
    public void ModulePrioritiesAndRegistrations_MatchArchitectureTable()
    {
        var documented = new Dictionary<string, int>(StringComparer.Ordinal);
        var architecture = File.ReadAllText(Path.Combine(RepoRoot, "docs", "internals", "architecture.md"));
        foreach (Match match in Regex.Matches(architecture, @"\|\s*\*\*(\d+)\*\*\s*\|\s*`([A-Za-z]+Module)`"))
        {
            documented[match.Groups[2].Value] = int.Parse(match.Groups[1].Value);
        }

        var code = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(Path.Combine(RepoRoot, "Modules"), "*Module.cs", SearchOption.TopDirectoryOnly))
        {
            var text = File.ReadAllText(file);
            var match = Regex.Match(text, @"public\s+int\s+Priority\s*=>\s*(\d+)\s*;");
            if (match.Success)
            {
                code[Path.GetFileNameWithoutExtension(file)] = int.Parse(match.Groups[1].Value);
            }
        }

        Assert.Equal(code, documented);

        var registered = Regex.Matches(
                File.ReadAllText(Path.Combine(RepoRoot, "Program.cs")),
                @"AddSingleton<IPullRequestModule,\s*(\w+)>")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(
            registered.SetEquals(code.Keys),
            $"Registered modules differ from prioritised modules.\nMissing: {string.Join(", ", registered.Except(code.Keys))}\nUnregistered: {string.Join(", ", code.Keys.Except(registered))}");
    }

    [Fact]
    public void EveryOptionProperty_IsMentionedInOptionsReference()
    {
        var optionsDocPath = Path.Combine(RepoRoot, "docs", "reference", "options.md");
        Assert.True(File.Exists(optionsDocPath), "docs/reference/options.md does not exist");
        var optionsText = File.ReadAllText(optionsDocPath);

        var failures = new List<string>();
        foreach (var type in ConfigSchemaCatalog.GetKnownRootOptionsTypes())
        {
            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.CanRead && property.CanWrite)
                .Select(property => property.Name);

            failures.AddRange(properties
                .Where(property => !optionsText.Contains(property, StringComparison.Ordinal))
                .Select(property => $"{type.Name}.{property} missing from docs/reference/options.md"));
        }

        Assert.True(failures.Count == 0, "Options missing from docs/reference/options.md:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void BackgroundServices_AreDocumentedInArchitecture()
    {
        var architecture = File.ReadAllText(Path.Combine(RepoRoot, "docs", "internals", "architecture.md"));
        var programText = File.ReadAllText(Path.Combine(RepoRoot, "Program.cs"));
        var hosted = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(programText, @"AddHostedService<([A-Za-z0-9_]+)>"))
        {
            hosted.Add(match.Groups[1].Value);
        }
        foreach (Match match in Regex.Matches(programText, @"AddHostedService\([^)]*GetRequiredService<([A-Za-z0-9_]+)>"))
        {
            hosted.Add(match.Groups[1].Value);
        }

        var hostedServiceInterface = typeof(IHostedService);
        var expectedHostedServices = typeof(ModuleDocAttribute).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && hostedServiceInterface.IsAssignableFrom(t))
            .Select(t => t.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(
            hosted.SetEquals(expectedHostedServices),
            $"Program.cs AddHostedService registrations [{string.Join(", ", hosted.Order())}] != IHostedService types [{string.Join(", ", expectedHostedServices.Order())}].");

        foreach (var service in hosted)
        {
            Assert.Contains($"### {service}", architecture, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("docs/guides/configure.md", "LocalApplicationData/abaci-bot")]
    [InlineData("docs/guides/configure.md", "$XDG_DATA_HOME/abaci-bot")]
    [InlineData("docs/guides/configure.md", "$HOME/.local/share/abaci-bot")]
    [InlineData("docs/guides/configure.md", "<temp>/abaci-bot-state")]
    [InlineData("docs/reference/options.md", "en-*")]
    [InlineData("docs/reference/options.md", "zh-*")]
    [InlineData("docs/reference/options.md", "0..1440")]
    [InlineData("docs/reference/options.md", "1..60")]
    [InlineData("docs/reference/options.md", "1..72")]
    [InlineData("docs/reference/options.md", "1..500")]
    [InlineData("docs/reference/options.md", "7..365")]
    [InlineData("docs/reference/options.md", "1..168")]
    [InlineData("docs/reference/options.md", "1..28")]
    [InlineData("docs/reference/options.md", "1..365")]
    [InlineData("docs/reference/options.md", "BotDetection:Whitelist")]
    [InlineData("docs/reference/options.md", "\"Direct\"")]
    [InlineData("docs/concepts/safety.md", "lock yes")]
    [InlineData("docs/concepts/safety.md", "archive confirm")]
    [InlineData("docs/guides/troubleshoot.md", "Unarchive pull request")]
    [InlineData("docs/guides/troubleshoot.md", "gh api graphql")]
    public void RequiredOperationalFacts_ArePresentInDocumentation(string relativePath, string expectedToken)
    {
        var fullPath = Path.Combine(RepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullPath), $"{relativePath} does not exist.");

        var text = File.ReadAllText(fullPath);
        Assert.Contains(expectedToken, text, StringComparison.Ordinal);
    }

    [Fact]
    public void RebuildImpactModule_RebuildTierLabels_MatchLabelMutexEngine()
    {
        var mutexGroup = new LabelMutexEngine().NamedMutexGroups
            .Single(g => string.Equals(g.Name, "Rebuild", StringComparison.Ordinal));

        Assert.True(
            mutexGroup.Labels.SetEquals(RebuildImpactModule.RebuildTierLabels),
            "RebuildImpactModule.RebuildTierLabels must match LabelMutexEngine Rebuild Tier group.");
        Assert.Contains(GitHubLabels.WorkflowBlocked, new RebuildImpactModule(
            NSubstitute.Substitute.For<IRpmDependencyService>(),
            Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions()),
            NSubstitute.Substitute.For<IRebuildVerificationOrchestrator>()).ManagedLabels);
    }

    [Fact]
    public void DemoConfigurationComments_StateDefaultsAndBehaviour()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot, "appsettings.demo.jsonc"));
        var failures = new List<string>();

        for (var index = 0; index < lines.Length; index++)
        {
            var match = Regex.Match(lines[index], @"^\s*""([^""]+)""\s*:\s*(.+)$");
            if (!match.Success)
            {
                continue;
            }

            var name = match.Groups[1].Value;
            var value = match.Groups[2].Value.Trim().TrimEnd(',');
            if (value.StartsWith('{'))
            {
                continue;
            }

            var comments = new List<string>();
            for (var cursor = index - 1; cursor >= 0 && lines[cursor].TrimStart().StartsWith("//"); cursor--)
            {
                comments.Add(lines[cursor].Trim().TrimStart('/').Trim());
            }

            var block = string.Join(" ", Enumerable.Reverse(comments));
            if (!block.Contains("Default:", StringComparison.Ordinal)
                && !block.Contains("Required:", StringComparison.Ordinal))
            {
                failures.Add($"{name}: comment must state Default or Required");
                continue;
            }

            if (Regex.IsMatch(value, @"^-?\d+(\.\d+)?$")
                && !block.Contains("Unit:", StringComparison.Ordinal)
                && !block.Contains("Range:", StringComparison.Ordinal))
            {
                failures.Add($"{name}: numeric setting must state Unit or Range");
            }

            if ((value == "true" || value == "false")
                && (!block.Contains("true:", StringComparison.Ordinal) || !block.Contains("false:", StringComparison.Ordinal)))
            {
                failures.Add($"{name}: boolean setting must state true and false behaviour");
            }
        }

        Assert.True(failures.Count == 0, "Configuration comment template violations:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void PullRequestTriggerLists_MatchModuleShouldProcess()
    {
        var failures = new List<string>();

        foreach (var file in Directory.GetFiles(Path.Combine(RepoRoot, "Modules"), "*Module.cs", SearchOption.TopDirectoryOnly))
        {
            var module = Path.GetFileNameWithoutExtension(file);
            var code = File.ReadAllText(file);
            var shouldProcess = Regex.Match(
                code,
                @"public\s+bool\s+ShouldProcess\([^)]*\)\s*\{(?<body>.*?)\n\s{4}\}",
                RegexOptions.Singleline);
            if (!shouldProcess.Success)
            {
                failures.Add($"{module}: Could not locate ShouldProcess method.");
                continue;
            }

            var body = shouldProcess.Groups["body"].Value;
            var codeActions = Regex.Matches(body, @"PullRequestAction\.(\w+)")
                .Select(match => ToSnakeCase(match.Groups[1].Value))
                .ToHashSet(StringComparer.Ordinal);

            var moduleType = typeof(ModuleDocAttribute).Assembly.GetType($"abaci_bot.Modules.{module}");
            var docAttr = moduleType?.GetCustomAttribute<ModuleDocAttribute>(inherit: false);
            if (docAttr == null)
            {
                failures.Add($"{module}: Missing [ModuleDoc] attribute.");
                continue;
            }

            var documentedPrActions = docAttr.Triggers
                .Where(t => t.StartsWith("pull_request.", StringComparison.Ordinal))
                .Select(t => t["pull_request.".Length..].Split(' ', '(')[0].Trim())
                .ToHashSet(StringComparer.Ordinal);

            if (!documentedPrActions.SetEquals(codeActions))
            {
                failures.Add(
                    $"{module}: [ModuleDoc].Triggers pull_request [{string.Join(", ", documentedPrActions.Order())}] != ShouldProcess [{string.Join(", ", codeActions.Order())}]");
            }

            var docIcActions = docAttr.Triggers
                .Where(t => t.StartsWith("issue_comment.", StringComparison.Ordinal))
                .Select(t => t["issue_comment.".Length..].Split(' ', '(')[0].Trim())
                .ToHashSet(StringComparer.Ordinal);
            var icActions = Regex.IsMatch(body, @"\bPullRequestEventType\.IssueComment\b")
                ? Regex.Matches(body, @"IssueCommentAction\.(\w+)")
                    .Select(m => ToSnakeCase(m.Groups[1].Value))
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            if (!docIcActions.SetEquals(icActions))
            {
                failures.Add($"{module}: issue_comment [{string.Join(", ", docIcActions.Order())}] != ShouldProcess [{string.Join(", ", icActions.Order())}]");
            }

            var docRevActions = docAttr.Triggers
                .Where(t => t.StartsWith("pull_request_review.", StringComparison.Ordinal))
                .Select(t => t["pull_request_review.".Length..].Split(' ', '(')[0].Trim())
                .ToHashSet(StringComparer.Ordinal);
            var revActions = Regex.IsMatch(body, @"\bPullRequestEventType\.Review\b")
                ? Regex.Matches(body, @"PullRequestReviewAction\.(\w+)")
                    .Select(m => ToSnakeCase(m.Groups[1].Value))
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            if (!docRevActions.SetEquals(revActions))
            {
                failures.Add($"{module}: pull_request_review [{string.Join(", ", docRevActions.Order())}] != ShouldProcess [{string.Join(", ", revActions.Order())}]");
            }

            var docRcActions = docAttr.Triggers
                .Where(t => t.StartsWith("pull_request_review_comment.", StringComparison.Ordinal))
                .Select(t => t["pull_request_review_comment.".Length..].Split(' ', '(')[0].Trim())
                .ToHashSet(StringComparer.Ordinal);
            var rcActions = Regex.IsMatch(body, @"\bPullRequestEventType\.ReviewComment\b")
                ? Regex.Matches(body, @"PullRequestReviewCommentAction\.(\w+)")
                    .Select(m => ToSnakeCase(m.Groups[1].Value))
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            if (!docRcActions.SetEquals(rcActions))
            {
                failures.Add($"{module}: pull_request_review_comment [{string.Join(", ", docRcActions.Order())}] != ShouldProcess [{string.Join(", ", rcActions.Order())}]");
            }

            var hasAbiResult = body.Contains("AbiResult != null", StringComparison.Ordinal);
            var hasWorkflowRun = docAttr.Triggers.Contains("workflow_run.completed", StringComparer.Ordinal);
            if (hasAbiResult != hasWorkflowRun)
            {
                failures.Add($"{module}: workflow_run.completed trigger ({hasWorkflowRun}) != ShouldProcess AbiResult ({hasAbiResult}).");
            }
        }

        var sectionsByName = ConfigSchemaCatalog.BuildSections()
            .ToDictionary(s => s.SectionName, s => s, StringComparer.Ordinal);
        foreach (var entry in ModuleDocsGenerator.DiscoverModuleDocs())
        {
            if (entry.Attribute.Kind == ModuleDocKind.Service)
            {
                var nonSchedule = entry.Attribute.Triggers
                    .Where(t => !Regex.IsMatch(t, @"^schedule\s*\([^)]+\)$", RegexOptions.CultureInvariant))
                    .ToList();
                if (nonSchedule.Count > 0)
                {
                    failures.Add($"{entry.ImplementingType.Name}: service Kind=Service declares non-schedule triggers [{string.Join(", ", nonSchedule)}].");
                }
            }

            foreach (var trigger in entry.Attribute.Triggers)
            {
                var schedMatch = Regex.Match(trigger, @"^schedule\s*\(([^)]+)\)$", RegexOptions.CultureInvariant);
                if (!schedMatch.Success)
                {
                    continue;
                }

                var optionName = schedMatch.Groups[1].Value.Trim();
                var schedField = !string.IsNullOrWhiteSpace(entry.Attribute.OptionsSection) &&
                                 sectionsByName.TryGetValue(entry.Attribute.OptionsSection, out var section)
                    ? section.Fields.FirstOrDefault(f => string.Equals(f.Name, optionName, StringComparison.Ordinal))
                    : null;
                var isTimeInterval = schedField != null &&
                    schedField.Kind is ConfigFieldKind.Integer or ConfigFieldKind.Number &&
                    (schedField.Name.EndsWith("Hours", StringComparison.Ordinal) ||
                     schedField.Name.EndsWith("Minutes", StringComparison.Ordinal) ||
                     schedField.Name.EndsWith("Seconds", StringComparison.Ordinal) ||
                     (schedField.Unit?.Contains("hour", StringComparison.OrdinalIgnoreCase) ?? false));
                if (!isTimeInterval)
                {
                    failures.Add(
                        $"{entry.ImplementingType.Name}: schedule trigger '{trigger}' must reference a time-interval property in section '{entry.Attribute.OptionsSection}'.");
                }
            }
        }

        Assert.True(failures.Count == 0, "Trigger event drift:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void ReferencedTestFiles_Exist()
    {
        var documents = new List<string> { Path.Combine(RepoRoot, "README.md") };
        documents.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "docs"), "*.md", SearchOption.AllDirectories));

        var existing = Directory.GetFiles(Path.Combine(RepoRoot, "tests"), "*Tests.cs", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .ToHashSet(StringComparer.Ordinal);

        var missing = new List<string>();
        foreach (var document in documents)
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(document), @"([A-Za-z0-9_]+Tests\.cs)"))
            {
                var name = match.Groups[1].Value;
                if (!existing.Contains(name))
                {
                    missing.Add($"{Path.GetRelativePath(RepoRoot, document)} -> {name}");
                }
            }
        }

        Assert.True(missing.Count == 0, "Documentation references missing test files:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void MutexGroups_MatchLabelsDocumentation()
    {
        var namedCodeGroups = new LabelMutexEngine().NamedMutexGroups;
        var labelsText = File.ReadAllText(Path.Combine(RepoRoot, "docs", "concepts", "labels.md"));

        var mutexSection = Regex.Match(labelsText, @"### Mutex groups\r?\n(?<body>[\s\S]*?)### Managed labels");
        Assert.True(mutexSection.Success, "docs/concepts/labels.md is missing generated '### Mutex groups' section.");

        var docGroups = Regex.Matches(mutexSection.Groups["body"].Value, @"^\|\s*\*\*(?<name>[^*]+)\*\*\s*\|\s*(?<labels>[^|]+)\|", RegexOptions.Multiline)
            .Select(m =>
            {
                var labels = Regex.Matches(m.Groups["labels"].Value, "`([^`]+)`")
                    .Select(lbl => lbl.Groups[1].Value.Trim())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                return (Name: m.Groups["name"].Value.Trim(), Labels: labels);
            })
            .ToList();

        Assert.Equal(namedCodeGroups.Count, docGroups.Count);
        for (int i = 0; i < namedCodeGroups.Count; i++)
        {
            Assert.Equal(namedCodeGroups[i].Name, docGroups[i].Name);
            Assert.True(
                namedCodeGroups[i].Labels.SetEquals(docGroups[i].Labels),
                $"docs/concepts/labels.md mutex group '{namedCodeGroups[i].Name}' drifted: doc=[{string.Join(", ", docGroups[i].Labels)}], code=[{string.Join(", ", namedCodeGroups[i].Labels)}]");
        }
    }

    private static string ToSnakeCase(string value)
    {
        return Regex.Replace(value, "(?<!^)([A-Z])", "_$1").ToLowerInvariant();
    }

    private static List<string> ManagedLabels()
    {
        return typeof(GitHubLabels)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToList();
    }
}
