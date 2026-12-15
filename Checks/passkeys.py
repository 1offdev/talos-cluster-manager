"""Only run against the isolated Checks --browser instance and its fresh temporary home."""
from pathlib import Path
import secrets
import sqlite3
import sys

from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait

root = Path(sys.argv[1]).resolve()
assert root.name.startswith("manager-check-") and (root / "setup-token").is_file()
base = "http://localhost:5099"
password = secrets.token_hex(20)
label = "Virtual authenticator"
options = webdriver.ChromeOptions()
options.binary_location = "/usr/bin/chromium"
for arg in ["--headless", "--no-sandbox", "--disable-dev-shm-usage", "--disable-background-networking",
            "--disable-component-update", "--disable-sync", "--window-size=1200,940",
            "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1"]:
    options.add_argument(arg)

with webdriver.Chrome(options=options, service=Service("/usr/bin/chromedriver")) as driver:
    driver.execute_cdp_cmd("WebAuthn.enable", {})
    auth = driver.execute_cdp_cmd("WebAuthn.addVirtualAuthenticator", {"options": {
        "protocol": "ctap2", "transport": "internal", "hasResidentKey": True,
        "hasUserVerification": True, "isUserVerified": True, "automaticPresenceSimulation": True
    }})

    def element(selector):
        return WebDriverWait(driver, 10).until(lambda d: d.find_element("css selector", selector))

    def wait(text):
        WebDriverWait(driver, 10).until(lambda d: text in (d.execute_script("return document.body?.innerText") or ""))

    def logout():
        driver.get(base + "/")
        element('form[action="/logout"] button').click()
        wait("Sign in")

    def devices():
        return driver.execute_cdp_cmd("WebAuthn.getCredentials", auth)["credentials"]

    def extension_credential(method):
        # Model a provider wrapper with valid WebAuthn bytes but incomplete JSON.
        driver.execute_script("""
            const method = arguments[0];
            const run = navigator.credentials[method].bind(navigator.credentials);
            navigator.credentials[method] = async options => {
                const key = await run(options);
                return {
                    rawId: key.rawId, type: key.type, response: key.response,
                    toJSON() {
                        const json = key.toJSON();
                        delete json.clientExtensionResults;
                        return json;
                    }
                };
            };
        """, method)

    def rejected_assertion(mode):
        return driver.execute_async_script("""
            const [mode, finish] = arguments;
            const csrf = document.querySelector('input[name=__RequestVerificationToken]').value;
            async function post(part, credential) {
                return fetch('/passkeys/login/' + part, {method:'POST', body:new URLSearchParams({
                    __RequestVerificationToken: csrf, credential
                })});
            }
            (async () => {
                const options = await (await post('options', '')).json();
                const publicKey = PublicKeyCredential.parseRequestOptionsFromJSON(options);
                const key = await navigator.credentials.get({ publicKey });
                if (mode === 'consumed') {
                    const invalid = await post('verify', '{}');
                    if (invalid.status !== 400 || invalid.headers.get('Passkey-Error') !== 'credential') return finish(false);
                }
                if (mode === 'replaced' && (await post('options', '')).status !== 200) return finish(false);
                const response = await post('verify', JSON.stringify(key.toJSON()));
                finish(response.status === 400 && response.headers.get('Passkey-Error') ===
                    (mode === 'consumed' ? 'challenge' : 'credential'));
            })().catch(() => finish(false));
        """, mode)

    try:
        driver.get("http://127.0.0.1:5099/login")
        assert driver.execute_async_script("""
            const done = arguments[0];
            const csrf = document.querySelector('input[name=__RequestVerificationToken]').value;
            fetch('/passkeys/login/options', {
                method:'POST',
                body:new URLSearchParams({__RequestVerificationToken: csrf})
            }).then(response => done(response.status));
        """) == 400
        print("PASS untrusted passkey origin denied even with valid CSRF token", flush=True)
        driver.get(base + "/login")
        element("#token").send_keys((root / "setup-token").read_text().strip())
        element("#password").send_keys(password)
        element("#confirm").send_keys(password)
        element('form[action="/session"] button[type=submit]').click()
        wait("Connect to vCenter")
        if element("#menu-toggle").is_displayed():
            element("#menu-toggle").click()
        element('#navigation a[href="/my-security"]').click()
        wait("No passkeys registered")
        assert driver.execute_async_script("""
            const done = arguments[0];
            fetch('/passkeys/register/options', {method: 'POST', body: new URLSearchParams({label:'x'})})
                .then(r => done([r.status, r.headers.get('Passkey-Error')]));
        """) == [400, "csrf"]
        element("#passkey-name").send_keys(label)
        element("#passkey-password").send_keys("wrong local password")
        element("#passkey-register").click()
        wait("Verify your local administrator password")
        assert not devices()
        if "--extension" in sys.argv:
            extension_credential("create")
            # Demonstrate Identity rejects the incomplete provider JSON, then
            # exercise the real UI with a fresh challenge and the same wrapper.
            assert driver.execute_async_script("""
                const [password, done] = arguments;
                const csrf = document.querySelector('input[name=__RequestVerificationToken]').value;
                const post = (part, fields) => fetch('/passkeys/register/' + part, {
                    method:'POST', body:new URLSearchParams({__RequestVerificationToken:csrf, ...fields})
                });
                (async () => {
                    const options = await (await post('options', {password, label:'pk'})).json();
                    const publicKey = PublicKeyCredential.parseCreationOptionsFromJSON(options);
                    const key = await navigator.credentials.create({publicKey});
                    const r = await post('verify', {credential:JSON.stringify(key.toJSON())});
                    done(r.status === 409 && (await r.text()).includes('invalid credential format'));
                })().catch(() => done(false));
            """, password)
            driver.execute_cdp_cmd("WebAuthn.clearCredentials", auth)
            print("PASS incomplete provider JSON reproduced and safely diagnosed", flush=True)
            assert driver.execute_async_script("""
                const [password, done] = arguments;
                const csrf = document.querySelector('input[name=__RequestVerificationToken]').value;
                const post = (part, fields) => fetch('/passkeys/register/' + part, {
                    method:'POST', body:new URLSearchParams({__RequestVerificationToken:csrf, ...fields})
                });
                (async () => {
                    const options = await (await post('options', {password, label:'pk'})).json();
                    const publicKey = PublicKeyCredential.parseCreationOptionsFromJSON(options);
                    const key = await navigator.credentials.create({publicKey});
                    const data = JSON.parse(new TextDecoder().decode(key.response.clientDataJSON));
                    data.origin = 'https://wrong.example.org';
                    const json = key.toJSON();
                    json.clientExtensionResults = {};
                    json.response.clientDataJSON = btoa(JSON.stringify(data)).replaceAll('+','-')
                        .replaceAll('/','_').replace(/=+$/, '');
                    const r = await post('verify', {credential:JSON.stringify(json)});
                    const message = await r.text();
                    done(r.status === 409 && message.includes('different site origin') && !message.includes(data.origin));
                })().catch(() => done(false));
            """, password)
            driver.execute_cdp_cmd("WebAuthn.clearCredentials", auth)
            print("PASS altered credential origin rejected without disclosing client data", flush=True)
        element("#passkey-password").send_keys(password)
        element("#passkey-register").click()
        wait("Remove " + label)
        assert len(devices()) == 1 and devices()[0]["rpId"] == "localhost"
        with sqlite3.connect(root / "manager.db") as db:
            row = db.execute("SELECT SealedKeys FROM ManagerPasskeys").fetchone()
            assert row[0] and label not in row[0]
        print("PASS passkey reauthentication, CSRF, real WebAuthn registration and sealed credential", flush=True)

        logout()
        assert rejected_assertion("consumed"), "Malformed verification must consume the challenge"
        assert rejected_assertion("replaced"), "Identity must reject a signature for a different challenge"
        if "--extension" in sys.argv:
            extension_credential("get")
        driver.set_window_size(390, 844)
        element("#passkey-login").click()
        wait("Connect to vCenter")
        if element("#menu-toggle").is_displayed():
            element("#menu-toggle").click()
        element('#navigation a[href="/my-security"]').click()
        wait("Remove " + label)
        assert driver.execute_script("return document.documentElement.scrollWidth <= innerWidth")
        assert devices()[0]["signCount"] >= 3
        print("PASS single-use challenge and verified passkey login", flush=True)

        element('details:has(form[data-passkey="remove"]) summary').click()
        remove = 'form[data-passkey="remove"] '
        # The baseline covers incorrect removal passwords. Keep the extra
        # provider probes within the production eight-attempt limit.
        if "--extension" not in sys.argv:
            element(remove + "input[type=password]").send_keys("wrong local password")
            element(remove + "button").click()
            wait("Verify your local administrator password")
        element(remove + "input[type=password]").send_keys(password)
        element(remove + "button").click()
        wait("No passkeys registered")
        logout()
        assert not driver.find_elements("id", "passkey-login")
        assert rejected_assertion("removed"), "Removed credential must not grant a session"
        element("#password").send_keys(password)
        element('form[action="/session"] button[type=submit]').click()
        wait("Connect to vCenter")
        print("PASS removal, rejection of removed credential and password fallback", flush=True)
    except Exception:
        print(driver.current_url, driver.execute_script("return document.body?.innerText")[:750])
        raise
