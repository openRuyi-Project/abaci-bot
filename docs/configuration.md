# Configuration Model and Guidelines

This page documents the configuration model, loading hierarchy, comment conventions, secret handling, and validation rules for `abaci-bot`.

---

## 1. Configuration Loading Hierarchy

`abaci-bot` uses standard ASP.NET Core configuration providers. Settings are merged in the following order of precedence (last applied wins):

1. **`appsettings.json`** (Base configuration file)
2. **`appsettings.{Environment}.json`** (Environment-specific overrides, e.g. `appsettings.Production.json`)
3. **Environment Variables** (Hierarchical keys delimited with double underscores `__`)
4. **Command Line Arguments**

---

## 2. Whole-Line Comments Convention

`abaci-bot` supports comments in JSON configuration files (`appsettings.json` and `appsettings.demo.jsonc`).

### Rules:
- **Whole-line comments only**: Always place `//` on its own line above the setting.
- **No inline/trailing comments**: Do not place `//` at the end of a line containing JSON data (to avoid syntax highlighting discrepancies and diff noise).
- **No secrets in comments**: Never record tokens, private URLs, or real credentials in comments.

### Comment content:

Each setting comment answers four questions, in this order:

1. **Unit or format** — `days`, `hours`, `milliseconds`, `bytes`, `"owner/repo"`, `absolute URL`, `label name`, ...
2. **Range or allowed values** — `>= 1`, `0 or 1`, `"Rolling" | "LTS" | null`, ...
3. **Default and where it comes from** — the value plus the owning `Options/*.cs` class, or the startup code for `GitHubApp`/`Kestrel`.
4. **Behavior when empty, zero, false, or null** — what the bot does instead.

Section headers state the defaults source once; individual settings then only repeat the
default value. Comments that merely restate the property name are not useful and should
be replaced with the four facts above.

### Example:
```jsonc
// Defaults source: Options/StaleLifecycleOptions.cs
"StaleLifecycle": {
  // Unit: days. Range: 1..3650. Default: 30.
  // Evaluated in both dry-run candidate previews and live sweeps when Enabled=true.
  "StaleDays": 30,

  // Default: true.
  // true: candidates are only logged; false: labels, comments, and closes are applied.
  "DryRun": true
}
```

ASP.NET Core's configuration builder natively reads JSON files with comments and trailing commas enabled (`JsonCommentHandling.Skip` and `AllowTrailingCommas = true`).

`appsettings.demo.jsonc` is generated deterministically from `[ConfigField]` metadata on `Options/*.cs` and `Services/ConfigSchemaCatalog.cs` rather than hand-edited.
`DemoConfigurationOptionsTests` (`AllOptionsProperties_HaveCompleteConfigFieldMetadata` and `GeneratedDemo_MatchesRepositoryFile`) fails if any property, default, or metadata diverges from the generated reference file. The deployed `appsettings.json` only needs
the values that differ from those defaults.

---

## 3. Required Settings Checklist

Before launching `abaci-bot`, the following settings **must** be populated:

| Key | Type | Description | Production Source |
|---|---|---|---|
| `GitHubApp:AppId` | `int` | Unique GitHub App ID. | Environment variable `GitHubApp__AppId` |
| `GitHubApp:InstallationId` | `long` | GitHub App Installation ID on target organization/repo. | Environment variable `GitHubApp__InstallationId` |
| `GitHubApp:PrivateKey` | `string` | RSA Private Key in PEM format. | Secret mount / environment variable `GitHubApp__PrivateKey` |
| `GitHubApp:WebhookSecret` | `string` | Webhook verification secret. | Environment variable `GitHubApp__WebhookSecret` |
| `GitHubApp:TeamName` | `string` | Team slug inside an existing GitHub organization you administer, used for review transitions (required; no code default; example: `captains`). | `appsettings.json` or environment variable |

If any of these required values are missing or zero, the service terminates immediately on startup.

---

## 4. File Cache

`FileCache` bounds the in-memory cache for fetched Git blobs and spec files.

| Parameter | Type | Default | Description |
|---|---|---|---|
| `MaxSizeBytes` | `long` | `52428800` (50 MiB) | Maximum total bytes held before LRU eviction. `0` disables caching. |

