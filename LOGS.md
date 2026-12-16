# Manager diagnostics

Use **Administration → Logs** for operational failures and **Audit log** for who changed what. The Logs page, its settings and the manager support ZIP require a valid administrator session. Members can give an administrator the short reference shown with a sign-in error.

## If you cannot sign in

Run these commands from the manager's Compose project directory with access to the Docker host. Use the same project name and Compose files as the installation.

Follow the last 30 minutes and reproduce the issue once. Press Ctrl+C to stop following.

```sh
docker compose logs --since 30m --follow manager
```

Search the current file and retained archives on the running manager. Replace the example reference with the 16 characters on the error page.

```sh
docker compose exec -T manager sh -c 'grep -F -- "$1" /state/data/logs/manager*.jsonl' sh 0123456789abcdef
```

If the container is stopped but still exists, copy the log directory to a private location. Keep these files out of version control.

```sh
umask 077
mkdir -p manager-log-review
docker compose cp manager:/state/data/logs/. ./manager-log-review/
```

For standalone Docker, substitute the container name for CONTAINER.

```sh
docker logs --since 30m --follow CONTAINER
```

For native installations on Linux or macOS, use the service account and its actual data directory.

```sh
tail -n 100 -F "${TALOS_MANAGER_HOME:-$HOME/.local/share/talos-manager}/logs/manager.jsonl"
```

Logs do not require the database, a cluster connection or a successful login. Failures before logging starts, including a missing data volume, can appear only in the process or container output. Keep the original protection keys and database together during troubleshooting. Do not reset either to regain access.

## Keycloak and OpenID Connect

1. Keep your local administrator session open. Go to **Administration → Single sign-on** at the public HTTPS address. For Keycloak use the exact realm issuer, such as `https://identity.example.org/realms/example`. Leave off the discovery document path.
2. Select **Test SSO connection**. The manager tests HTTPS, discovery, issuer equality, advertised endpoints and signing keys from its own network. It does not save changes, send the client secret or verify the interactive login. Select **View test in logs** for the matching entries.
3. For an internal CA, paste public PEM CA certificates into **Trusted CA certificates**. They replace system trust for this provider only. Ensure every backchannel endpoint chains to a trusted root and the provider serves required intermediates. The browser separately needs to trust the login page. Never paste a private key.
4. Set up a confidential client with Standard flow, client authentication, PKCE S256, the `openid` scope and the exact redirect URI displayed on **Single sign-on**. Save and try signing in through a private browser window. Check the identity provider's signed `sub` for this client against the administrator subject or an enabled member’s link.
5. Search Logs using the reference. For DNS or timeout errors, check routing from the manager to the provider. For an issuer mismatch, compare the discovery issuer exactly, including scheme, public hostname, realm and trailing slash. For callback failures, check the registered redirect, [reverse proxy](REVERSE-PROXY.md), clock, browser cookies and client credentials. Avoid sharing callback URLs, headers or tokens.

### Discovery succeeds but the browser stays on the sign-in page

When discovery advertises pushed authorization requests (PAR), the manager sends an HTTPS POST before redirecting the browser. A failed POST can occur before any user signs in. Check the reverse proxy and provider HTTP access logs for the same UTC time and the path from the discovery field `pushed_authorization_request_endpoint`. Compare the proxy status with the upstream status. Avoid logging request bodies, cookies or authorization headers.

The manager records the HTTP status and recognized OAuth error codes. For `invalid_client`, check the client ID, current secret and client authentication method in the configured realm. For PAR with HTTP 401 and `invalid_request`, Keycloak can reject client authentication before validating the redirect. Check that the client is enabled in the issuer realm, uses **Client ID and Secret**, and has its current secret saved in the manager. For HTTP 400 and `invalid_request`, check the exact redirect URI, PKCE policy and provider logs. For a 403 or 404 without an OAuth code, check whether the proxy routes POST requests on this endpoint to the provider. Keep TLS verification and PAR enabled.

## Live view and retention

The viewer shows the latest 500 recorded events since startup, newest first. Use **Pause** to read without movement and **Resume** to catch up within that window. The last sync time shows viewer freshness. Older events may still be in the files. Click a reference to see related entries. The support ZIP contains the entire recent window, regardless of filters, plus manager, runtime, tool versions and logging settings. It excludes the database, raw exceptions, credentials, request bodies and tool output. Review before sharing. The separate per-cluster bundle remains under deployment diagnostics.

**Log settings** controls what gets recorded across the viewer, files and manager console. Information is the default. Warning excludes normal progress. Error also skips warnings, including some references. Debug adds steps for 15 minutes or until restart and then returns to the saved minimum. A reference may disappear if an event is filtered or rolls off. Changing a viewer filter never changes recording.

The manager defaults to four 5 MiB JSON Lines files in the data volume, 20 MiB total. The count includes the active file. Select 1–10 files of 1, 2, 5, 10 or 20 MiB each. The newest archive is `manager.1.jsonl`. Lower limits can delete oversized files immediately after confirmation. The manager saves the policy in `logs/settings.json`. Litestream streams SQLite separately and does not replicate these files.

Compose uses Docker's local logging driver with four 5 MB files per container. Existing installs must merge the following under `services.manager` in their existing Compose file and recreate the container to change Docker retention. Preserve the project name, settings and volumes. If your organization collects logs with another driver, configure rotation there instead.

```yaml
logging:
  driver: local
  options:
    max-size: "5m"
    max-file: "4"
```

After active operations finish, apply the Compose change.

```sh
docker compose config --quiet &&
docker compose up -d --no-build --force-recreate --wait manager
```

Native service managers, Kubernetes node logs, proxies, audit history and external collectors have independent retention policies. Set their limits separately and monitor volume free space. Never redirect unbounded console output into a permanent file.
