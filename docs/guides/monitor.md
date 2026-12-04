# Monitor the bot

Use the `/health` endpoints and structured logs to monitor liveness, worker pool health, startup
capabilities, and upstream data sources.

## Overview

`abaci-bot` exposes an unauthenticated liveness endpoint at `GET /health` for container
orchestrators and an extended diagnostic view at `GET /health?verbose=true`. Neither endpoint
exposes secrets, filesystem paths, or environment variables.

## Check liveness with the `/health` endpoint

Send an HTTP `GET` request to `/health`:

```bash
curl -f http://localhost:3456/health
```

A healthy instance returns HTTP `200` with build and deployment metadata (`status`, `timestamp`,
`version`, `commit`, `imageDigest`, `buildTime`, `deployment`).

If `WebhookDispatcher` has zero alive workers while workers are configured
(`ConfiguredWorkers > 0 && AliveWorkers == 0`), `/health` returns **HTTP `503`** with
`"status": "degraded"`. In Docker Compose, the healthcheck marks the container as `unhealthy`,
but `restart: unless-stopped` does not restart a running container solely because it is unhealthy;
automatic restarts require a Kubernetes liveness probe or an external restarter.

## Inspect runtime state with the verbose health endpoint

Restrict `?verbose=true` to localhost or internal monitoring networks at your reverse proxy, then
query it for operational details:

```bash
curl -f "http://localhost:3456/health?verbose=true"
```

Key diagnostic sections in the response:

- **`capabilities`**: Reports `abiEngine` (`native`, `managed`, `unavailable`, or `disabled`),
  `conversationGuardPermission`, and `packageUpdatePermission` (`verified`, `partial`, or
  `disabled`).
- **`modules`**: Shows each module's `enabled`, `dryRun`, and safety switches (such as
  `archiveEnabled` and `allowManagedFallback`).
- **`dispatcher`**: Reports `capacity`, `reservedSlots`, `queuedCount`, `activeCount`,
  `delayedRetryCount`, `configuredWorkers`, `aliveWorkers`, `inboxPendingCount`,
  `inboxPendingBytes`, and `inboxQuarantinedCount`.
- **`runtime`**: Shows `lastError` and `lastErrorAt` for recent pipeline or persistence errors.
- **`sources`**: Shows sweep status (`healthy`, `degraded`, `failed`, or `disabled`), timestamps,
  candidate counts, and consecutive failures for `Lookout`, `RustCrates`, and `CveActiveWatch`.

## Read structured logs

Inspect container or systemd logs to trace webhook delivery IDs and background sweeps:

```bash
docker compose logs -f abaci-bot
```

For systemd deployments:

```bash
journalctl -u abaci-bot -f
```

## See also

- [Troubleshoot common issues](troubleshoot.md) — diagnose degraded status or failed sweeps.
- [System architecture](../internals/architecture.md) — understand dispatcher and inbox metrics.
