# macOS key storage

A fresh macOS installation stores each ASP.NET Core Data Protection key as a generic password under **Talos Cluster Manager Data Protection** in the user's Keychain. Allow the expected manager process access when prompted. Use the same macOS user and login Keychain after restart. A different executable or SDK may trigger another prompt.

ASP.NET Core manages encryption, rotation and revocation. Its [XML repository](https://learn.microsoft.com/aspnet/core/security/data-protection/extensibility/key-management?view=aspnetcore-11.0#ixmlrepository) stores the complete key XML in Keychain via Security.framework. The key directory holds XML references with random account identifiers and SHA-256 checksums plus revocation records. The framework can warn about the absence of a separate XML encryptor. Keychain protection occurs in the repository. Linux retains the existing private file store.

## Existing installations

Leave `TALOS_MANAGER_KEYCHAIN` unset for automatic selection. Existing file-based installations continue to use their original storage, including new keys created by rotation. For isolated tests only, set `TALOS_MANAGER_KEYCHAIN=off` and use temporary empty data and key directories. A protected ring rejects this setting.

To migrate a file-based installation on macOS, follow these steps.

1. Stop all writers. Confirm the data and key directories are dedicated to this installation. Back up the entire data directory and key directory to secure, encrypted storage. The defaults are `~/.local/share/talos-manager` and `~/.config/talos-manager/keys`. Keep the backup private because it contains the original keys.
2. Unlock the login Keychain. From the repository root, run the manager once with the same directories and a one-time migration flag.

   ```sh
   TALOS_MANAGER_KEYCHAIN=migrate dotnet run --project Manager --urls http://127.0.0.1:5080
   ```

3. Verify access to existing encrypted data, stop the manager, then restart normally without the flag. Keep the database, XML references and corresponding Keychain entries recoverable together. Protect backups separately. A copy of the key directory alone cannot recover a migrated installation.

Migration writes new Keychain items, verifies all of them by reading them back, then atomically replaces each original XML key file with its reference. The original key IDs and contents are retained. A failure before replacement leaves the original files intact. An interruption can leave unused Keychain items or a mixed directory. Resume a mixed directory with the same migration command. Existing references are checked before any further replacements. No Keychain items are updated or deleted by the manager.

If startup reports missing, corrupt or inaccessible entries, unlock or restore the matching login Keychain and restore any missing references. Do not delete keys or reset the directory. For rollback, stop the manager and restore the **matching pre-migration data and key directory backups together** before starting without the flag. This restores state as of the backup and can lose later local changes. Reconcile infrastructure separately before resuming jobs.

The Linux checks use the real ASP.NET Data Protection provider and an isolated in-memory Keychain adapter. The native macOS calls, prompts and backup restoration still require validation on a Mac.
