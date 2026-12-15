"""Check WebKit registration up to the native authenticator prompt on a fresh Checks host."""
from pathlib import Path
import secrets
import sys
from selenium import webdriver
from selenium.webdriver.support.ui import WebDriverWait

root = Path(sys.argv[1]).resolve()
assert root.name.startswith("manager-check-") and (root / "setup-token").is_file()
password = secrets.token_hex(20)
base = "http://localhost:5099"

with webdriver.WebKitGTK() as browser:
    browser.set_window_size(1280, 1450)
    def field(selector):
        return browser.find_element("css selector", selector)

    browser.get(base + "/login")
    field("#token").send_keys((root / "setup-token").read_text().strip())
    field("#password").send_keys(password)
    field("#confirm").send_keys(password)
    field('form[action="/session"] button[type=submit]').click()
    WebDriverWait(browser, 10).until(lambda d: d.current_url == base + "/")
    browser.get(base + "/my-security")
    # Confirm WebKit reproduces the original null Origin and the server still rejects it.
    assert browser.execute_async_script("""
        const done = arguments[0];
        fetch('/passkeys/register/options', {
            method: 'POST', mode: 'same-origin', referrerPolicy: 'no-referrer',
            body: new URLSearchParams(new FormData(document.querySelector('form[data-passkey=register]')))
        }).then(response => done([response.status, response.headers.get('Passkey-Error')]));
    """) == [400, "origin"]
    # Linux WebKitGTK can lack WebAuthn. Exercise the shipped module and stop
    # at the first public-key conversion without creating a device credential.
    assert browser.execute_async_script("""
        const done = arguments[0];
        const original = document.querySelector('form[data-passkey=register]');
        original.replaceWith(original.cloneNode(true));
        window.optionsReady = false;
        class TestCredential {
            static parseCreationOptionsFromJSON(options) {
                window.optionsReady = !!options.challenge && options.rp.id === 'localhost';
                throw new Error('Reached authenticator');
            }
            static parseRequestOptionsFromJSON() {}
            toJSON() {}
        }
        Object.defineProperty(window, 'PublicKeyCredential', {value: TestCredential});
        Object.defineProperty(navigator, 'credentials', {value: {create() { throw new Error('Unexpected creation'); }}});
        const src = document.querySelector('script[src*="passkeys."]').src;
        import(src + '?webkit-test').then(() => done(true), () => done(false));
    """)
    field("#passkey-name").send_keys("pk")
    field("#passkey-password").send_keys(password)
    field("#passkey-register").click()
    WebDriverWait(browser, 10).until(lambda d: field("#passkey-register").is_enabled())
    assert browser.execute_script("return window.optionsReady"), field('form[data-passkey] [role=status]').text
    print("PASS WebKit received verified creation options")
