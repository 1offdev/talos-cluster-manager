# Back up and recover Talos Cluster Manager

Use a manager build with **Backups** in the administrator navigation. The initial preview image predates this feature. Save a copy of the working image or its exact release digest and your Compose files alongside your recovery plan.

## Set up streaming

1. Create a private encrypted S3 bucket outside the managed clusters. Use a dedicated principal with bucket listing and read/write access limited to the selected prefix. Allow multipart uploads and aborts. Grant object deletion only for managed retention. For SSE-KMS grant access to the selected key. Keep versioned or immutable independent copies.
2. Sign in as the local administrator. Open **Backups**. Enter bucket, region, prefix and both credentials. For AWS leave the endpoint blank. For MinIO or RustFS use the HTTPS origin, select path-style addressing if required and supply any private issuing CA in PEM format. Changing the endpoint or trust requires re-entering the credentials.
3. Enter the local administrator password and select **Test bucket access**. This checks listing. Enable database streaming, review retention and re-enter the password to save. Select **Sync now** and **Verify restore**. Verification writes a random marker, waits for replication, restores to private scratch space, runs SQLite integrity checks and reads the marker.
4. Under **Disaster recovery**, download the encrypted kit. Keep it offline in a secure location separate from its passphrase, the server and the bucket. Test a restore before relying on it. Export a fresh kit after changes to settings, credentials or protection keys. The warning records kit generation only. Verify your own copy is safe.
5. Optionally select completed clusters for separate [etcd snapshots](ETCD-RECOVERY.md). Select **Snapshot etcd now** after saving to request an additional copy. Back up persistent volumes and application data separately.

The default manager sync interval is five seconds. Full snapshots default to every 24 hours with seven days of retention. This is asynchronous replication. A sudden outage can lose recent writes. Review the last daemon sync, WAL size and full snapshots on **Backups**. Advanced settings include validation, compaction verification, retention deletion, storage class and KMS. Use a storage class that supports immediate reads. Disable automatic deletion when the bucket manages retention, and ensure the bucket keeps all data needed for each restore point. Old streams stay in the original location after switching destinations.

Litestream 0.5.20 runs as a supervised process using a private local socket. Its configuration arrives on standard input. The manager controls one SQLite database and one S3 replica. It does not offer arbitrary process execution, other database paths, a remote control listener, or non-S3 storage backends. **Create snapshot** and **Enforce retention** pause streaming briefly. Use **Reset local metadata** only to repair a damaged local replication state after preserving an offline copy. Enable streaming again and verify a restore.

## Recover after losing the server

You need a working recovery kit, its passphrase, the backed-up administrator password and access to the bucket and any KMS key. The kit contains S3 credentials, destination information and the protection key ring, including resolved Keychain material. Its passphrase protects it with AES-256-GCM and PBKDF2-HMAC-SHA256. A replica alone cannot recover encrypted credentials after loss of the original keys. Keep a separate offline database and key backup too.

**Stop or isolate the original manager first.** Use the same application version on the recovery host. Do not run initial administrator setup. Place the kit in your private working directory as `manager-recovery.tcm`. Use Bash in a trusted terminal with tracing off.

### Docker Compose

Use the matching `compose.yaml` and `.env` with an image that supports recovery. The following commands use a fresh Compose project and leave existing volumes alone. Set a different project name for each drill. Run recovery before `up`.

```bash
export COMPOSE_PROJECT_NAME=talos-recovered
docker compose pull manager
read -rsp 'Recovery passphrase: ' phrase
echo
{ printf '%s\n' "$phrase"; cat manager-recovery.tcm; } |
  docker compose run --rm --no-deps -T manager --recover
unset phrase
```

Only after **Recovery complete**, start the same project.

```bash
docker compose up -d --no-build --wait
```

For a locally built image, use `docker compose build manager` instead of the pull command. Keep the project name in your private `.env` for future starts. The default port must be free.

### Native macOS or Linux

From the matching source checkout use new private directories. Keep the two exported paths for subsequent starts.

```bash
export TALOS_MANAGER_HOME="$HOME/.local/share/talos-manager-recovered"
export TALOS_MANAGER_KEYS="$HOME/.config/talos-manager-recovered/keys"
read -rsp 'Recovery passphrase: ' phrase
echo
{ printf '%s\n' "$phrase"; cat manager-recovery.tcm; } |
  dotnet run --project Manager -- --recover
unset phrase
```

After **Recovery complete**, run `dotnet run --project Manager --urls http://localhost:5080`. Recovered keys are private files. On macOS follow [the Keychain migration guide](Manager/Security/KEYCHAIN.md) to put them back in Keychain.

### Choose a restore point

Before an incident, open **Backups → Test point-in-time recovery** and choose a retained UTC instant. The manager restores a temporary copy without replacing the active database.

The default is the most recent replicated state. For a specific retained UTC instant, append the timestamp after `--recover`, for example `--recover 2026-01-15T14:30:00Z`. Check the timeline before selecting an instant. Recovery validates the kit, SQLite integrity, stream identity and decryption of deployment artifacts before installing the database. Existing data or key directories containing prior state are refused.

### After recovery

Sign in with the backed-up local administrator password. Review inventory and reconcile unfinished jobs against actual infrastructure. Active jobs are paused. Additional accounts are disabled, SSO and passkey registrations are cleared, and the notification webhook is disconnected. Reconfigure access after review. Restore offsite monitoring and check for operations that may have completed since the backup. Streaming and etcd schedules start disabled. Verify S3 settings, start a fresh stream, verify a restore and export a new kit. The old recovery kit remains paired with the original backup lineage.

Kubernetes and GitOps controllers continue running independently. Recovery does not roll clusters back. For an etcd incident follow the [separate cluster recovery procedure](ETCD-RECOVERY.md).

## Independent tools and verification

See the official [configuration reference](https://litestream.io/reference/config/) and [restore reference](https://litestream.io/reference/restore/). The database replica prefix appears on **Backups**. With separate bucket access, Litestream can recover SQLite to a fresh location using that prefix. Preserve the original protection keys for the application.

Run `Checks/backups.py` with the full path to a built Manager.dll. It requires the .NET runtime, Selenium, Chromium, ChromeDriver, OpenSSL and Moto with the server extra. It creates an isolated HTTPS service on loopback, exercises the rendered controls, restarts the manager, recovers into empty directories and verifies administrator sign-in. Optionally pass the full path to the matching Checks.dll as the second argument to verify scheduled and manual etcd uploads with synthetic snapshot data. No cloud credentials are required.
