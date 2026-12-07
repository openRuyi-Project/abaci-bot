# Documentation style guide

This style guide defines the writing standards, page types, glossary, and automated checks for
`abaci-bot` documentation.

## Base standards

`abaci-bot` adopts the **Google Developer Documentation Style Guide** and **The Good Docs Project**
(Diátaxis) templates as its baseline. Every page belongs to one type:

- **Quickstart** (`docs/quickstart.md`): End-to-end getting-started path to a verified result.
- **Concept** (`docs/concepts/`): Background, mental models, design rationale, and trade-offs.
- **How-to guide** (`docs/guides/`): Actionable steps to accomplish one operational or developer
  task, or symptom-to-solution troubleshooting.
- **Reference** (`docs/reference/`): Generated, scannable lookup tables with no procedural prose.
- **Internals** (`docs/internals/`): Maintainer-only architecture and testing specifications.

Write each fact once in its canonical location and link to it from other pages.

## Editorial rules

- **Voice and tense**: Address the reader as `you`, use active voice, and write in present tense.
  Do not use `we` to refer to `abaci-bot`.
- **Headings**: Use sentence case. Start task headings with a bare infinitive verb (`Deploy the
  bot`, not `Deploying the bot`). Use noun phrases for conceptual headings. Prefix optional
  sections with `Optional:`. Do not number headings or add trailing periods.
- **Hierarchy**: Use one H1 per file and never skip heading levels.
- **Steps and lists**: State conditions before instructions. Keep one action per numbered step. Use
  `>` for UI menu paths. Use the serial comma.
- **Formatting**: Use code font for identifiers, paths, commands, and options. Use bold for UI
  elements. Write descriptive link text and never pre-announce (`This page will...`).
- **Line wrapping**: Wrap prose lines at ≤ 200 characters (aim for 100 characters for readable
  diffs). Tables, code blocks, and lines with URLs are exempt.

## Glossary and preferred terms

| Preferred term | Avoid | Notes |
|---|---|---|
| `abaci-bot` | `Abaci-Bot`, `AbaciBot` | Always lowercase in code font or exact project name. |
| `for example` | `e.g.` | Spell out Latin abbreviations for clarity and localization. |
| `that is` | `i.e.` | Spell out Latin abbreviations. |
| Direct instruction | `simply`, `just`, `easy`, `easily`, `obviously` | Avoid minimizing complexity for readers. |
| `allowlist`, `denylist` | `whitelist`, `blacklist` | Use inclusive terms in prose unless naming an existing config key such as `BotDetection:Whitelist`. |

## Accessibility checklist

- Provide descriptive alt text for any image or diagram.
- Never rely on color or visual position alone to identify a control.
- Ensure every heading makes sense out of context in a table of contents.

## Automated checks and ownership

- **Linter**: `tests/abaci-bot.Tests/DocumentationStyleTests.cs` plus
  `DocumentationContractTests.cs` and `ModuleDocumentationContractTests.cs` run automatically on
  every `dotnet test -c Release`.
- **Owner**: `abaci-bot` maintainers.
- **Review cadence**: Update this guide whenever a new documentation type or lint rule is added.
