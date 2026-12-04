using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;

namespace abaci_bot.Tests;

/// <summary>
/// Deterministic region-based documentation renderer that projects <see cref="ConfigSchemaCatalog"/>,
/// <see cref="ModuleDocAttribute"/>, <see cref="GitHubLabels"/>, and <see cref="LabelMutexEngine"/>
/// into bounded <c>&lt;!-- docs:begin ... --&gt;</c> / <c>&lt;!-- docs:end ... --&gt;</c> regions
/// in <c>docs/reference/options.md</c>, <c>docs/reference/modules.md</c>, and
/// <c>docs/concepts/labels.md</c>.
/// </summary>
internal static partial class ModuleDocsGenerator
{
    public static readonly string[] GeneratedRelativePaths =
    [
        "docs/reference/options.md",
        "docs/reference/modules.md",
        "docs/concepts/labels.md"
    ];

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

    private static int ReadModulePriority(Type moduleType)
    {
        var instance = (IPullRequestModule)RuntimeHelpers.GetUninitializedObject(moduleType);
        return instance.Priority;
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

    public static string RenderOptionsReference(IReadOnlyList<ConfigSectionDescriptor>? sections = null)
    {
        var resolved = sections ?? ConfigSchemaCatalog.BuildSections();
        var sb = new StringBuilder();

        for (var i = 0; i < resolved.Count; i++)
        {
            var section = resolved[i];
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(CultureInfo.InvariantCulture, $"## {section.SectionName}\n\n");
            if (!string.IsNullOrWhiteSpace(section.DefaultsSource))
            {
                sb.Append(CultureInfo.InvariantCulture, $"Source: `{section.DefaultsSource}`\n\n");
            }

            var flattened = new List<(string Path, ConfigFieldDescriptor Field)>();
            FlattenFields(section.Fields, section.SectionName, flattened);

            sb.Append("| Option | Type | Default | Range or allowed | Description |\n");
            sb.Append("|---|---|---|---|---|\n");

            foreach (var (path, field) in flattened)
            {
                var constraints = FormatConstraints(field);
                var desc = FormatDescription(field);
                sb.Append(CultureInfo.InvariantCulture,
                    $"| `{path}` | `{FormatKind(field)}` | {EscapePipe(FormatDefault(field.DefaultValue, field.Kind))} | {EscapePipe(constraints)} | {EscapePipe(desc)} |\n");
            }
        }

        return sb.ToString().TrimEnd('\n');
    }

    public static string RenderModulesReference(
        IReadOnlyList<ModuleDocEntry>? entries = null,
        IReadOnlyDictionary<string, ConfigSectionDescriptor>? sectionsByName = null)
    {
        var resolved = entries ?? DiscoverModuleDocs();
        var sections = sectionsByName ?? ConfigSchemaCatalog.BuildSections()
            .ToDictionary(s => s.SectionName, s => s, StringComparer.Ordinal);

        var modules = resolved
            .Where(e => e.Attribute.Kind == ModuleDocKind.Module)
            .OrderBy(e => ReadModulePriority(e.ImplementingType))
            .ThenBy(e => e.Attribute.Slug, StringComparer.Ordinal)
            .ToList();

        var services = resolved
            .Where(e => e.Attribute.Kind == ModuleDocKind.Service)
            .OrderBy(e => e.Attribute.DisplayOrder)
            .ThenBy(e => e.Attribute.Slug, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();

        sb.Append("## Pipeline modules\n\n");
        sb.Append("| Module | Priority | Summary | Triggers | Writes | Options |\n");
        sb.Append("|---|---|---|---|---|---|\n");

        foreach (var entry in modules)
        {
            var attr = entry.Attribute;
            var priority = ReadModulePriority(entry.ImplementingType);
            var triggers = string.Join(", ", attr.Triggers.Select(static t => $"`{t}`"));
            var writes = string.Join(", ", attr.Writes);
            var optionsCell = FormatOptionsSectionLink(attr.OptionsSection, sections);

            sb.Append(CultureInfo.InvariantCulture,
                $"| **{EscapePipe(attr.DisplayName)}** | `{priority}` | {EscapePipe(attr.Summary)} | {EscapePipe(triggers)} | {EscapePipe(writes)} | {optionsCell} |\n");
        }

        sb.Append("\n## Background services\n\n");
        sb.Append("| Service | Summary | Triggers | Writes | Permissions | Options |\n");
        sb.Append("|---|---|---|---|---|---|\n");

        foreach (var entry in services)
        {
            var attr = entry.Attribute;
            var triggers = string.Join(", ", attr.Triggers.Select(static t => $"`{t}`"));
            var writes = string.Join(", ", attr.Writes);
            var permissions = string.Join(", ", attr.Permissions);
            var optionsCell = FormatOptionsSectionLink(attr.OptionsSection, sections);

            sb.Append(CultureInfo.InvariantCulture,
                $"| **{EscapePipe(attr.DisplayName)}** | {EscapePipe(attr.Summary)} | {EscapePipe(triggers)} | {EscapePipe(writes)} | {EscapePipe(permissions)} | {optionsCell} |\n");
        }

        return sb.ToString().TrimEnd('\n');
    }

    public static string RenderLabelsReference(IReadOnlyList<ModuleDocEntry>? entries = null)
    {
        var resolved = entries ?? DiscoverModuleDocs();
        var sb = new StringBuilder();

        sb.Append("### Mutex groups\n\n");
        sb.Append("| Group | Labels |\n");
        sb.Append("|---|---|\n");

        foreach (var (groupName, groupLabels) in MutexGroupCatalog)
        {
            var formattedLabels = string.Join(", ", groupLabels.Select(static l => $"`{l}`"));
            sb.Append(CultureInfo.InvariantCulture, $"| **{EscapePipe(groupName)}** | {EscapePipe(formattedLabels)} |\n");
        }

        var ownersByLabel = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var entry in resolved)
        {
            foreach (var label in entry.ManagedLabels)
            {
                if (!ownersByLabel.TryGetValue(label, out var owners))
                {
                    owners = [];
                    ownersByLabel[label] = owners;
                }

                if (!owners.Contains(entry.Attribute.DisplayName, StringComparer.Ordinal))
                {
                    owners.Add(entry.Attribute.DisplayName);
                }
            }
        }

        var allLabels = typeof(GitHubLabels)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToList();

        sb.Append("\n### Managed labels\n\n");
        sb.Append("| Label | Mutex group | Managed by |\n");
        sb.Append("|---|---|---|\n");

        foreach (var label in allLabels)
        {
            var group = ResolveMutexGroup(label);
            string managedBy;
            if (string.Equals(label, GitHubLabels.TypeBuildFailure, StringComparison.Ordinal))
            {
                managedBy = "Reserved constant (not written)";
            }
            else if (ownersByLabel.TryGetValue(label, out var owners) && owners.Count > 0)
            {
                managedBy = string.Join(", ", owners);
            }
            else
            {
                managedBy = "Background services";
            }

            sb.Append(CultureInfo.InvariantCulture, $"| `{label}` | {EscapePipe(group)} | {EscapePipe(managedBy)} |\n");
        }

        return sb.ToString().TrimEnd('\n');
    }

    public static IReadOnlyList<RegionUpdateResult> ProcessRepository(string repoRoot, bool writeChanges)
    {
        var entries = DiscoverModuleDocs();
        var sections = ConfigSchemaCatalog.BuildSections();
        var sectionsByName = sections.ToDictionary(s => s.SectionName, s => s, StringComparer.Ordinal);

        var canonicalRoot = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var results = new List<RegionUpdateResult>();
        var pendingWrites = new List<(string FullPath, string Content)>();

        foreach (var relativePath in GeneratedRelativePaths)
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
            var beginCount = RegionBeginRegex().Count(original);
            var matchedCount = 0;

            var updated = RegionRegex().Replace(original, match =>
            {
                matchedCount++;
                var regionName = match.Groups[1].Value;
                var rendered = RenderRegion(regionName, relativePath, entries, sections, sectionsByName);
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
        IReadOnlyList<ModuleDocEntry> entries,
        IReadOnlyList<ConfigSectionDescriptor> sections,
        IReadOnlyDictionary<string, ConfigSectionDescriptor> sectionsByName)
    {
        return regionName switch
        {
            "options-reference" => RenderOptionsReference(sections),
            "modules-reference" => RenderModulesReference(entries, sectionsByName),
            "labels-reference" => RenderLabelsReference(entries),
            _ => throw new InvalidOperationException($"Unsupported docs region '{regionName}' in '{relativePath}'.")
        };
    }

    private static string FormatOptionsSectionLink(
        string? optionsSection,
        IReadOnlyDictionary<string, ConfigSectionDescriptor> sectionsByName)
    {
        if (string.IsNullOrWhiteSpace(optionsSection) || !sectionsByName.ContainsKey(optionsSection))
        {
            return "—";
        }

        var anchor = optionsSection.ToLowerInvariant();
        return $"[`{optionsSection}`](options.md#{anchor})";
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

        var isNullable = !field.ClrType.IsValueType || Nullable.GetUnderlyingType(field.ClrType) != null;
        var supportsEmptyClause = isNullable || field.Kind is
            ConfigFieldKind.String or
            ConfigFieldKind.StringArray or
            ConfigFieldKind.ObjectArray or
            ConfigFieldKind.StringMap or
            ConfigFieldKind.NestedObject;

        if (supportsEmptyClause && !string.IsNullOrWhiteSpace(field.EmptyBehavior))
        {
            var empty = NormalizeSingleLine(field.EmptyBehavior);
            if (!desc.Contains(empty, StringComparison.OrdinalIgnoreCase) &&
                !empty.StartsWith("Values outside", StringComparison.OrdinalIgnoreCase))
            {
                desc = desc.Length > 0
                    ? $"{desc} When empty: {empty}"
                    : $"When empty: {empty}";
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

    private static string EscapePipe(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);

    private static string NormalizeLf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}
