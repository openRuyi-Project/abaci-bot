# Quickstart

Deploy `abaci-bot` and verify that it triages and labels a test pull request in about 10 minutes.

## Overview

`abaci-bot` is a GitHub App webhook daemon that applies workflow, compliance, and package-triage
labels to pull requests. This quickstart is for repository operators and distribution
maintainers setting up a new instance.

When you finish, you will have a running `abaci-bot` service returning HTTP `200` on `/health`
and a test pull request labeled automatically.

## Before you begin

Make sure you have:

- Admin access to a GitHub organization (`<your-org>`) containing your target package repository.
- A Linux host with Docker Compose and a public HTTPS endpoint forwarding to port `3456`.
- The GitHub CLI (`gh`) authenticated with permission to manage repository labels.

This quickstart uses Docker Compose. If you prefer a bare-metal host, follow
[Deploy with systemd and Nginx](guides/deploy.md#optional-deploy-with-systemd-and-nginx) when you
reach the startup step, then return here to verify.

## Install

Complete these four steps in order to register, label, configure, and start the bot.

### Create the GitHub App

Register a GitHub App on `<your-org>` with **Webhook URL** `https://<your-host>/api/webhook` and
a random **Webhook secret** (`openssl rand -hex 32`). Generate a `.pem` private key, install the
App on `<your-org>` to get your installation ID, and create a maintainer team (for example
`captains`).

For the required permission scopes and event subscriptions, see
[Create the GitHub App](guides/deploy.md#create-the-github-app).

### Provision managed labels

Every label `abaci-bot` writes must exist in the target repository before the first webhook
arrives. If a label is missing, GitHub rejects the write and the pipeline fails that event.

Run the `gh label create` commands in
[Provision labels with GitHub CLI](concepts/labels.md#provision-labels-with-github-cli).

### Configure the bot

Provide a minimal non-secret configuration file, pass credentials through environment variables,
and prepare the persistent state directory.

1. Create `appsettings.json` with only your non-secret overrides:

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

2. Create a protected `.env` file (`chmod 600 .env`) in the same directory with
   `GitHubApp__AppId`, `GitHubApp__InstallationId`, `GitHubApp__WebhookSecret`, and
   `GitHubApp__PrivateKey`. `docker-compose.yml` loads `.env` into the container automatically
   (while `--env-file deployment-manifest.env` supplies only image digest metadata). See
   [Set secrets with environment variables](guides/configure.md#set-secrets-with-environment-variables).
3. Create the persistent `state/` directory owned by the non-root container user (`uid 1654`) and
   restrict `appsettings.json` permissions. See
   [Configure the persistent state directory](guides/configure.md#configure-the-persistent-state-directory)
   for fallback rules:

   ```bash
   mkdir -p state
   sudo chown 1654:1654 state
   sudo chown 1654:1654 appsettings.json && sudo chmod 600 appsettings.json
   ```

### Start the service

Download the release manifest and `docker-compose.yml` per
[Deploy with Docker Compose](guides/deploy.md#deploy-with-docker-compose), then start the
container:

```bash
docker compose --env-file deployment-manifest.env up -d
```

If you deployed with systemd instead, start the `abaci-bot` unit and continue to verification.

## Verify with a test pull request

Confirm the service is healthy and processes a live GitHub event.

1. Check the liveness endpoint:

   ```bash
   curl -f http://localhost:3456/health
   ```

   Confirm it returns HTTP `200` with `"status": "healthy"`.
2. Open a draft pull request in your target repository.
3. Confirm that `abaci-bot` applies `Status: New`, `Workflow: In Dev`, `Target: Rolling`, and the
   matching change-type or build-system labels.
4. If startup aborts or labels do not appear, see
   [Troubleshoot common issues](guides/troubleshoot.md).

## Next steps

- Turn on optional package updates or active CVE sweeps in
  [Enable and tune background automation](guides/configure.md#optional-enable-and-tune-background-automation).
- Inspect runtime flags, ABI engine tier, and dispatcher metrics in
  [Monitor the bot](guides/monitor.md).
- Review dry-run defaults and permission gates in
  [Safety and failure modes](concepts/safety.md).
