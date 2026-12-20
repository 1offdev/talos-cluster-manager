# HTTPS reverse proxies

Use a dedicated hostname such as `https://manager.example.org` with a trusted TLS certificate. Serve at the root path. The manager uses absolute routes for Blazor, downloads and authentication. Hosting under a prefix such as `/talos` is unsupported.

## Proxy in Docker

Connect your proxy to a dedicated Docker network shared with the manager. For example, create the network once with `docker network create manager-edge` and attach your existing proxy service to it. Get the proxy's IP **on that network** with `docker network inspect manager-edge`. Reserve a stable proxy address or trust the subnet only if every container on it is trusted.

For a [quick install](README.md#quick-install-with-docker-compose), save [compose.proxy.yaml](https://raw.githubusercontent.com/1offdev/talos-cluster-manager/main/compose.proxy.yaml) beside `compose.yaml`. Keep the image setting in `.env`, uncomment these four settings and replace the example hostname, proxy address and network name.

```dotenv
COMPOSE_FILE=compose.yaml:compose.proxy.yaml
TALOS_MANAGER_PUBLIC_ORIGIN=https://manager.example.org
TALOS_MANAGER_TRUSTED_PROXIES=192.0.2.10
TALOS_MANAGER_PROXY_NETWORK=manager-edge
```

Use Docker Compose v2.24.4 or later on Linux or macOS. The [proxy override](compose.proxy.yaml) removes the published host port and adds the network alias `talos-manager`. The proxy forwards requests to `http://talos-manager:5080`. Loopback inside the proxy points to the proxy itself.

```sh
docker compose config --quiet
docker compose up -d --no-build --pull always --wait
docker compose exec -T manager cat /state/data/setup-token
```

Read the token only on first run. Leave `COMPOSE_FILE` in place for future updates. For a [source build](OPERATIONS.md#docker-compose), leave `TALOS_MANAGER_IMAGE` unset and use `docker compose up -d --build --wait` instead.

### When another Compose project includes the manager

If a deployment tool loads a parent Compose file, list both manager files under one `include` entry. The parent decides which files to load. Setting `COMPOSE_FILE` in the included project’s `.env` cannot add an override to that entry.

Replace `/srv/manager` with the directory containing the two YAML files and `.env`. Keep the existing parent project name to reuse its named volumes.

```yaml
include:
  - path:
      - /srv/manager/compose.yaml
      - /srv/manager/compose.proxy.yaml
    env_file: /srv/manager/.env
services: {}
```

The order matters. Compose merges the override into the base before including the service. Keep the image, public origin, trusted proxies and network name in `.env`. The parent does not need `COMPOSE_FILE`. Use the same parent project for updates. For initial setup, [read the token from the running container](OPERATIONS.md#find-the-setup-token-in-docker).

### Dual-stack Docker networks

If a login page sometimes loses styling or sign-in returns HTTP 400, check whether the proxy can reach the manager over both IPv4 and IPv6. From the Docker host, replace `manager-edge` with the shared network name.

```sh
docker network inspect manager-edge --format '{{range .Containers}}{{println .Name .IPv4Address .IPv6Address}}{{end}}'
```

Use the proxy container’s addresses on this network. Omit the prefix lengths such as `/24` and `/64`. Keep other containers outside the trust list. Reserve both addresses for the proxy so a different container cannot inherit trust if addresses change.

```dotenv
TALOS_MANAGER_TRUSTED_PROXIES=192.0.2.10,2001:db8::10
```

After editing `.env`, recreate the manager from the same Compose directory with the same project and volumes. A restart alone keeps the old environment.

```sh
docker compose up -d --no-build --force-recreate --wait manager
```

Reload the public HTTPS page. The manager validates every request, including stylesheets and sign-in. A connection from an untrusted address cannot report HTTPS. The internal health probe alone does not verify the browser path.

## Proxy on the host

Use the base Compose file with its loopback port. Set only `TALOS_MANAGER_PUBLIC_ORIGIN` and `TALOS_MANAGER_TRUSTED_PROXIES` in `.env`. Forward to `http://127.0.0.1:5080`. When reaching a container through the host port, the immediate peer seen by the manager is often the Docker bridge gateway. Check your network configuration. With both processes running natively on the same machine the peer can be `127.0.0.1`.

## Configure your proxy

| Proxy | Settings |
|---|---|
| Traefik | Load [the dynamic file](examples/traefik.yml) through the file provider. Adjust the hostname and HTTPS entry point. Supply a matching certificate or set your configured certificate resolver under `tls`. WebSocket upgrades are automatic. |
| Nginx | Include [the example](examples/nginx.conf) in the `http` context. Set the hostname and certificate paths. For Docker networking change `proxy_pass` to `http://talos-manager:5080`. Redirect HTTP to HTTPS in your HTTP virtual host. Validate with `nginx -t` before reloading. |
| Nginx Proxy Manager | Add a Proxy Host for the public hostname. Choose scheme **http**, forwarding hostname **talos-manager**, port **5080** and enable **Websockets Support**. Disable **Cache Assets**. On **SSL**, choose a valid certificate and **Force SSL**. Use the shared Docker network. |

Protect the admin endpoint with your network access controls. Keep authentication query strings out of proxy logs. Preserve the public `Host` including any nonstandard port, browser `Origin` and WebSocket upgrade headers. Overwrite `X-Forwarded-Proto` at the TLS terminator. Disable proxy caching and use a long WebSocket read timeout. Run one manager replica.

## Authentication and troubleshooting

- Proxy mode requires both settings. The origin is the exact external HTTPS URL without a path. It also sets the passkey domain and takes precedence over `TALOS_MANAGER_PASSKEY_ORIGIN`. The trust list accepts comma-separated IPs or dedicated CIDRs. Only the last hop's forwarded scheme is used. Leave `ASPNETCORE_FORWARDEDHEADERS_ENABLED` unset.
- After switching hostnames, sign in with the administrator password and register passkeys on the new domain. Existing localhost passkeys remain scoped to localhost. For SSO register the new `/signin-oidc` callback at the provider and save the configuration again from **Single sign-on** on the new origin.
- **HTTP 400** usually means the immediate peer, forwarding scheme, Host or port does not match. Use the external HTTPS address. The internal `/healthz` probe continues to work over HTTP.
- **HTTP 502** usually means the proxy cannot reach the manager. Check the shared network, hostname and HTTP port. If the page loads but loses interactivity, verify `/_blazor` upgrades to WebSocket with status 101.
- To return to direct localhost access, remove the proxy variables and `COMPOSE_FILE` and recreate the service with the base Compose file. Retain the same project and volumes.
