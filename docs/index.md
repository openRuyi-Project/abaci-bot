# abaci-bot documentation

Use this map to find the right page for your goal.

## Get started

- [Quickstart](quickstart.md) — install the bot and verify your first pull request in 10 minutes.

## Understand how it works

- [Governance pipeline](concepts/governance-pipeline.md) — how webhook events become labels and
  consolidated review comments.
- [Labels and mutex rules](concepts/labels.md) — managed label taxonomy, single-choice mutex
  groups, and GitHub CLI provisioning commands.
- [Safety and failure modes](concepts/safety.md) — dry-run mode, permissions, ABI engine startup
  gates, and command confirmations.

## Operate the bot

- [Deploy the bot](guides/deploy.md) — GitHub App setup, Docker Compose, systemd, Nginx, upgrades,
  and rollback.
- [Configure the bot](guides/configure.md) — configuration precedence, secrets, state directory
  resolution, and automation tuning.
- [Monitor the bot](guides/monitor.md) — `/health` endpoints, structured logs, and upstream source
  diagnostics.
- [Troubleshoot common issues](guides/troubleshoot.md) — symptom-to-solution runbook for startup
  aborts, missing labels, webhooks, OBS verification, and GraphQL unarchiving.

## Extend the bot

- [Add a governance module](guides/add-a-module.md) — implement `IPullRequestModule`, register
  priorities, and add tests.
- [Change a managed label](guides/change-a-label.md) — add or rename a label, update mutex groups,
  and keep provisioning commands aligned.

## Look up reference data

- [Configuration reference](reference/options.md) — generated table of every `[ConfigField]` option.
- [Modules reference](reference/modules.md) — generated table of every pipeline module and
  background service.

## Maintainer internals

- [System architecture](internals/architecture.md) — event ingestion, module priority order,
  durable webhook inbox, and background workers.
- [Test suites and quality gates](internals/testing.md) — test suites, documentation contracts,
  style checks, and sandbox validation.
- [Documentation style guide](style-guide.md) — writing rules, page templates, glossary, and
  automated checks.