---

## 5. Environment Variable Mapping

Any setting in `appsettings.json` can be overridden using environment variables by replacing `:` or nested object keys with double underscores `__`.

### Examples:
| Setting | Equivalent Environment Variable |
|---|---|
| `GitHubApp.AppId` | `GitHubApp__AppId=123456` |
| `GitHubApp.WebhookSecret` | `GitHubApp__WebhookSecret="secret_token"` |
| `AbiCompliance.AllowManagedFallback` | `AbiCompliance__AllowManagedFallback=false` |
| `StaleLifecycle.Enabled` | `StaleLifecycle__Enabled=true` |
| `StaleLifecycle.ExemptLabels[0]` | `StaleLifecycle__ExemptLabels__0="Status: stale-exempt"` |

---

## 6. Secret Management

Do not commit private keys or webhook secrets to version control.

### Recommended Approaches:
1. **Mounted Configuration File & Persistent State Directory**: Ensure both the mounted production `appsettings.json` and the persistent `state/` directory are readable/writable by container `uid 1654` (`sudo chown 1654:1654 appsettings.json && chmod 600 appsettings.json`, and `mkdir -p state && sudo chown 1654:1654 state`):
   ```yaml
   volumes:
     - ./appsettings.json:/app/appsettings.json:ro
   ```
2. **Environment Variable Injection**: Provide secrets via environment variables or an `.env` file with restricted read permissions (`chmod 600 .env`):
   ```bash
   GitHubApp__WebhookSecret=your_webhook_secret_here
   GitHubApp__PrivateKey="-----BEGIN RSA PRIVATE KEY-----\nMIIE...\n-----END RSA PRIVATE KEY-----"
   ```
   Note: The runtime automatically converts literal `\n` in `GitHubApp:PrivateKey` to standard newline characters.

---

## 7. Verifying Effective Configuration

Verify service liveness and build identity through the default health endpoint:
```bash
curl http://localhost:3456/health
```

The default response returns:
- `status` (`"healthy"`), `timestamp` (UTC)
- Immutable build identity (`version`, `commit`, `imageDigest`, `buildTime`, `deployment`)

Pass `?verbose=true` to inspect active capabilities, module states, and recent runtime errors:
```bash
curl "http://localhost:3456/health?verbose=true"
```

The verbose response adds:
- `startedAt` and `uptimeSeconds`
- `capabilities.abiEngine` (`native` / `managed` / `unavailable` / `disabled`), `capabilities.conversationGuardPermission` (`verified` / `disabled` / `no-repositories` / `failed`), and `capabilities.packageUpdatePermission` (`verified` / `dry-run` / `disabled` / `failed`)
- `modules.*` per-module `enabled`, `dryRun`, and safety switches (`archiveEnabled`, `allowManagedFallback`)
- `runtime.lastError` / `runtime.lastErrorAt` (populated automatically from host `LogError` events with secrets redacted) and `sources` feed health (`Lookout`, `RustCrates`, `CveActiveWatch`)

---

## 8. Multi-Distribution Configuration Boundary

Although `abaci-bot` is built for `openRuyi`, its governance pipeline supports other RPM-based distributions through a unified configuration boundary:

- **Belongs in configuration**: instance endpoints (Lookout, crates.io, OBS `BaseUrl`/`Project`/`TargetRepository`/`TargetArch`, repodata URLs, optional documentation links such as `BotState:GeneralDocumentationLinks` and per-module `DocumentationLinks`), target repositories and branch policies, IANA timezones (`MilestoneSync:TimeZoneId`), numeric thresholds, and feature/dry-run switches.
- **Out-of-the-box default strategy**: code defaults target `openRuyi` out of the box (for example, `MilestoneSync:TimeZoneId = "Asia/Shanghai"`, `PackageUpdate:Obs`), and deployments for other RPM distributions override those instance-specific values in `appsettings.json`.
- **Stays in code constants**: the managed GitHub label taxonomy ([`GitHubLabels.cs`](../Services/GitHubLabels.cs)), priority-ordered pipeline invariants, and localized message framing templates.
