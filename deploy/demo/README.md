# Public demo deployment

Runs Switchboard in [demo mode](../../docs/demo.md) with the sample configuration, behind Caddy with automatic HTTPS. Visitors open the console without an account and can look at everything but change nothing. Stored messages are deleted after 24 hours.

| File | Purpose |
|---|---|
| `docker-compose.yml` | Switchboard (no published port, read-only root file system, resource limits, health check) and Caddy in two profiles: `https` and `http` |
| `Caddyfile` | Reverse proxy: TLS, compression, HSTS, `/metrics` hidden; Switchboard's own security headers pass through |
| `.env.example` | Domain, profile, retention and an optional fixed administrator |

## Deploy on a fresh Linux server

You need a server with a public IP address, ports 80 and 443 reachable, and a DNS `A` (and `AAAA`, if the server has IPv6) record for the demo's domain pointing at it. 1 vCPU and 1 GB of memory are enough.

```bash
# Docker Engine and the compose plugin (Debian and Ubuntu; see docs.docker.com for other systems)
curl -fsSL https://get.docker.com | sudo sh
sudo usermod -aG docker "$USER" && newgrp docker

# if a firewall is active
sudo ufw allow 80/tcp && sudo ufw allow 443/tcp && sudo ufw allow 443/udp

git clone https://github.com/ozcanblkn/Switchboard.git
cd Switchboard/deploy/demo
cp .env.example .env
nano .env                          # set DEMO_DOMAIN; keep COMPOSE_PROFILES=https

docker compose up -d --build       # or: docker compose pull && docker compose up -d, to use a released image
docker compose ps                  # both services should become healthy within a minute
docker compose logs -f caddy       # watch the certificate being obtained
```

Open `https://<your domain>`. The console shows the demo banner and signs you in as the `demo` visitor.

To manage the instance, open `https://<your domain>/#/login` and sign in as `admin`. Unless you configured a fixed administrator in `.env`, the password was generated on first start:

```bash
docker compose exec switchboard cat /data/initial-admin-password.txt
```

Administrators can start, stop and pause channels, reprocess messages and clear queues. The configuration is mounted read-only, so saving channels from the console fails; change the files in `samples/config` and update instead.

## Try it locally

Uses plain HTTP on port 8080 and needs no domain:

```bash
cd deploy/demo
COMPOSE_PROFILES=http docker compose up -d --build --wait
curl -s http://localhost:8080/api/auth/me    # {"username":"demo","role":"viewer","demo":{...}}
COMPOSE_PROFILES=http docker compose down -v
```

Set `DEMO_HTTP_PORT` if 8080 is taken.

## Update

```bash
cd Switchboard
git pull
cd deploy/demo
docker compose up -d --build       # or: docker compose pull && docker compose up -d
docker image prune -f
```

Caddy keeps its certificates in the `caddy-data` volume, so updates do not request new ones. Administrator sessions end when the Switchboard container restarts.

## Take it down

```bash
cd Switchboard/deploy/demo
docker compose down                # stop and remove the containers; data and certificates are kept
docker compose down -v             # also delete the message store and the certificates
```

Remove the DNS record afterwards if the domain should stop pointing at the server.

## Notes

- Switchboard publishes no port. Only Caddy can reach it, which is why it trusts the `X-Forwarded-For` header Caddy sets (`ASPNETCORE_FORWARDEDHEADERS_ENABLED`); per-visitor rate limits depend on it. Caddy ignores that header from clients, so visitors cannot spoof their address. Do not publish port 8080 of the `switchboard` service.
- The sample channels talk to each other over MLLP inside the container. Their ports are not published, and inbound HTTP sources are closed in demo mode, so nothing from outside can write to the store.
- `/metrics` answers 404 through the proxy. Scrape it from inside the Docker network if you need it.
- Logs are rotated by Docker (three files of 10 MB per container).
