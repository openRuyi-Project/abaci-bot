using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace abaci_bot.Tests;

public partial class ModuleDocumentationContractTests
{
    private static readonly string RepoRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void DocsGenerated_MatchesRepository()
    {
        var updateMode = string.Equals(
            Environment.GetEnvironmentVariable("UPDATE_DOCS"),
            "1",
            StringComparison.Ordinal);

        if (updateMode && string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Fail("UPDATE_DOCS=1 is not allowed when CI=true.");
        }

        var results = ModuleDocsGenerator.ProcessRepository(RepoRoot, writeChanges: updateMode);
        Assert.NotEmpty(results);

        if (updateMode)
        {
            return;
        }

        var mismatches = results.Where(r => !r.IsMatch).ToList();
        if (mismatches.Count > 0)
        {
            var first = mismatches[0];
            Assert.Fail(
                $"Generated documentation region(s) out of sync in {mismatches.Count} file(s), first: '{first.RelativePath}'. " +
                "Regenerate with: UPDATE_DOCS=1 dotnet test --filter DocsGenerated_MatchesRepository");
        }
    }

    [Fact]
    public void ModuleDocMetadata_IsCompleteAndValid()
    {
        var moduleInterface = typeof(IPullRequestModule);
        var moduleTypes = typeof(ModuleDocAttribute).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && moduleInterface.IsAssignableFrom(t))
            .ToList();

        Assert.NotEmpty(moduleTypes);

