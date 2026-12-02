using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using abaci_bot.Modules;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;

namespace abaci_bot.Tests;

/// <summary>
/// Deterministic region-based documentation renderer that projects <see cref="ModuleDocAttribute"/>,
/// <see cref="ConfigSchemaCatalog"/>, <see cref="GitHubLabels"/>, and <see cref="GovernanceCommentFormatter"/>
/// into bounded <c>&lt;!-- docs:begin ... --&gt;</c> / <c>&lt;!-- docs:end ... --&gt;</c> regions
/// without altering surrounding hand-written prose.
/// </summary>
internal static partial class ModuleDocsGenerator
{
    public sealed record ModuleDocEntry(
        Type ImplementingType,
        ModuleDocAttribute Attribute,
        IReadOnlyCollection<string> ManagedLabels);

    public sealed record RegionUpdateResult(
        string RelativePath,
        string ExpectedContent,
        string ActualContent)
    {
        public bool IsMatch => string.Equals(
            NormalizeLf(ExpectedContent),
            NormalizeLf(ActualContent),
            StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^<!--\s*docs:begin\s+([^\s]+)\s*-->\r?\n([\s\S]*?)^<!--\s*docs:end\s+\1\s*-->", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex RegionRegex();

    [GeneratedRegex(@"<!--\s*docs:begin\s+([^\s]+)\s*-->", RegexOptions.CultureInvariant)]
    private static partial Regex RegionBeginRegex();

    public static IReadOnlyList<ModuleDocEntry> DiscoverModuleDocs()
    {
        var assembly = typeof(ModuleDocAttribute).Assembly;
        var entries = new List<ModuleDocEntry>();

        foreach (var type in assembly.GetTypes())
        {
            var attr = type.GetCustomAttribute<ModuleDocAttribute>(inherit: false);
            if (attr == null)
            {
                continue;
            }

            IReadOnlyCollection<string> labels = typeof(IPullRequestModule).IsAssignableFrom(type)
                ? ReadModuleManagedLabels(type)
                : ReadStaticManagedLabels(type, attr);

            entries.Add(new ModuleDocEntry(type, attr, labels));
        }

        return entries
            .OrderBy(e => e.Attribute.DisplayOrder)
            .ThenBy(e => e.Attribute.Slug, StringComparer.Ordinal)
            .ToList();
    }

    private static IReadOnlyCollection<string> ReadModuleManagedLabels(Type moduleType)
    {
        var instance = (IPullRequestModule)RuntimeHelpers.GetUninitializedObject(moduleType);
        return NormalizeManagedLabels(instance.ManagedLabels);
    }

    internal static IReadOnlyCollection<string> ReadStaticManagedLabels(Type documentedType, ModuleDocAttribute attr)
    {
        var prop = documentedType.GetProperty("ManagedLabels", BindingFlags.Public | BindingFlags.Static);
        if (prop is null)
        {
            if (attr.Writes.Any(static w => string.Equals(w, "labels", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Documented type '{documentedType.FullName}' declares 'labels' in [ModuleDoc(Writes = ...)] " +
                    "but does not expose a public static ManagedLabels property.");
            }

            return Array.Empty<string>();
        }

        if (prop.GetValue(null) is not IReadOnlyCollection<string> raw)
        {
            throw new InvalidOperationException(
                $"Static property '{documentedType.FullName}.ManagedLabels' must return IReadOnlyCollection<string>.");
        }

        return NormalizeManagedLabels(raw);
    }

    private static IReadOnlyCollection<string> NormalizeManagedLabels(IReadOnlyCollection<string>? raw)
    {
        if (raw is null || raw.Count == 0)
        {
            return Array.Empty<string>();
        }

        return raw is ISet<string> or IReadOnlySet<string>
            ? raw.OrderBy(static l => l, StringComparer.Ordinal).ToArray()
            : raw;
    }

    public static string RenderCapabilitiesTable(IReadOnlyList<ModuleDocEntry>? entries = null)
    {
        var resolved = entries ?? DiscoverModuleDocs();
        var sb = new StringBuilder();
        sb.Append("| Module | Scope & Function | Documentation |\n");
        sb.Append("|---|---|---|\n");

        foreach (var entry in resolved)
        {
            var attr = entry.Attribute;
            var linkTarget = string.IsNullOrWhiteSpace(attr.Anchor)
                ? $"docs/modules/{attr.Slug}.md"
                : $"docs/modules/{attr.Slug}.md#{attr.Anchor}";
            sb.Append(CultureInfo.InvariantCulture, $"| **{EscapePipe(attr.DisplayName)}** | {EscapePipe(attr.Summary)} | [`{linkTarget}`]({linkTarget}) |\n");
        }

        return sb.ToString().TrimEnd('\n');
    }

    public static string RenderAtAGlance(
        IReadOnlyList<ModuleDocEntry> slugEntries,
        IReadOnlyDictionary<string, ConfigSectionDescriptor> sectionsByName)
    {
        var primary = slugEntries[0];
        var attr = primary.Attribute;
        var triggers = slugEntries.SelectMany(e => e.Attribute.Triggers).Distinct(StringComparer.Ordinal);
        var writes = slugEntries.SelectMany(e => e.Attribute.Writes).Distinct(StringComparer.Ordinal);
        var permissions = slugEntries.SelectMany(e => e.Attribute.Permissions).Distinct(StringComparer.Ordinal);

        var sb = new StringBuilder();
        sb.Append("| Item | Value |\n");
        sb.Append("|---|---|\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Triggers | {EscapePipe(string.Join(", ", triggers.Select(static t => $"`{t}`")))} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Writes | {EscapePipe(string.Join(", ", writes))} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Defaults | {EscapePipe(BuildDefaultsSummary(attr.OptionsSection, sectionsByName))} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Permissions | {EscapePipe(string.Join(", ", permissions))} |\n");

        if (!string.IsNullOrWhiteSpace(attr.AdvancedDocPath))
        {
            sb.Append(CultureInfo.InvariantCulture, $"| Advanced guide | [{Path.GetFileName(attr.AdvancedDocPath)}]({attr.AdvancedDocPath}) |\n");
        }

        return sb.ToString().TrimEnd('\n');
    }

    public static string RenderBasicConfigurationTable(
        string sectionName,
        IReadOnlyDictionary<string, ConfigSectionDescriptor> sectionsByName)
    {
        if (!sectionsByName.TryGetValue(sectionName, out var section))
        {
            throw new InvalidOperationException($"Unknown configuration section '{sectionName}' referenced by [ModuleDoc].");
        }

        var basicFields = section.Fields
            .Where(f => !f.Advanced)
            .ToList();

        return RenderFieldTable(basicFields, prefix: sectionName);
    }

    public static string RenderFullConfigurationTable(
        string targetSpec,
        IReadOnlyDictionary<string, ConfigSectionDescriptor> sectionsByName)
    {
        var parts = targetSpec.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sectionName = parts[0];
        if (!sectionsByName.TryGetValue(sectionName, out var section))
        {
            throw new InvalidOperationException($"Unknown configuration section '{sectionName}' in configuration-full:{targetSpec}.");
        }

        IReadOnlyList<ConfigFieldDescriptor> fields = section.Fields;
        var prefix = sectionName;

        if (parts.Length >= 2)
        {
            var nested = fields.FirstOrDefault(f => string.Equals(f.Name, parts[1], StringComparison.Ordinal));
            if (nested == null)
            {
                throw new InvalidOperationException($"Unknown nested field '{parts[1]}' in section '{sectionName}'.");
            }

            fields = nested.NestedFields;
            prefix = $"{sectionName}:{nested.Name}";
        }

        var flattened = new List<(string Path, ConfigFieldDescriptor Field)>();
        FlattenFields(fields, prefix, flattened);

        var sb = new StringBuilder();
        sb.Append("| Option | Type | Default | Range / Allowed | Description |\n");
        sb.Append("|---|---|---|---|---|\n");

        foreach (var (path, field) in flattened)
        {
            var constraints = FormatConstraints(field);
            var desc = FormatDescription(field);
            sb.Append(CultureInfo.InvariantCulture, $"| `{path}` | `{FormatKind(field)}` | {EscapePipe(FormatDefault(field.DefaultValue, field.Kind))} | {EscapePipe(constraints)} | {EscapePipe(desc)} |\n");
        }

        return sb.ToString().TrimEnd('\n');
    }

    public static string RenderLabelsTable(IReadOnlyCollection<string> labels)
    {
        var sb = new StringBuilder();
        sb.Append("| Label | Mutex Group |\n");
        sb.Append("|---|---|\n");

        foreach (var label in labels)
        {
            var group = ResolveMutexGroup(label);
            sb.Append(CultureInfo.InvariantCulture, $"| `{label}` | {EscapePipe(group)} |\n");
        }

        return sb.ToString().TrimEnd('\n');
    }

    public static string RenderExampleBlock(string slug)
    {
        var formatter = new GovernanceCommentFormatter();
        return slug switch
        {
            "rebuild-impact" => WrapTextFence(
                formatter.FormatRebuildGateBlocked(["glibc"], 16540, 1001, "Rolling")),
            "wip-draft" => WrapTextFence(
                formatter.FormatWipTip(WipTipKind.Draft, "https://github.com/openRuyi-Project/openRuyi/pull/42")),
            "abi-compliance" => WrapTextFence(
                formatter.FormatAbiBreakingChange("1 function with some indirect sub-type change:\n  [C] 'function int foo(int)' has some indirect sub-type changes")),
            "spdx-compliance" => WrapTextFence(
                formatter.FormatSpdxLicenseIssue([("SPECS/example/example.spec", "GPLv3+", "Unknown or deprecated SPDX identifier; use GPL-3.0-or-later.")])),
            "vulnerability" => WrapTextFence(
                formatter.FormatCveBreakdown([("CVE-2024-1234", 7.5, GitHubLabels.Severity2, "OSV.dev")])),
            "package-update" => WrapTextFence(
                $"OBS Blocked Issue Title: {ObsPostMergeVerifier.BuildObsBlockedIssueTitle("curl")}"),
            _ => throw new InvalidOperationException($"No deterministic formatter example registered for slug '{slug}'.")
        };
    }

    public static IReadOnlyList<RegionUpdateResult> ProcessRepository(string repoRoot, bool writeChanges)
    {
        var entries = DiscoverModuleDocs();
        var entriesBySlug = entries
            .GroupBy(e => e.Attribute.Slug, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var sectionsByName = ConfigSchemaCatalog.BuildSections()
            .ToDictionary(s => s.SectionName, s => s, StringComparer.Ordinal);

        var candidateFiles = new List<string> { "README.md" };
        var modulesDir = Path.Combine(repoRoot, "docs", "modules");
        if (Directory.Exists(modulesDir))
        {
            candidateFiles.AddRange(
                Directory.GetFiles(modulesDir, "*.md", SearchOption.TopDirectoryOnly)
                    .OrderBy(static p => p, StringComparer.Ordinal)
                    .Select(p => Path.GetRelativePath(repoRoot, p)));
        }

        var advancedDir = Path.Combine(repoRoot, "docs", "advanced");
        if (Directory.Exists(advancedDir))
        {
            candidateFiles.AddRange(
                Directory.GetFiles(advancedDir, "*.md", SearchOption.TopDirectoryOnly)
                    .OrderBy(static p => p, StringComparer.Ordinal)
                    .Select(p => Path.GetRelativePath(repoRoot, p)));
        }

        var internalsDir = Path.Combine(repoRoot, "docs", "internals");
        if (Directory.Exists(internalsDir))
        {
            candidateFiles.AddRange(
                Directory.GetFiles(internalsDir, "*.md", SearchOption.TopDirectoryOnly)
                    .OrderBy(static p => p, StringComparer.Ordinal)
                    .Select(p => Path.GetRelativePath(repoRoot, p)));
        }

        var canonicalRoot = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var results = new List<RegionUpdateResult>();
        var pendingWrites = new List<(string FullPath, string Content)>();

        foreach (var relativePath in candidateFiles)
        {
            var fullPath = Path.GetFullPath(Path.Combine(repoRoot, relativePath));
            if (!fullPath.StartsWith(canonicalRoot, pathComparison))
            {
                throw new InvalidOperationException($"Refusing to process path outside repository root: '{relativePath}'.");
            }

            if (!File.Exists(fullPath))
            {
                continue;
            }

            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"Refusing to process symlink/reparse point '{relativePath}'.");
            }

            var original = NormalizeLf(File.ReadAllText(fullPath));
            var slug = Path.GetFileNameWithoutExtension(relativePath);
            var isModulePage = relativePath.Replace('\\', '/').StartsWith("docs/modules/", StringComparison.OrdinalIgnoreCase);

            var beginCount = RegionBeginRegex().Count(original);
            var matchedCount = 0;
            var updated = RegionRegex().Replace(original, match =>
            {
                matchedCount++;
                var regionName = match.Groups[1].Value;
                var rendered = RenderRegion(
                    regionName,
                    relativePath,
                    isModulePage ? slug : null,
                    entries,
                    entriesBySlug,
                    sectionsByName);

                return $"<!-- docs:begin {regionName} -->\n{rendered}\n<!-- docs:end {regionName} -->";
            });

            if (matchedCount != beginCount)
            {
                throw new InvalidOperationException(
                    $"Malformed or indented docs region in '{relativePath}': found {beginCount} docs:begin marker(s) but matched {matchedCount} valid region(s).");
            }

            if (writeChanges && !string.Equals(original, updated, StringComparison.Ordinal))
            {
                pendingWrites.Add((fullPath, updated));
            }

            results.Add(new RegionUpdateResult(relativePath.Replace('\\', '/'), updated, original));
        }

        if (writeChanges)
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            foreach (var (fullPath, content) in pendingWrites)
            {
                var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tempPath, content, utf8NoBom);
                    File.Move(tempPath, fullPath, overwrite: true);
                }
                catch
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }

                    throw;
                }
            }
        }

        return results;
    }

    private static string RenderRegion(
        string regionName,
        string relativePath,
        string? slug,
        IReadOnlyList<ModuleDocEntry> allEntries,
        IReadOnlyDictionary<string, List<ModuleDocEntry>> entriesBySlug,
        IReadOnlyDictionary<string, ConfigSectionDescriptor> sectionsByName)
    {
        if (string.Equals(regionName, "capabilities", StringComparison.Ordinal))
        {
            return RenderCapabilitiesTable(allEntries);
        }

        if (regionName.StartsWith("configuration-full:", StringComparison.Ordinal))
        {
            var spec = regionName["configuration-full:".Length..];
            return RenderFullConfigurationTable(spec, sectionsByName);
        }

        if (slug != null && entriesBySlug.TryGetValue(slug, out var slugEntries))
        {
            var primary = slugEntries[0];
            return regionName switch
            {
                "at-a-glance" => RenderAtAGlance(slugEntries, sectionsByName),
                "configuration-basic" when !string.IsNullOrWhiteSpace(primary.Attribute.OptionsSection) =>
                    RenderBasicConfigurationTable(primary.Attribute.OptionsSection!, sectionsByName),
                "labels" => RenderLabelsTable(
                    slugEntries.SelectMany(e => e.ManagedLabels).Distinct(StringComparer.Ordinal).ToList()),
                "examples" => RenderExampleBlock(slug),
                _ => throw new InvalidOperationException(
                    $"Unsupported docs region '{regionName}' in '{relativePath}'.")
            };
        }

        throw new InvalidOperationException($"Unsupported docs region '{regionName}' in '{relativePath}'.");
    }

    private static string RenderFieldTable(IReadOnlyList<ConfigFieldDescriptor> fields, string prefix)
    {
        var sb = new StringBuilder();
        sb.Append("| Option | Type | Default | Range / Allowed | Description |\n");
        sb.Append("|---|---|---|---|---|\n");

        foreach (var field in fields)
        {
            var name = $"{prefix}:{field.Name}";
            var constraints = FormatConstraints(field);
            var desc = FormatDescription(field);
            sb.Append(CultureInfo.InvariantCulture, $"| `{name}` | `{FormatKind(field)}` | {EscapePipe(FormatDefault(field.DefaultValue, field.Kind))} | {EscapePipe(constraints)} | {EscapePipe(desc)} |\n");
        }

        return sb.ToString().TrimEnd('\n');
    }

    private static string FormatConstraints(ConfigFieldDescriptor field)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(field.Range))
        {
            parts.Add(string.IsNullOrWhiteSpace(field.Unit)
                ? NormalizeSingleLine(field.Range)
                : $"{NormalizeSingleLine(field.Range)} {NormalizeSingleLine(field.Unit)}");
        }
        else if (!string.IsNullOrWhiteSpace(field.Unit))
        {
            parts.Add(NormalizeSingleLine(field.Unit));
        }

        if (!string.IsNullOrWhiteSpace(field.AllowedValues))
        {
            parts.Add(NormalizeSingleLine(field.AllowedValues));
        }

        if (!string.IsNullOrWhiteSpace(field.MapValueFormat))
        {
            parts.Add($"map values: {NormalizeSingleLine(field.MapValueFormat)}");
        }

        return parts.Count > 0 ? string.Join("; ", parts) : "—";
    }

    private static string FormatDescription(ConfigFieldDescriptor field)
    {
        var desc = NormalizeSingleLine(field.Description ?? string.Empty);

        if (!string.IsNullOrWhiteSpace(field.EmptyBehavior))
        {
            var empty = NormalizeSingleLine(field.EmptyBehavior);
            if (!desc.Contains(empty, StringComparison.OrdinalIgnoreCase))
            {
                desc = desc.Length > 0
                    ? $"{desc} Empty/zero: {empty}"
                    : $"Empty/zero: {empty}";
            }
        }

        return desc;
    }

    private static string NormalizeSingleLine(string text) =>
        text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Trim();

    private static void FlattenFields(
        IReadOnlyList<ConfigFieldDescriptor> fields,
        string prefix,
        List<(string Path, ConfigFieldDescriptor Field)> output)
    {
        foreach (var field in fields)
        {
            var path = $"{prefix}:{field.Name}";
            if (field.Kind == ConfigFieldKind.NestedObject && field.NestedFields.Count > 0)
            {
                FlattenFields(field.NestedFields, path, output);
            }
            else
            {
                output.Add((path, field));
            }
        }
    }

    private static string BuildDefaultsSummary(
        string? optionsSection,
        IReadOnlyDictionary<string, ConfigSectionDescriptor> sectionsByName)
    {
        if (string.IsNullOrWhiteSpace(optionsSection) ||
            !sectionsByName.TryGetValue(optionsSection, out var section))
        {
            return "Always active (no configuration section)";
        }

        var parts = new List<string>();
        foreach (var key in new[] { "Enabled", "DryRun" })
        {
            var field = section.Fields.FirstOrDefault(f => string.Equals(f.Name, key, StringComparison.Ordinal));
            if (field != null)
            {
                parts.Add($"`{key}={FormatDefault(field.DefaultValue).Trim('`')}`");
            }
        }

        return parts.Count > 0 ? string.Join(", ", parts) : $"Section `{optionsSection}`";
    }

    private static string FormatKind(ConfigFieldDescriptor field)
    {
        var effectiveType = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
        if (effectiveType == typeof(long) || effectiveType == typeof(ulong))
        {
            return "long";
        }

        return field.Kind switch
        {
            ConfigFieldKind.Boolean => "bool",
            ConfigFieldKind.Integer => "int",
            ConfigFieldKind.Number => "double",
            ConfigFieldKind.String => "string",
            ConfigFieldKind.StringArray => "string[]",
            ConfigFieldKind.ObjectArray => "object[]",
            ConfigFieldKind.NestedObject => "object",
            ConfigFieldKind.StringMap => "map",
            ConfigFieldKind.Enum => "enum",
            _ => field.ClrType.Name
        };
    }

    internal static string FormatDefault(object? value, ConfigFieldKind kind = ConfigFieldKind.String) => value switch
    {
        null => "`null`",
        bool b => b ? "`true`" : "`false`",
        string s when string.IsNullOrEmpty(s) => "`\"\"`",
        string s => $"`\"{s}\"`",
        System.Collections.IDictionary dict => $"`{JsonSerializer.Serialize(dict)}`",
        System.Collections.ICollection col when col.Count == 0 && kind == ConfigFieldKind.StringMap => "`{}`",
        IEnumerable<string> list => $"`{JsonSerializer.Serialize(list)}`",
        System.Collections.ICollection col when col.Count == 0 => "`[]`",
        System.Collections.ICollection col => $"`{JsonSerializer.Serialize(col)}`",
        IFormattable f => $"`{f.ToString(null, CultureInfo.InvariantCulture)}`",
        _ => $"`{value}`"
    };

    private static readonly IReadOnlyList<(string Name, IReadOnlySet<string> Labels)> MutexGroupCatalog =
        BuildMutexGroupCatalog();

    private static IReadOnlyList<(string Name, IReadOnlySet<string> Labels)> BuildMutexGroupCatalog() =>
        new LabelMutexEngine().NamedMutexGroups;

    private static string ResolveMutexGroup(string label)
    {
        foreach (var (name, groupLabels) in MutexGroupCatalog)
        {
            if (groupLabels.Contains(label))
            {
                return name;
            }
        }

        return "Standalone";
    }

    private static string WrapTextFence(string content) =>
        $"```text\n{NormalizeLf(content).TrimEnd('\n')}\n```";

    private static string EscapePipe(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);

    private static string NormalizeLf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}
