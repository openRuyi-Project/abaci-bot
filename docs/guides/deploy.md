# Deploy the bot

Install and run `abaci-bot` in production using Docker Compose or native systemd behind an HTTPS
reverse proxy.

## Deployment options

- **Docker Compose (recommended)**: Uses the official Fedora 45 OCI image
  (`ghcr.io/openruyi-project/abaci-bot:latest`), which bundles .NET 10, Libabigail (`abipkgdiff`),
  and RPM v4/v6 tools.
- **Native systemd**: Runs the published .NET 10 binary directly on a Fedora 45+ host.

## System requirements

| Component | Requirement | Notes |
|---|---|---|
| Operating system | Linux (Fedora 45+ recommended) | Native RPM v4 and v6 payload extraction support. |
| ABI tools | Libabigail 2.6+ (`abipkgdiff`) | Required unless managed fallback override is enabled. |
| Package tools | `rpm`, `rpm2cpio`, `cpio` | Used to unpack RPM payloads for ABI inspection. |
| Runtime | .NET 10 LTS, `libicu`, `tzdata` | Required for native systemd hosts. |
| GitHub access | Organization admin access | Needed to register the GitHub App and maintainer team. |

## Before you begin

- Confirm you can expose an HTTPS endpoint (`https://<your-host>/api/webhook`) forwarding to port
  `3456`.
