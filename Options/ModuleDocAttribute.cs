namespace abaci_bot.Options;

/// <summary>
/// Distinguishes PR pipeline modules from background services when generating documentation catalogs.
/// </summary>
public enum ModuleDocKind
{
    Module,
    Service
}

/// <summary>
/// Declares documentation metadata for a governance module or background service so
/// <c>ModuleDocsGenerator</c> can deterministically render capability tables,
/// at-a-glance summaries, configuration tables, labels, and examples.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ModuleDocAttribute : Attribute
{
    public required string Slug { get; init; }
    public required string DisplayName { get; init; }
    public required string Summary { get; init; }
    public string? OptionsSection { get; init; }
    public string? AdvancedDocPath { get; init; }
    public string? Anchor { get; init; }
    public string[] Triggers { get; init; } = [];
    public string[] Writes { get; init; } = [];
    public string[] Permissions { get; init; } = [];
    public ModuleDocKind Kind { get; init; } = ModuleDocKind.Module;
    public int DisplayOrder { get; init; } = 100;
}
