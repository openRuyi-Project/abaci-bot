# Configure the bot

Configure `abaci-bot` with a minimal `appsettings.json` file and environment-variable secrets.

## Overview

`abaci-bot` loads configuration in standard ASP.NET Core precedence order (later sources override
earlier ones):

1. Code defaults in `Options/*.cs`.
2. `appsettings.json`.
3. `appsettings.<ASPNETCORE_ENVIRONMENT>.json`.
4. Environment variables (use double underscores `__` for nested keys, such as `GitHubApp__AppId`).

Keep `appsettings.json` minimal by specifying only values that differ from code defaults. Look up
every option, type, default, and valid range in the
[Configuration reference](../reference/options.md) or `appsettings.demo.jsonc`.

## Before you begin

- Complete the GitHub App setup in [Deploy the bot](deploy.md#create-the-github-app).
- Have your `AppId`, `InstallationId`, `PrivateKey`, `WebhookSecret`, and `TeamName` ready.

## Create a minimal configuration file

Create `appsettings.json` with non-secret deployment settings.

```json
{
  "GitHubApp": {
    "TeamName": "captains"
  },
  "BotState": {
    "StateDirectory": "/state",
    "DefaultLocale": "en"
  }
}
```

## Set secrets with environment variables

Store credentials in a protected `.env` file (`chmod 600 .env`, loaded by `docker-compose.yml`) or
in `/etc/default/abaci-bot` (loaded by systemd) instead of committing secrets to Git:

```ini
GitHubApp__AppId=123456
GitHubApp__InstallationId=78901234
GitHubApp__WebhookSecret=<webhook-secret>
GitHubApp__PrivateKey="-----BEGIN RSA PRIVATE KEY-----\n...\n-----END RSA PRIVATE KEY-----"
```

If you omit `GitHubApp:TeamName` from `appsettings.json`, also set `GitHubApp__TeamName` in the
environment file. Literal `\n` sequences in `GitHubApp:PrivateKey` are converted to newlines
automatically at startup. Note that container environment variables remain visible to host
administrators via `docker inspect`.

## Configure the persistent state directory

`abaci-bot` stores persistent state (`bot-state.json`, `bot-state.lock`, Lookout timestamps, and
the `webhook-inbox/` queue) in `BotState:StateDirectory`.

Always set `BotState:StateDirectory` to an explicit absolute path in production (such as `/state`
in Docker or `/var/lib/abaci-bot` in systemd). When `BotState:StateDirectory` is empty, `abaci-bot`
resolves a fallback path in this order:

1. `LocalApplicationData/abaci-bot` (when `Environment.SpecialFolder.LocalApplicationData` is set).
2. `$XDG_DATA_HOME/abaci-bot`.
3. `$HOME/.local/share/abaci-bot`.
4. `<temp>/abaci-bot-state`.

## Optional: Enable and tune background automation

Before turning off dry-run mode on automated background services, review their safety requirements:

- **Automated package updates and OBS verification**: Configure `PackageUpdate:TargetRepository`,
  `PackageUpdate:Enabled`, and `PackageUpdate:DryRun`. Enable `PackageUpdate:Obs:RequireObsSuccessAfterMerge`
  to verify post-merge OBS builds before clearing blocked packages.
- **Active CVE watch**: Configure `CveActiveWatch:TargetRepository`, `CveActiveWatch:Enabled`, and
  `CveActiveWatch:DryRun`. Set `CveSecurity:NvdApiKey` to raise NIST NVD rate limits.
- **Documentation footer links**: Set `BotState:GeneralDocumentationLinks` for links shared across
  all consolidated review comments, and per-module `DocumentationLinks` for targeted guidance.
- **Other RPM distributions**: Override `MilestoneSync:TimeZoneId`, `RebuildImpact:PrimaryXmlUrl`,
  and `PackageUpdate` upstream endpoints to adapt `abaci-bot` outside `openRuyi-Project`.

## Verify configuration

1. Start the service. Invalid bounds or missing required permissions fail fast at startup via
   `IValidateOptions<T>` validators and startup probes.
2. Query `GET /health?verbose=true` to confirm active module flags and dry-run states.

## See also

- [Configuration reference](../reference/options.md) — complete option catalog.
- [Safety and failure modes](../concepts/safety.md) — dry-run defaults and permission probes.
- [Monitor the bot](monitor.md) — inspect `/health?verbose=true` output.
