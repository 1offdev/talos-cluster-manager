"""Run only against the isolated Checks --browser --oidc fixture."""
from pathlib import Path
import sys, secrets, sqlite3, re
from sso_provider import provider
from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait

options = webdriver.ChromeOptions()
for arg in ['--headless','--no-sandbox','--disable-background-networking','--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1']:
    options.add_argument(arg)
options.binary_location='/usr/bin/chromium'
base='http://127.0.0.1:5098'
root=Path(sys.argv[1])
assert root.name.startswith("manager-check-") and (root / "setup-token").is_file()
password=secrets.token_hex(16)
with webdriver.Chrome(options=options,service=Service('/usr/bin/chromedriver')) as browser:
    def field(key):
        return WebDriverWait(browser,6).until(lambda b:b.find_element('id',key))
    def click(label):
        old = browser.find_element("tag name","body")
        WebDriverWait(browser,8).until(lambda b:b.find_element('xpath',f'//button[normalize-space(.)="{label}"]')).click()
        from selenium.webdriver.support import expected_conditions as ec
        WebDriverWait(browser,10).until(ec.staleness_of(old))
    def enter(key,value):
        e=field(key)
        e.clear()
        e.send_keys(value)
    browser.get(base+'/security')
    enter('token',(root/'setup-token').read_text().strip())
    enter('password',password)
    enter('confirm',password)
    click('Create administrator')
    browser.get(base+'/security')
    with provider(root, par="--par" in sys.argv) as (url, ca, observed):
        if "--challenge" in sys.argv:
            # Run separately in a fresh fixture to respect normal sign-in rate limits.
            for trust in [False, True]:
                browser.get(base + '/security')
                enter('issuer', url)
                enter('client', 'test')
                enter('secret', 'sensitive-test-client-secret')
                enter('sso-password', password)
                if trust:
                    browser.execute_script("arguments[0].value = arguments[1]", field('sso-ca'), ca)
                click('Update SSO' if trust else 'Enable SSO')
                assert 'settings saved' in browser.find_element('tag name','body').text
                if trust:
                    assert field('sso-ca').get_attribute('value').strip() == ca.strip()
                click('Sign out')
                if not trust:
                    click('Sign in with SSO')
                    ref = browser.find_element("css selector", "[role=alert] code").text
                    logs = (root / 'logs' / 'manager.jsonl').read_text()
                    assert 'Challenge failed. TLS certificate chain' in logs and ref in logs, logs
                    assert 'sensitive-test-client-secret' not in logs and url not in logs
                    enter('password', password)
                    click('Sign in')
                elif "--par" in sys.argv:
                    click('Sign in with SSO')
                    ref = browser.find_element("css selector", "[role=alert] code").text
                    logs = (root / 'logs' / 'manager.jsonl').read_text()
                    assert observed.count("par") == 1 and ref in logs
                    assert "Pushed authorization request (PAR) HTTP 401. invalid_request. Check client authentication first" in logs
                    assert all(value not in logs for value in [url, "private-detail", "sensitive-test-client-secret"])
                    assert "invalid_request" not in browser.find_element("tag name", "body").text
                    print("PASS PAR rejection, client authentication, PKCE, redaction and login reference")
                else:
                    # Stop at redirect. The browser should never need to trust this test CA.
                    assert browser.execute_async_script("""
                        const done = arguments[0];
                        fetch('/sso', {method:'POST', body:new FormData(document.querySelector('form[action="/sso"]')),
                                       redirect:'manual'}).then(r => done(r.type));
                    """) == 'opaqueredirect'
                    logs = (root / 'logs' / 'manager.jsonl').read_text()
                    assert logs.count("Challenge failed") == 1
            assert "/keys" in observed and "credential" not in observed
            print("PASS real OIDC challenge, TLS reference, encrypted custom CA and discovery retry")
            sys.exit(0)
        enter('secret', 'sensitive-test-client-secret')
        enter('sso-password', password)
        def test(issuer, pem, expected):
            enter('issuer', issuer)
            browser.execute_script("arguments[0].value = arguments[1]", field('sso-ca'), pem)
            button = field('sso-test')
            button.click()
            WebDriverWait(browser, 22).until(lambda b:button.is_enabled())
            outcome = field('sso-result').text
            assert expected in outcome, outcome
            assert re.search(r"/logs\?ref=[0-9a-f]{16}$", field('sso-log').get_attribute('href'))
            assert field('secret').get_attribute('value') == 'sensitive-test-client-secret'

        test(url, "", "chain")
        test(url, ca + "\n-----BEGIN PRIVATE KEY-----", "public CA")
        test(url.replace("127.0.0.1", "localhost"), ca, "hostname")
        test(url + "/wrong", ca, "advertised issuer differs")
        test(url + "/redirect", ca, "redirected")
        test(url + "/delay", ca, "timed out")
        test(url, ca, "advertises PAR" if "--par" in sys.argv else "signing keys verified")
        with sqlite3.connect(root/'manager.db') as db:
            assert db.execute("SELECT count(*) FROM Sso").fetchone()[0] == 0
        assert browser.execute_async_script("""
            const done = arguments[0];
            fetch('/security/sso/test', { method: 'POST', body: new URLSearchParams({issuer:'https://example.invalid'}) })
                .then(response => done(response.status))
        """) == 400
        assert "/keys" in observed and "credential" not in observed and "/unexpected" not in observed
        print("PASS trusted CA, default rejection, malformed PEM, hostname, issuer, redirects, timeout, signing keys, CSRF and unsaved test")
    for subject in ['Approved','approved']:
        browser.get(base+'/security')
        enter('issuer','https://identity.example.invalid')
        enter('client','test')
        enter('secret','test')
        enter('subject',subject)
        enter('sso-password',password)
        click('Enable SSO' if subject=='Approved' else 'Update SSO')
        assert 'settings saved' in browser.find_element('tag name','body').text
        with sqlite3.connect(root/'manager.db') as db:
            assert 'identity.example.invalid' not in db.execute('SELECT Protected FROM Sso').fetchone()[0]
        browser.get(base)
        click('Sign out')
        click('Sign in with SSO')
        if subject=='Approved':
            WebDriverWait(browser,6).until(lambda b: 'SSO failed' in b.execute_script('return document.body?.innerText || ``'))
            ref = browser.find_element("css selector", "[role=alert] code").text
            assert re.fullmatch(r"[0-9a-f]{16}", ref)
            logs = (root / "logs" / "manager.jsonl").read_text()
            assert ref in logs and "No enabled account matched" in logs
            assert all(x not in logs for x in (password, 'sensitive-test-client-secret', 'identity.example.invalid', ca, 'client_secret'))
            enter('password',password)
            click('Sign in')
        field('vc-password')
    browser.get(base+'/security')
    enter('sso-password',password)
    click('Disable SSO')
    browser.get(base)
    field('password')
    assert 'Sign in with SSO' not in browser.find_element('tag name','body').text
    print('PASS OAuth/OIDC code, PKCE, encrypted settings, exact subject, sign-in and revocation')