        var validSections = ConfigSchemaCatalog.BuildSections()
            .Select(s => s.SectionName)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var type in moduleTypes)
        {
            var attr = type.GetCustomAttribute<ModuleDocAttribute>(inherit: false);
            Assert.NotNull(attr);
            Assert.False(string.IsNullOrWhiteSpace(attr!.Slug), $"{type.Name} [ModuleDoc].Slug must not be empty.");
        }

        var entries = ModuleDocsGenerator.DiscoverModuleDocs();
        Assert.True(entries.Count >= moduleTypes.Count);

        foreach (var entry in entries)
        {
            var attr = entry.Attribute;
            var userPage = Path.Combine(RepoRoot, "docs", "modules", $"{attr.Slug}.md");
            var internalsPage = Path.Combine(RepoRoot, "docs", "internals", $"{attr.Slug}.md");
            Assert.True(File.Exists(userPage), $"Missing user doc '{userPage}' for '{entry.ImplementingType.Name}'.");
            Assert.True(File.Exists(internalsPage), $"Missing internals doc '{internalsPage}' for '{entry.ImplementingType.Name}'.");

            if (!string.IsNullOrWhiteSpace(attr.OptionsSection))
            {
                Assert.True(
                    validSections.Contains(attr.OptionsSection),
                    $"Unknown OptionsSection '{attr.OptionsSection}' on '{entry.ImplementingType.Name}'.");
            }

            if (attr.Kind == ModuleDocKind.Module)
            {
                Assert.True(
                    moduleInterface.IsAssignableFrom(entry.ImplementingType),
                    $"'{entry.ImplementingType.Name}' has Kind=Module but does not implement IPullRequestModule.");
            }
            else if (attr.Kind == ModuleDocKind.Service)
            {
                Assert.True(
                    typeof(IHostedService).IsAssignableFrom(entry.ImplementingType),
                    $"'{entry.ImplementingType.Name}' has Kind=Service but does not implement IHostedService.");
            }
        }

        var readme = File.ReadAllText(Path.Combine(RepoRoot, "README.md"));
        Assert.Contains("<!-- docs:begin capabilities -->", readme, StringComparison.Ordinal);
        Assert.Contains("<!-- docs:end capabilities -->", readme, StringComparison.Ordinal);

        var allowedInternalHostedServices = new HashSet<string>(StringComparer.Ordinal)
        {
            "AbiEngineProbe",
            "ConversationGuardPermissionProbe",
            "EphemeralReplyService",
            "LockSweepService",
            "MilestoneBackfillSweepService",
            "PackageUpdatePermissionProbe",
            "RebuildMetadataRefreshService",
            "SpdxMetadataRefreshService",
            "StaleLifecycleService",
            "WebhookDispatcher",
            "WebhookInboxReplayService"
        };

        var hostedServiceInterface = typeof(IHostedService);
        var hostedServices = typeof(ModuleDocAttribute).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && hostedServiceInterface.IsAssignableFrom(t))
            .ToList();

        foreach (var serviceType in hostedServices)
        {
            var hasDoc = serviceType.GetCustomAttribute<ModuleDocAttribute>(inherit: false) != null;
            Assert.True(
                hasDoc || allowedInternalHostedServices.Contains(serviceType.Name),
                $"IHostedService '{serviceType.Name}' must either carry [ModuleDoc] or be listed in allowedInternalHostedServices.");
        }
        var programText = File.ReadAllText(Path.Combine(RepoRoot, "Program.cs"));
        var registeredHostedServices = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(programText, @"AddHostedService<([A-Za-z0-9_]+)>"))
        {
            registeredHostedServices.Add(match.Groups[1].Value);
        }
        foreach (Match match in Regex.Matches(programText, @"AddHostedService\([^)]*GetRequiredService<([A-Za-z0-9_]+)>"))
        {
            registeredHostedServices.Add(match.Groups[1].Value);
        }

        var expectedHostedServices = hostedServices.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.True(
            registeredHostedServices.SetEquals(expectedHostedServices),
            $"Program.cs AddHostedService registrations [{string.Join(", ", registeredHostedServices.Order())}] != IHostedService types [{string.Join(", ", expectedHostedServices.Order())}].");
    }

    [Fact]
    public void UserModulePages_SatisfyCodeContracts()
    {
        var entriesBySlug = ModuleDocsGenerator.DiscoverModuleDocs()
            .GroupBy(e => e.Attribute.Slug, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var modulesDir = Path.Combine(RepoRoot, "docs", "modules");
        var files = Directory.GetFiles(modulesDir, "*.md", SearchOption.TopDirectoryOnly)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            var slug = Path.GetFileNameWithoutExtension(file);
            var raw = File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Contains($"../internals/{slug}.md", raw, StringComparison.Ordinal);

            if (entriesBySlug.TryGetValue(slug, out var slugEntries))
            {
                Assert.Contains("<!-- docs:begin at-a-glance -->", raw, StringComparison.Ordinal);
                Assert.Contains("<!-- docs:end at-a-glance -->", raw, StringComparison.Ordinal);

                if (slugEntries.Any(e => !string.IsNullOrWhiteSpace(e.Attribute.OptionsSection)))
                {
                    Assert.Contains("<!-- docs:begin configuration-basic -->", raw, StringComparison.Ordinal);
                    Assert.Contains("<!-- docs:end configuration-basic -->", raw, StringComparison.Ordinal);
                    var configMatch = Regex.Match(raw, @"<!--\s*docs:begin\s+configuration-basic\s*-->\n([\s\S]*?)<!--\s*docs:end\s+configuration-basic\s*-->");
                    Assert.True(configMatch.Success, $"{slug}.md configuration-basic region must be well-formed.");
                    var configRows = configMatch.Groups[1].Value
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Count(l => l.StartsWith('|') && !l.StartsWith("| Option |", StringComparison.Ordinal) && !l.StartsWith("|---|", StringComparison.Ordinal));
                    Assert.True(configRows >= 1, $"{slug}.md configuration-basic table must contain at least 1 option row.");
                }

                if (slugEntries.Any(e => e.ManagedLabels.Count > 0 || e.Attribute.Writes.Contains("labels", StringComparer.OrdinalIgnoreCase)))
                {
                    Assert.Contains("<!-- docs:begin labels -->", raw, StringComparison.Ordinal);
                    Assert.Contains("<!-- docs:end labels -->", raw, StringComparison.Ordinal);
                    var labelsMatch = Regex.Match(raw, @"<!--\s*docs:begin\s+labels\s*-->\n([\s\S]*?)<!--\s*docs:end\s+labels\s*-->");
                    Assert.True(labelsMatch.Success, $"{slug}.md labels region must be well-formed.");
                    var dataRows = labelsMatch.Groups[1].Value
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Count(l => l.StartsWith('|') && !l.StartsWith("| Label |", StringComparison.Ordinal) && !l.StartsWith("|---|", StringComparison.Ordinal));
                    Assert.True(dataRows >= 1, $"{slug}.md labels table must contain at least 1 label row.");
                }
            }
        }
    }

    [Fact]
    public void UpdateRepositoryRegions_MalformedBeginRegion_ThrowsWithoutPartialWrites()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"docs-gen-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "docs", "modules"));
            File.WriteAllText(Path.Combine(tempRoot, "README.md"), "<!-- docs:begin capabilities -->\nstale\n<!-- docs:end capabilities -->\n");
            var malformedPath = Path.Combine(tempRoot, "docs", "modules", "ai-assistance.md");
            File.WriteAllText(malformedPath, "<!-- docs:begin at-a-glance -->\nunclosed\n");

            var ex = Assert.Throws<InvalidOperationException>(() =>
                ModuleDocsGenerator.ProcessRepository(tempRoot, writeChanges: true));
            Assert.Contains("ai-assistance.md", ex.Message, StringComparison.Ordinal);
            Assert.Contains("stale", File.ReadAllText(Path.Combine(tempRoot, "README.md")), StringComparison.Ordinal);
            Assert.Contains("unclosed", File.ReadAllText(malformedPath), StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(tempRoot, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ValidateJsonFields_RejectsInvalidAllowedValuesRangeStringMapAndObjectArray()
    {
        var botState = ConfigSchemaCatalog.BuildSections()
            .Single(s => string.Equals(s.SectionName, "BotState", StringComparison.Ordinal));
        var stale = ConfigSchemaCatalog.BuildSections()
            .Single(s => string.Equals(s.SectionName, "StaleLifecycle", StringComparison.Ordinal));
        var wip = ConfigSchemaCatalog.BuildSections()
            .Single(s => string.Equals(s.SectionName, "WipDraft", StringComparison.Ordinal));

        using var unsupportedLocale = JsonDocument.Parse("{\"DefaultLocale\": \"fr\"}");
        var ex1 = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("bot-control-plane", "BotState", unsupportedLocale.RootElement, botState.Fields));
        Assert.Contains("DefaultLocale", ex1.Message, StringComparison.Ordinal);

        using var fractionalInteger = JsonDocument.Parse("{\"LocaleRetentionDays\": 1.5}");
        var exInteger = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("bot-control-plane", "BotState", fractionalInteger.RootElement, botState.Fields));
        Assert.Contains("LocaleRetentionDays", exInteger.Message, StringComparison.Ordinal);

        using var belowLowerBound = JsonDocument.Parse("{\"LocaleRetentionDays\": 0}");
        var exLowerBound = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("bot-control-plane", "BotState", belowLowerBound.RootElement, botState.Fields));
        Assert.Contains("LocaleRetentionDays", exLowerBound.Message, StringComparison.Ordinal);

        using var badRange = JsonDocument.Parse("{\"StaleDays\": 0}");
        var ex2 = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("stale-lifecycle", "StaleLifecycle", badRange.RootElement, stale.Fields));
        Assert.Contains("StaleDays", ex2.Message, StringComparison.Ordinal);

        using var badMap = JsonDocument.Parse("{\"RepositoryDefaultLocales\": {\"org/repo\": 123}}");
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("bot-control-plane", "BotState", badMap.RootElement, botState.Fields));

        using var badObjArray = JsonDocument.Parse(
            "{\"DocumentationLinks\": [{\"Title\": \"x\", \"Url\": \"https://example.com\", \"UnknownField\": \"x\"}]}");
        var ex4 = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("wip-draft", "WipDraft", badObjArray.RootElement, wip.Fields));
        Assert.Contains("UnknownField", ex4.Message, StringComparison.Ordinal);

        using var missingRequiredItemField = JsonDocument.Parse("{\"DocumentationLinks\": [{\"Title\": \"x\"}]}");
        var ex5 = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("wip-draft", "WipDraft", missingRequiredItemField.RootElement, wip.Fields));
        Assert.Contains("Url", ex5.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateJsonFields_AcceptsWildcardLocaleAndInRangeInteger()
    {
        var botState = ConfigSchemaCatalog.BuildSections()
            .Single(s => string.Equals(s.SectionName, "BotState", StringComparison.Ordinal));

        using var wildcardLocale = JsonDocument.Parse("{\"DefaultLocale\": \"en-US\"}");
        ValidateJsonFields("bot-control-plane", "BotState", wildcardLocale.RootElement, botState.Fields);

        using var inRangeInteger = JsonDocument.Parse("{\"LocaleRetentionDays\": 30}");
        ValidateJsonFields("bot-control-plane", "BotState", inRangeInteger.RootElement, botState.Fields);
    }

    [Fact]
    public void ValidateJsonFields_RejectsRelativePathForStateDirectory()
    {
        var botState = ConfigSchemaCatalog.BuildSections()
            .Single(s => string.Equals(s.SectionName, "BotState", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse("{\"StateDirectory\": \"state\"}");
        var ex = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("bot-control-plane", "BotState", doc.RootElement, botState.Fields));
        Assert.Contains("StateDirectory", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatDefault_SerializesEmptyAndNonEmptyMapsAndObjectArrays()
    {
        var emptyMap = new Dictionary<string, string>();
        var nonEmptyMap = new Dictionary<string, string> { ["org/repo"] = "zh" };
        var emptyLinks = new List<Options.DocumentationLink>();
        var nonEmptyLinks = new List<Options.DocumentationLink>
        {
            new() { Title = "Guide", Url = "https://example.com" }
        };

        Assert.Equal("`{}`", ModuleDocsGenerator.FormatDefault(emptyMap, ConfigFieldKind.StringMap));
        Assert.Equal("`{\"org/repo\":\"zh\"}`", ModuleDocsGenerator.FormatDefault(nonEmptyMap, ConfigFieldKind.StringMap));
        Assert.Equal("`[]`", ModuleDocsGenerator.FormatDefault(emptyLinks, ConfigFieldKind.ObjectArray));

        var formattedLinks = ModuleDocsGenerator.FormatDefault(nonEmptyLinks, ConfigFieldKind.ObjectArray);
        Assert.Contains("https://example.com", formattedLinks, StringComparison.Ordinal);
        Assert.DoesNotContain("System.Collections", formattedLinks, StringComparison.Ordinal);
        Assert.DoesNotContain("DocumentationLink", formattedLinks, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadStaticManagedLabels_ThrowsWhenTypeWritesLabelsWithoutStaticProperty()
    {
        var attr = new ModuleDocAttribute
        {
            Slug = "x",
            DisplayName = "X",
            Summary = "S",
            Writes = ["labels"]
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ModuleDocsGenerator.ReadStaticManagedLabels(typeof(object), attr));
        Assert.Contains("ManagedLabels", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UserModulePages_ConfigBlocksAndKeyReferences_MatchConfigSchemaCatalog()
    {
        var sectionsByName = ConfigSchemaCatalog.BuildSections()
            .ToDictionary(s => s.SectionName, s => s, StringComparer.Ordinal);
        var entriesBySlug = ModuleDocsGenerator.DiscoverModuleDocs()
            .GroupBy(e => e.Attribute.Slug, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var docDirs = new[]
        {
            Path.Combine(RepoRoot, "docs", "modules"),
            Path.Combine(RepoRoot, "docs", "advanced"),
            Path.Combine(RepoRoot, "docs", "internals")
        };

        foreach (var dir in docDirs.Where(Directory.Exists))
        {
            var isModulesDir = dir.EndsWith("modules", StringComparison.OrdinalIgnoreCase);
            foreach (var file in Directory.GetFiles(dir, "*.md", SearchOption.TopDirectoryOnly))
            {
                var slug = Path.GetFileNameWithoutExtension(file);
                var raw = File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal);

                var jsonFenceOpenCount = Regex.Matches(
                    raw,
                    @"^```json$",
                    RegexOptions.Multiline | RegexOptions.CultureInvariant).Count;
                var jsonBlocks = Regex.Matches(
                    raw,
                    @"^```json\n([\s\S]*?)^```$",
                    RegexOptions.Multiline | RegexOptions.CultureInvariant);
                Assert.True(
                    jsonFenceOpenCount == jsonBlocks.Count,
                    $"{slug}.md has {jsonFenceOpenCount} ```json fence(s) but only {jsonBlocks.Count} are closed.");

                foreach (Match jsonMatch in jsonBlocks)
                {
                    using var doc = JsonDocument.Parse(jsonMatch.Groups[1].Value);
                    Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);

                    foreach (var sectionProp in doc.RootElement.EnumerateObject())
                    {
                        Assert.True(
                            sectionsByName.TryGetValue(sectionProp.Name, out var section),
                            $"{slug}.md JSON example references unknown section '{sectionProp.Name}'.");

                        if (isModulesDir && entriesBySlug.TryGetValue(slug, out var slugEntries))
                        {
                            var allowedSections = slugEntries
                                .Select(e => e.Attribute.OptionsSection)
                                .Where(s => !string.IsNullOrWhiteSpace(s))
                                .ToHashSet(StringComparer.Ordinal);
                            if (allowedSections.Count > 0)
                            {
                                Assert.True(
                                    allowedSections.Contains(sectionProp.Name),
                                    $"{slug}.md JSON example references section '{sectionProp.Name}' which does not match its [ModuleDoc].OptionsSection.");
                            }
                        }

                        if (sectionProp.Value.ValueKind == JsonValueKind.Object)
                        {
                            ValidateJsonFields(slug, sectionProp.Name, sectionProp.Value, section!.Fields);
                        }
                    }
                }

                if (!isModulesDir)
                {
                    continue;
                }

                foreach (Match keyMatch in Regex.Matches(raw, @"`([A-Z][A-Za-z0-9]+):([A-Z][A-Za-z0-9]+)(?::([A-Z][A-Za-z0-9]+))?`"))
                {
                    var sectionName = keyMatch.Groups[1].Value;
                    if (!sectionsByName.TryGetValue(sectionName, out var section))
                    {
                        continue;
                    }

                    var fieldName = keyMatch.Groups[2].Value;
                    var field = section.Fields.FirstOrDefault(f => string.Equals(f.Name, fieldName, StringComparison.Ordinal));
                    Assert.True(field != null, $"{slug}.md references unknown option '{sectionName}:{fieldName}'.");

                    if (keyMatch.Groups[3].Success)
                    {
                        var subName = keyMatch.Groups[3].Value;
                        Assert.True(
                            field!.NestedFields.Any(nf => string.Equals(nf.Name, subName, StringComparison.Ordinal)),
                            $"{slug}.md references unknown nested option '{sectionName}:{fieldName}:{subName}'.");
                    }
                }
            }
        }
    }

    private static void ValidateJsonFields(
        string slug,
        string prefix,
        JsonElement obj,
        IReadOnlyList<ConfigFieldDescriptor> fields)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            var field = fields.FirstOrDefault(f => string.Equals(f.Name, prop.Name, StringComparison.Ordinal));
            Assert.True(field != null, $"{slug}.md JSON example references unknown key '{prefix}:{prop.Name}'.");

            var isNullable = !field!.ClrType.IsValueType || Nullable.GetUnderlyingType(field.ClrType) != null;
            var kindOk = (prop.Value.ValueKind == JsonValueKind.Null && isNullable) || field.Kind switch
            {
                ConfigFieldKind.Boolean => prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                ConfigFieldKind.Integer or ConfigFieldKind.Number => prop.Value.ValueKind == JsonValueKind.Number,
                ConfigFieldKind.String or ConfigFieldKind.Enum => prop.Value.ValueKind == JsonValueKind.String,
                ConfigFieldKind.StringArray or ConfigFieldKind.ObjectArray => prop.Value.ValueKind == JsonValueKind.Array,
                ConfigFieldKind.NestedObject or ConfigFieldKind.StringMap => prop.Value.ValueKind == JsonValueKind.Object,
                _ => true
            };
            Assert.True(kindOk, $"{slug}.md JSON example key '{prefix}:{prop.Name}' has kind {prop.Value.ValueKind}, expected {field.Kind}.");

            if (field.Kind == ConfigFieldKind.Integer && prop.Value.ValueKind == JsonValueKind.Number)
            {
                Assert.True(
                    prop.Value.TryGetInt64(out _),
                    $"{slug}.md JSON example key '{prefix}:{prop.Name}' must be an integer, found {prop.Value.GetRawText()}.");
            }

            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var strVal = prop.Value.GetString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(strVal) &&
                    ((field.Format?.Contains("absolute", StringComparison.OrdinalIgnoreCase) ?? false) ||
                     (field.Description?.Contains("Absolute", StringComparison.Ordinal) ?? false)) &&
                    !(field.Format?.Contains("or ", StringComparison.OrdinalIgnoreCase) ?? false) &&
                    !(field.Format?.Contains("PATH", StringComparison.Ordinal) ?? false) &&
                    !(field.Description?.Contains("PATH", StringComparison.Ordinal) ?? false))
                {
                    Assert.True(
                        Path.IsPathRooted(strVal) || Uri.TryCreate(strVal, UriKind.Absolute, out _),
                        $"{slug}.md JSON example key '{prefix}:{prop.Name}' must be an absolute path or URL, got '{strVal}'.");
                }

                if (field.Kind == ConfigFieldKind.Enum)
                {
                    var effectiveEnum = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
                    Assert.True(
                        Enum.GetNames(effectiveEnum).Contains(strVal, StringComparer.Ordinal),
                        $"{slug}.md JSON example key '{prefix}:{prop.Name}' has invalid enum value '{strVal}'.");
                }
                else if (!string.IsNullOrWhiteSpace(field.AllowedValues))
                {
                    var quotedAllowed = Regex.Matches(field.AllowedValues, "\"([^\"]+)\"")
                        .Select(m => m.Groups[1].Value)
                        .ToList();
                    if (quotedAllowed.Count > 0)
                    {
                        var allowedMatch = quotedAllowed.Any(allowed => allowed.EndsWith('*')
                            ? !strVal.Contains('*', StringComparison.Ordinal) &&
                              strVal.StartsWith(allowed[..^1], StringComparison.OrdinalIgnoreCase)
                            : string.Equals(allowed, strVal, StringComparison.OrdinalIgnoreCase));
                        Assert.True(
                            allowedMatch,
                            $"{slug}.md JSON example key '{prefix}:{prop.Name}' value '{strVal}' not in allowed values [{string.Join(", ", quotedAllowed)}].");
                    }
                }
            }

            if (prop.Value.ValueKind == JsonValueKind.Number && !string.IsNullOrWhiteSpace(field.Range))
            {
                ValidateNumericRange(slug, $"{prefix}:{prop.Name}", prop.Value.GetDouble(), field.Range);
            }

            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                if (field.Kind == ConfigFieldKind.StringArray)
                {
                    foreach (var elem in prop.Value.EnumerateArray())
                    {
                        Assert.Equal(JsonValueKind.String, elem.ValueKind);
                    }
                }
                else if (field.Kind == ConfigFieldKind.ObjectArray)
                {
                    foreach (var elem in prop.Value.EnumerateArray())
                    {
                        Assert.Equal(JsonValueKind.Object, elem.ValueKind);
                        if (field.ItemFields.Count > 0)
                        {
                            foreach (var requiredItemField in field.ItemFields.Where(f => f.Required))
                            {
                                Assert.True(
                                    elem.TryGetProperty(requiredItemField.Name, out _),
                                    $"{slug}.md JSON example '{prefix}:{prop.Name}[]' is missing required item field '{requiredItemField.Name}'.");
                            }

                            ValidateJsonFields(slug, $"{prefix}:{prop.Name}[]", elem, field.ItemFields);
                        }
                    }
                }
            }

            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                if (field.Kind == ConfigFieldKind.StringMap)
                {
                    foreach (var mapEntry in prop.Value.EnumerateObject())
                    {
                        Assert.Equal(JsonValueKind.String, mapEntry.Value.ValueKind);
                    }
                }
                else if (field.NestedFields.Count > 0)
                {
                    ValidateJsonFields(slug, $"{prefix}:{prop.Name}", prop.Value, field.NestedFields);
                }
            }
        }
    }

    private static void ValidateNumericRange(string slug, string keyPath, double numVal, string range)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var spanMatch = Regex.Match(range, @"^(-?\d+(?:\.\d+)?)\.\.(-?\d+(?:\.\d+)?)$");
        if (spanMatch.Success)
        {
            var min = double.Parse(spanMatch.Groups[1].Value, inv);
            var max = double.Parse(spanMatch.Groups[2].Value, inv);
            Assert.True(numVal >= min && numVal <= max, $"{slug}.md key '{keyPath}' value {numVal} outside range {range}.");
            return;
        }

        var boundMatch = Regex.Match(range, @"^(>=|<=|>|<)\s*(-?\d+(?:\.\d+)?)");
        if (!boundMatch.Success)
        {
            return;
        }

        var bound = double.Parse(boundMatch.Groups[2].Value, inv);
        var op = boundMatch.Groups[1].Value;
        var ok = op switch
        {
            ">=" => numVal >= bound,
            ">" => numVal > bound,
            "<=" => numVal <= bound,
            "<" => numVal < bound,
            _ => true
        };
        Assert.True(ok, $"{slug}.md key '{keyPath}' value {numVal} violates range {range}.");
    }
}
