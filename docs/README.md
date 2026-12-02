# Documentation

Welcome to the reference documentation for `abaci-bot`.

This directory contains architectural specifications, deployment guides, operational manuals, label taxonomies, and per-module reference documentation.

---

## Reading Paths

Depending on your role and task, follow the recommended reading path below:

```mermaid
flowchart TD
    Start["Documentation Index"] --> Op["Operators & DevOps"]
    Start --> Contrib["Maintainers & Contributors"]
    Start --> Sec["Security & Release Managers"]

    Op --> Dep["deployment.md<br>(Docker, systemd, Nginx)"]
    Op --> Cfg["configuration.md<br>(appsettings, Secrets, Health)"]
    Op --> Lbl["labels.md<br>(Taxonomy & Upstream Setup)"]

    Contrib --> Arch["architecture.md<br>(Pipeline & Mutex State Machine)"]
    Contrib --> Mods["modules/*.md<br>(Per-Module Logic & Options)"]
    Contrib --> Tst["testing.md<br>(Triggers, Test Harness & CI)"]

    Sec --> Abi["modules/abi-compliance.md<br>(Libabigail & Artifacts)"]
    Sec --> Vuln["modules/vulnerability.md<br>(OSV, NVD & Fail-Safe)"]
    Sec --> Spdx["modules/spdx-compliance.md<br>(SPDX License Rules)"]
```

---

## Core System Guides


| Document | Purpose and Scope |
|---|---|
| [`architecture.md`](architecture.md) | Pipeline event flow, module execution priority, LabelMutexEngine state machine, and background workers. |
| [`deployment.md`](deployment.md) | System requirements, container deployment, systemd unit templates, reverse proxy setup, GitHub App permissions, and rollback. |
| [`configuration.md`](configuration.md) | Configuration hierarchy, whole-line comment conventions, environment variables, secret management, and `/health` verification. |
| [`labels.md`](labels.md) | Exhaustive label taxonomy, official vs bot extensions, mutex groups, upstream `gh` setup commands, and migration procedures. |
| [`testing.md`](testing.md) | Test harness, webhook trigger matrix, local testing procedures, coverage requirements, and sandbox validation. |

---

## Module References

- User guides live in [`modules/`](modules/) (quick start, what you will see, basic options, troubleshooting).
- Advanced operator guides live in [`advanced/`](advanced/) (`obs-verification.md`, `package-update-tuning.md`, `cve-scanning.md`).
- Technical implementation details, state machines, and test suites live in [`internals/`](internals/).

The canonical module list with links to each page is generated from `[ModuleDoc]` metadata into the root README:
[Capabilities & Modules](../README.md#capabilities--modules).

> Defaults are owned by `Options/*.cs`, catalog metadata by `[ModuleDoc]`, and label constants by `Services/GitHubLabels.cs`.
> Contract tests keep `appsettings.demo.jsonc`, `docs/labels.md`, `README.md`, and generated `docs:begin/end` regions aligned with the code.
