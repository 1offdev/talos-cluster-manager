# Passkeys for administrators and members

1. Open [http://localhost:5080/](http://localhost:5080/) through the local port mapping. Use the same browser hostname and port each time. IP addresses such as `127.0.0.1` still support password sign-in but cannot serve as this app's passkey domain.
2. Complete the protected administrator setup or sign in with your local account. Open **My security**. SSO-only accounts manage authentication at the identity provider.
3. Enter a recognizable name such as “Work laptop” and your current local password. Select **Add passkey** and follow the browser prompt. A supported device must verify you with a PIN, biometric or equivalent.
4. Check that the key appears in the list, then sign out and select **Sign in with a passkey** to verify it. Register a second device for recovery if available. Keep your local password.

A current browser must support WebAuthn JSON conversion and discoverable credentials. An authenticator configured for presence alone cannot satisfy the user verification requirement. Registration and removal both require the local password, including when you signed in through a different provider.

## Hosting

The built-in local configuration pins the relying party to `localhost` and matches the request port to the server listener. Publish the same port on both sides of a local tunnel. Other websites on localhost share its cookie and credential boundary. Use a trusted machine, restrict the published port to loopback and avoid untrusted local services.

For TLS termination at a proxy, use the [reverse proxy settings](REVERSE-PROXY.md). For a dedicated DNS name with TLS directly on the manager, serve the app over HTTPS with a trusted certificate and configure the exact origin before startup. For example, set `TALOS_MANAGER_PASSKEY_ORIGIN=https://manager.example.org:8443`. Include a non-default port if used. This setting has no effect on TLS termination. The server must receive the matching HTTPS scheme and host. Forwarded headers from arbitrary proxies are not trusted. Keep the domain and its subdomains under trusted control. A hostname change requires registration on the new domain.

## Revocation and recovery

Open **My security**, expand **Remove** beside the chosen credential, enter your local password and select **Remove passkey**. This blocks future sign-ins with that credential and signs out your other sessions. Delete the credential separately from your passkey provider. To invalidate other sessions without removing a passkey, select **Sign out other sessions**. Restarting the manager invalidates every session and pending challenge.

An administrator can remove all passkeys belonging to a member under **Users**. Disabling that account or resetting its local password also removes the registrations. After recovery, sign in with the new password and enroll again. A member passkey authenticates only its owner. It grants no additional access to clusters or settings.

The manager keeps up to eight credentials per account. SQLite stores ASP.NET Core Data Protection ciphertext for credential metadata and public keys. A SHA-256 digest of each member credential ID indexes its owner. Private keys remain with your authenticator or passkey provider. Preserve the database and protection keys in separate protected backups. A manual database restore can reinstate revoked credentials. Review the list before allowing access. The [recovery command](BACKUPS.md) clears passkey registrations. Sign in with the backed-up administrator password and register your devices again.

ASP.NET Core Identity verifies WebAuthn challenges, origins, signatures, user verification and authenticator counters. Challenges expire after two minutes, are bound to the browser and current session and are consumed on verification. Restarting invalidates outstanding challenges. Retry an interrupted prompt from the beginning.

## Isolated browser check

Run `dotnet run --project Checks -- --browser` on a fresh test instance. It prints its temporary directory and listens on port 5099. In another shell with Chromium, chromedriver and Python Selenium installed, run `python Checks/passkeys.py /tmp/manager-check-XXXXXX` using the printed directory. Stop the test instance afterward. The test uses Chromium's virtual CTAP2 authenticator. Physical security keys and vendor synchronization require separate checks.

For password-manager compatibility, run the Chromium check on a fresh instance with `--extension` after the temporary directory. It wraps a virtual authenticator with an incomplete JSON converter. The app encodes the original WebAuthn response buffers directly. Identity still validates the credential. The test also verifies rejection of an altered origin. A passkey saved by a provider during a failed registration may exist only in that provider. Confirm registration on your security page before relying on it.

For member enrollment and session revocation, run `dotnet run --project Checks -- --browser --access` and pass the temporary directory to `python Checks/access.py`. The isolated host listens on port 5087. This check adjusts expiry in its disposable database to verify a live dashboard loses access. Stop the host afterward.

For WebKit, start a fresh test instance and run `xvfb-run -a python3 Checks/passkey_webkit.py /tmp/manager-check-XXXXXX` with WebKitGTK WebDriver and Selenium. This checks the registration request up to the authenticator prompt. The app keeps the default no-referrer policy and overrides it only on same-origin passkey requests. This allows WebKit to send the exact origin required by the server. Missing, null and mismatched origins are rejected.

See [Microsoft's ASP.NET Core Identity passkey guidance](https://learn.microsoft.com/aspnet/core/security/authentication/passkeys/?view=aspnetcore-11.0).
