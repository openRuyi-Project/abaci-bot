# abaci-bot

`abaci-bot` is a .NET 10 GitHub App webhook daemon that automates pull-request triage, compliance
checks, and package maintenance for `openRuyi-Project` and other RPM-based Linux distributions.

## Quickstart

Follow the 10-minute [Quickstart](docs/quickstart.md) to register the GitHub App, create the
required labels, configure `appsettings.json`, and verify your first pull request.

For the full catalog of governance modules and background services, see the
[Modules reference](docs/reference/modules.md).

## Health check

Confirm that the running service is healthy:

```bash
curl -f http://localhost:3456/health
```

Pass `?verbose` to inspect module flags, ABI engine tier, dispatcher queue metrics, and
upstream data source status. See [Monitor the bot](docs/guides/monitor.md).

## Documentation

- [Documentation map](docs/index.md) — find guides by goal.
- [Deploy the bot](docs/guides/deploy.md) — GitHub App setup, Docker Compose, systemd, and Nginx.
- [Configure the bot](docs/guides/configure.md) — minimal configuration, secrets, and state storage.
- [Configuration reference](docs/reference/options.md) — every option, type, default, and range.
- [Troubleshoot common issues](docs/guides/troubleshoot.md) — symptoms, causes, and fixes.
- [System architecture](docs/internals/architecture.md) — pipeline priorities and background workers.

## Help and license

Open an issue in the `openRuyi-Project/abaci-bot` repository to report bugs or request features.

This project is licensed under the MIT License. See [LICENSE](LICENSE).
