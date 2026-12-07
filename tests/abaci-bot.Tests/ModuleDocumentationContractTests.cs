using System.Reflection;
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
        Assert.Equal(ModuleDocsGenerator.GeneratedRelativePaths.Length, results.Count);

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

        var optionsDoc = File.ReadAllText(Path.Combine(RepoRoot, "docs", "reference", "options.md"));
        Assert.Contains("<!-- docs:begin options-reference -->", optionsDoc, StringComparison.Ordinal);
        Assert.Contains("<!-- docs:end options-reference -->", optionsDoc, StringComparison.Ordinal);

        var modulesDoc = File.ReadAllText(Path.Combine(RepoRoot, "docs", "reference", "modules.md"));
        Assert.Contains("<!-- docs:begin modules-reference -->", modulesDoc, StringComparison.Ordinal);
        Assert.Contains("<!-- docs:end modules-reference -->", modulesDoc, StringComparison.Ordinal);

        var labelsDoc = File.ReadAllText(Path.Combine(RepoRoot, "docs", "concepts", "labels.md"));
        Assert.Contains("<!-- docs:begin labels-reference -->", labelsDoc, StringComparison.Ordinal);
        Assert.Contains("<!-- docs:end labels-reference -->", labelsDoc, StringComparison.Ordinal);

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
    public void UpdateRepositoryRegions_MalformedBeginRegion_ThrowsWithoutPartialWrites()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"docs-gen-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "docs", "reference"));
            var optionsPath = Path.Combine(tempRoot, "docs", "reference", "options.md");
            var malformedPath = Path.Combine(tempRoot, "docs", "reference", "modules.md");

            File.WriteAllText(optionsPath, "<!-- docs:begin options-reference -->\nstale\n<!-- docs:end options-reference -->\n");
            File.WriteAllText(malformedPath, "<!-- docs:begin modules-reference -->\nunclosed\n");

            var ex = Assert.Throws<InvalidOperationException>(() =>
                ModuleDocsGenerator.ProcessRepository(tempRoot, writeChanges: true));
            Assert.Contains("modules.md", ex.Message, StringComparison.Ordinal);
            Assert.Contains("stale", File.ReadAllText(optionsPath), StringComparison.Ordinal);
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
            ValidateJsonFields("configure", "BotState", unsupportedLocale.RootElement, botState.Fields));
        Assert.Contains("DefaultLocale", ex1.Message, StringComparison.Ordinal);

        using var fractionalInteger = JsonDocument.Parse("{\"LocaleRetentionDays\": 1.5}");
        var exInteger = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("configure", "BotState", fractionalInteger.RootElement, botState.Fields));
        Assert.Contains("LocaleRetentionDays", exInteger.Message, StringComparison.Ordinal);

        using var belowLowerBound = JsonDocument.Parse("{\"LocaleRetentionDays\": 0}");
        var exLowerBound = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("configure", "BotState", belowLowerBound.RootElement, botState.Fields));
        Assert.Contains("LocaleRetentionDays", exLowerBound.Message, StringComparison.Ordinal);

        using var badRange = JsonDocument.Parse("{\"StaleDays\": 0}");
        var ex2 = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("configure", "StaleLifecycle", badRange.RootElement, stale.Fields));
        Assert.Contains("StaleDays", ex2.Message, StringComparison.Ordinal);

        using var badMap = JsonDocument.Parse("{\"RepositoryDefaultLocales\": {\"org/repo\": 123}}");
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("configure", "BotState", badMap.RootElement, botState.Fields));

        using var badObjArray = JsonDocument.Parse(
            "{\"DocumentationLinks\": [{\"Title\": \"x\", \"Url\": \"https://example.com\", \"UnknownField\": \"x\"}]}");
        var ex4 = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("configure", "WipDraft", badObjArray.RootElement, wip.Fields));
        Assert.Contains("UnknownField", ex4.Message, StringComparison.Ordinal);

        using var missingRequiredItemField = JsonDocument.Parse("{\"DocumentationLinks\": [{\"Title\": \"x\"}]}");
        var ex5 = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("configure", "WipDraft", missingRequiredItemField.RootElement, wip.Fields));
        Assert.Contains("Url", ex5.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateJsonFields_AcceptsWildcardLocaleAndInRangeInteger()
    {
        var botState = ConfigSchemaCatalog.BuildSections()
            .Single(s => string.Equals(s.SectionName, "BotState", StringComparison.Ordinal));

        using var wildcardLocale = JsonDocument.Parse("{\"DefaultLocale\": \"en-US\"}");
        ValidateJsonFields("configure", "BotState", wildcardLocale.RootElement, botState.Fields);

        using var inRangeInteger = JsonDocument.Parse("{\"LocaleRetentionDays\": 30}");
        ValidateJsonFields("configure", "BotState", inRangeInteger.RootElement, botState.Fields);
    }

    [Fact]
    public void ValidateJsonFields_RejectsRelativePathForStateDirectory()
    {
        var botState = ConfigSchemaCatalog.BuildSections()
            .Single(s => string.Equals(s.SectionName, "BotState", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse("{\"StateDirectory\": \"state\"}");
        var ex = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ValidateJsonFields("configure", "BotState", doc.RootElement, botState.Fields));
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
    public void Documentation_ConfigBlocksAndKeyReferences_MatchConfigSchemaCatalog()
    {
        var sectionsByName = ConfigSchemaCatalog.BuildSections()
            .ToDictionary(s => s.SectionName, s => s, StringComparer.Ordinal);

        var docsDir = Path.Combine(RepoRoot, "docs");
        foreach (var file in Directory.GetFiles(docsDir, "*.md", SearchOption.AllDirectories))
        {
            var relPath = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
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
                $"{relPath} has {jsonFenceOpenCount} ```json fence(s) but only {jsonBlocks.Count} are closed.");

            foreach (Match jsonMatch in jsonBlocks)
            {
                using var doc = JsonDocument.Parse(jsonMatch.Groups[1].Value);
                Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);

                foreach (var sectionProp in doc.RootElement.EnumerateObject())
                {
                    if (!sectionsByName.TryGetValue(sectionProp.Name, out var section))
                    {
                        continue;
                    }

                    if (sectionProp.Value.ValueKind == JsonValueKind.Object)
                    {
                        ValidateJsonFields(relPath, sectionProp.Name, sectionProp.Value, section.Fields);
                    }
                }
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
                Assert.True(field != null, $"{relPath} references unknown option '{sectionName}:{fieldName}'.");

                if (keyMatch.Groups[3].Success)
                {
                    var subName = keyMatch.Groups[3].Value;
                    Assert.True(
                        field!.NestedFields.Any(nf => string.Equals(nf.Name, subName, StringComparison.Ordinal)),
                        $"{relPath} references unknown nested option '{sectionName}:{fieldName}:{subName}'.");
                }
            }
        }
    }

    private static void ValidateJsonFields(
        string docLabel,
        string prefix,
        JsonElement obj,
        IReadOnlyList<ConfigFieldDescriptor> fields)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            var field = fields.FirstOrDefault(f => string.Equals(f.Name, prop.Name, StringComparison.Ordinal));
            Assert.True(field != null, $"{docLabel} JSON example references unknown key '{prefix}:{prop.Name}'.");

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
            Assert.True(kindOk, $"{docLabel} JSON example key '{prefix}:{prop.Name}' has kind {prop.Value.ValueKind}, expected {field.Kind}.");

            if (field.Kind == ConfigFieldKind.Integer && prop.Value.ValueKind == JsonValueKind.Number)
            {
                Assert.True(
                    prop.Value.TryGetInt64(out _),
                    $"{docLabel} JSON example key '{prefix}:{prop.Name}' must be an integer, found {prop.Value.GetRawText()}.");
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
                        $"{docLabel} JSON example key '{prefix}:{prop.Name}' must be an absolute path or URL, got '{strVal}'.");
                }

                if (field.Kind == ConfigFieldKind.Enum)
                {
                    var effectiveEnum = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
                    Assert.True(
                        Enum.GetNames(effectiveEnum).Contains(strVal, StringComparer.Ordinal),
                        $"{docLabel} JSON example key '{prefix}:{prop.Name}' has invalid enum value '{strVal}'.");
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
                            $"{docLabel} JSON example key '{prefix}:{prop.Name}' value '{strVal}' not in allowed values [{string.Join(", ", quotedAllowed)}].");
                    }
                }
            }

            if (prop.Value.ValueKind == JsonValueKind.Number && !string.IsNullOrWhiteSpace(field.Range))
            {
                ValidateNumericRange(docLabel, $"{prefix}:{prop.Name}", prop.Value.GetDouble(), field.Range);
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
                                    $"{docLabel} JSON example '{prefix}:{prop.Name}[]' is missing required item field '{requiredItemField.Name}'.");
                            }

                            ValidateJsonFields(docLabel, $"{prefix}:{prop.Name}[]", elem, field.ItemFields);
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
                    ValidateJsonFields(docLabel, $"{prefix}:{prop.Name}", prop.Value, field.NestedFields);
                }
            }
        }
    }

    private static void ValidateNumericRange(string docLabel, string keyPath, double numVal, string range)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var spanMatch = Regex.Match(range, @"^(-?\d+(?:\.\d+)?)\.\.(-?\d+(?:\.\d+)?)$");
        if (spanMatch.Success)
        {
            var min = double.Parse(spanMatch.Groups[1].Value, inv);
            var max = double.Parse(spanMatch.Groups[2].Value, inv);
            Assert.True(numVal >= min && numVal <= max, $"{docLabel} key '{keyPath}' value {numVal} outside range {range}.");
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
        Assert.True(ok, $"{docLabel} key '{keyPath}' value {numVal} violates range {range}.");
    }
}