- Provision every managed label in your target repositories. See
  [Labels and mutex rules](../concepts/labels.md#provision-labels-with-github-cli).

## Create the GitHub App

Register one GitHub App per organization.

1. Open **Organization Settings > Developer settings > GitHub Apps > New GitHub App**.
2. Set **Webhook URL** to `https://<your-host>/api/webhook`, check **Active**, and generate a
   **Webhook secret** with `openssl rand -hex 32`. Leave **SSL verification** enabled.
3. Grant these permissions:

   | Scope | Permission | Purpose |
   |---|---|---|
   | Repository | **Actions: Read-only** | Download workflow artifacts for ABI diffing and checksums. |
   | Repository | **Contents: Read and write** | Read specs and commit automated updates (`Read-only` if `PackageUpdate` is disabled or in dry-run). |
   | Repository | **Issues: Read and write** | Apply labels, post comments, and file tracking issues. |
   | Repository | **Pull requests: Read and write** | Apply labels, read reviews, and open automated update pull requests. |
   | Repository | **Metadata: Read-only** | Required by GitHub Apps and sufficient for collaborator probes. |
   | Organization | **Members: Read-only** | Resolve the maintainer team (`GitHubApp:TeamName`). |

4. Subscribe to **Issue comments**, **Pull requests**, **Pull request reviews**,
   **Pull request review comments**, and **Workflow runs**.
5. Click **Generate a private key** and download the `.pem` file.
6. Click **Install App**, select `<your-org>`, and note the numeric ID at the end of
   `/settings/installations/<id>`.
7. Create an organization team under `<your-org>` matching `GitHubApp:TeamName` (for example
   `captains`) and add your maintainers.

## Deploy with Docker Compose

Run the official container image as non-root user `1654:1654`. Using `env_file` with
`required: false` requires Docker Compose v2.24 or later.

1. Create `/opt/abaci-bot/` with `appsettings.json` (see [Configure the bot](configure.md)), a
   `chmod 600` `.env` file containing `GitHubApp__AppId`, `GitHubApp__InstallationId`,
   `GitHubApp__WebhookSecret`, and `GitHubApp__PrivateKey`, and `docker-compose.yml`:

   ```yaml
   services:
     abaci-bot:
       image: ghcr.io/openruyi-project/abaci-bot:latest
       container_name: abaci-bot
       restart: unless-stopped
       stop_grace_period: 60s
       ports:
         - "127.0.0.1:3456:3456"
       volumes:
         - ./appsettings.json:/app/appsettings.json:ro
         - ./state:/state
       env_file:
         - path: .env
           required: false
       environment:
         - ASPNETCORE_ENVIRONMENT=Production
         - ASPNETCORE_HTTP_PORTS=3456
         - BotState__StateDirectory=/state
         - ABACI_IMAGE_DIGEST=${ABACI_IMAGE_DIGEST:-unknown}
       healthcheck:
         test: ["CMD", "curl", "-f", "http://localhost:3456/health"]
         interval: 30s
         timeout: 5s
         start_period: 10s
         retries: 3
       security_opt:
         - no-new-privileges:true
       user: "1654:1654"
   ```

2. Create the persistent state directory with UID/GID `1654:1654` ownership and restrict file
   permissions before starting the container:

   ```bash
   mkdir -p state
   sudo chown 1654:1654 state
   sudo chown 1654:1654 appsettings.json && sudo chmod 600 appsettings.json
   chmod 600 .env
   ```

3. Pull the release manifest (which sets `ABACI_IMAGE_DIGEST` for Compose interpolation, while
   service-level `env_file` injects `.env` into the container) and start the container:

   ```bash
   gh run download -R openRuyi-Project/abaci-bot --name deployment-manifest --dir .
   docker compose --env-file deployment-manifest.env up -d
   ```

   Note that variables loaded via `env_file` remain visible to host administrators in
   `docker inspect`. If you build a local image instead of pulling from GHCR, run
   `./scripts/docker-build.sh -t abaci-bot:local` so commit metadata is embedded automatically.

## Optional: Deploy with systemd and Nginx

For bare-metal Fedora 45 hosts, install native tools, download the release binary, and configure a
systemd unit plus Nginx TLS.

1. Install host dependencies and create a dedicated service user (`abaci`). Keep `/opt/abaci-bot`
   owned by `root:abaci` (`750`) so the service user reads binaries and configuration without owning
   them, and grant `abaci:abaci` ownership on `/var/lib/abaci-bot` for state:

   ```bash
   sudo dnf install -y --setopt=install_weak_deps=False curl libabigail rpm cpio libicu
   sudo useradd -r -s /sbin/nologin -d /opt/abaci-bot abaci
   sudo mkdir -p /opt/abaci-bot /var/lib/abaci-bot
   sudo chown root:abaci /opt/abaci-bot && sudo chmod 750 /opt/abaci-bot
   sudo chown abaci:abaci /var/lib/abaci-bot && sudo chmod 750 /var/lib/abaci-bot
   ```

2. Download the self-contained Linux x64 binary into a writable directory and install it into
   `/opt/abaci-bot/abaci-bot`:

   ```bash
   gh release download -R openRuyi-Project/abaci-bot -p abaci-bot -D /tmp/abaci-bot-release
   sudo install -o root -g abaci -m 750 /tmp/abaci-bot-release/abaci-bot /opt/abaci-bot/abaci-bot
   rm -rf /tmp/abaci-bot-release
   ```

   To build from source instead, run
   `dotnet publish abaci-bot.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o /tmp/abaci-bot-publish`
   and install `/tmp/abaci-bot-publish/abaci-bot` with `sudo install -o root -g abaci -m 750`.

3. Create `appsettings.json` (see
   [Create a minimal configuration file](configure.md#create-a-minimal-configuration-file)) and
   `abaci-bot.env` (containing your `GitHubApp__*` credentials, including `GitHubApp__TeamName` if
   it is not in `appsettings.json`) in your working directory, then install both with restricted
   permissions:

   ```bash
   sudo install -o root -g abaci -m 640 appsettings.json /opt/abaci-bot/appsettings.json
   sudo install -o root -g abaci -m 640 abaci-bot.env /etc/default/abaci-bot
   rm -f abaci-bot.env
   ```

4. Create `/etc/systemd/system/abaci-bot.service` and enable it:

   ```ini
   [Unit]
   Description=abaci-bot GitHub governance daemon
   After=network.target network-online.target
   Wants=network-online.target
   StartLimitIntervalSec=300
   StartLimitBurst=5

   [Service]
   Type=simple
   User=abaci
   Group=abaci
   WorkingDirectory=/opt/abaci-bot
   ExecStart=/opt/abaci-bot/abaci-bot
   Restart=always
   RestartSec=10
   KillMode=mixed
   TimeoutStopSec=60
   LimitNOFILE=65536
   ProtectSystem=full
   ProtectHome=true
   NoNewPrivileges=true
   PrivateTmp=true
   StateDirectory=abaci-bot
   Environment=ASPNETCORE_ENVIRONMENT=Production
   Environment=ASPNETCORE_HTTP_PORTS=3456
   Environment=BotState__StateDirectory=/var/lib/abaci-bot
   EnvironmentFile=-/etc/default/abaci-bot

   [Install]
   WantedBy=multi-user.target
   ```

   ```bash
   sudo systemctl daemon-reload
   sudo systemctl enable --now abaci-bot
   ```

5. Configure Nginx to terminate TLS on port `443`, proxy `/` to `http://127.0.0.1:3456` with
   `client_max_body_size 25M` and `proxy_read_timeout 60s`, and restrict `/health?verbose=true` to
   internal networks.

## Verify installation

1. Run `curl -f http://localhost:3456/health` and confirm HTTP `200` with `"status": "healthy"`.
2. In your GitHub App settings, open **Advanced > Recent Deliveries** and redeliver a test event.
   Confirm an HTTP `200` response.
3. Open a draft pull request and confirm that triage labels appear.

## Post-installation

- **Upgrade**: Pull the new image digest (or replace the binary), then run
  `docker compose --env-file deployment-manifest.env up -d`. `stop_grace_period: 60s` allows
  `WebhookDispatcher` to drain in-flight jobs and persist pending deliveries to `/state/webhook-inbox`.
- **Rollback**: Pin `image:` to the previous GHCR digest and run `docker compose up -d`.
- **Uninstall**: Run `docker compose down`, remove `/opt/abaci-bot`, and uninstall the GitHub App
  from your organization settings.

## Troubleshooting

If startup aborts or webhooks return `401` or `503`, see
[Troubleshoot common issues](troubleshoot.md).

## Next steps

- Set secrets and tune optional modules in [Configure the bot](configure.md).
- Set up health and source monitoring in [Monitor the bot](monitor.md).
