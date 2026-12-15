"""Run against a fresh Checks --browser --accounts host only."""
import secrets
import sys
from pathlib import Path
from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait
from selenium.webdriver.support import expected_conditions as ec

root = Path(sys.argv[1]).resolve()
assert root.name.startswith("manager-check-") and (root / "setup-token").is_file()
base = "http://127.0.0.1:5097"
admin = secrets.token_hex(16)
member = secrets.token_hex(16)
options = webdriver.ChromeOptions()
options.binary_location = "/usr/bin/chromium"
for flag in ["--headless", "--no-sandbox", "--disable-dev-shm-usage", "--disable-background-networking",
             "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1"]:
    options.add_argument(flag)

with webdriver.Chrome(options=options, service=Service("/usr/bin/chromedriver")) as browser:
    def find(selector):
        return WebDriverWait(browser, 6).until(lambda b: b.find_element("css selector", selector))

    def enter(element, text):
        field = find("#" + element)
        field.clear()
        field.send_keys(text)

    def submit(form):
        old = find("body")
        find(f'form[action="{form}"] button[type=submit]').click()
        WebDriverWait(browser, 7).until(ec.staleness_of(old))

    def wait(text):
        WebDriverWait(browser, 10).until(lambda b: text in (b.execute_script("return document.body?.innerText") or ""))

    def status(path):
        return browser.execute_async_script("""
            const [path, done] = arguments;
            fetch(path, {redirect:'manual'}).then(r => done(r.status));
        """, path)

    try:
        browser.get(base + "/users")
        enter("token", (root / "setup-token").read_text().strip())
        enter("password", admin)
        enter("confirm", admin)
        submit("/session")
        browser.get(base + "/security")
        enter("issuer", "https://identity.example.invalid")
        enter("client", "test")
        enter("secret", "test")
        enter("subject", "admin-only")
        enter("sso-password", admin)
        submit("/security/sso")
        wait("settings saved")
        browser.get(base + "/users")
        find('a[href="/users?id=new"]').click()
        enter("username", "ReviewER")
        enter("member-password", member)
        enter("member-confirm", member)
        enter("member-subject", "approved")
        find("details summary").click()
        find('input[name=grant-1][value=DownloadKubeconfig]').click()
        enter("admin-password", admin)
        submit("/security/accounts")
        wait("Account saved")
        find(".user-heading a").click()
        assert "Local + SSO" in find(".user-list").text
        for width, theme in [(1440, "dark"), (320, "light")]:
            browser.set_window_size(width, 920)
            browser.execute_script("localStorage.setItem('talos.appearance', arguments[0])", theme)
            browser.refresh()
            for screen in ["directory", "editor"]:
                if screen == "editor":
                    find('.user-list a[aria-label="Edit reviewer"]').click()
                    assert find("#username").get_attribute("readonly")
                assert browser.execute_script("return document.body.scrollWidth <= innerWidth")
                if len(sys.argv) > 2:
                    browser.execute_script(Path(sys.argv[2]).read_text())
                    issues = browser.execute_async_script("""
                        const done = arguments[0];
                        axe.run({runOnly:{type:'tag', values:['wcag2a','wcag2aa','wcag21a','wcag21aa']}})
                            .then(r => done(r.violations.map(v => [v.id, v.nodes.map(n => n.target)])));
                    """)
                    assert not issues, (screen, theme, issues)
                browser.save_screenshot(str(root / (screen + "-" + theme + ".png")))
            edit_url = browser.current_url
            find('main .actions a[href="/users"]').click()
        find('input[name=q]').send_keys("VIEW")
        submit("/users")
        assert "reviewer" in find(".user-list").text
        find('option[value=disabled]').click()
        submit("/users")
        wait("No users match")
        find(".user-search a").click()
        assert "reviewer" in find(".user-list").text
        print("PASS directory, editor, cancel, search and status filter")
        browser.set_window_size(1280, 800)
        browser.get(base)
        submit("/logout")
        enter("login-user", "reviewer")
        enter("password", member)
        submit("/session")
        wait("cluster-1")
        assert "cluster-2" not in find("body").text
        assert not browser.find_elements("css selector", 'a[href="/users"]')
        assert "Retry deployment" not in find("body").text
        for path in ["/users", "/groups", "/backups", "/security", "/audit", "/updates", "/audit/export", "/diagnostics/1", "/logs", "/logs/support", "/sessions"]:
            assert status(path) == 403, path
        assert status("/template/1") == 404
        assert status("/download/1/kubeconfig") == 200
        assert status("/download/1/talosconfig") == 404
        assert status("/download/2/kubeconfig") == 404
        print("PASS member local login, assigned inventory, administrator-only routes and download scopes")
        submit("/logout")
        submit("/sso")
        wait("cluster-1")
        assert "cluster-2" not in find("body").text
        assert status("/users") == 403
        old_cookie = browser.get_cookie("TalosManager")
        browser.delete_all_cookies()
        browser.get(base)
        enter("password", admin)
        submit("/session")
        browser.get(base + "/audit")
        wait("Issued kubeconfig")
        find("input[name=actor]").send_keys("reviewer")
        submit("/audit")
        wait("Denied talosconfig")
        assert "Provisioned local administrator" not in find("body").text
        data = browser.execute_async_script("""
            const done = arguments[0];
            fetch('/audit/export?actor=reviewer&jobId=1').then(r => r.json()).then(done);
        """)
        assert {r["Action"] for r in data["Events"]} == {"Issued kubeconfig", "Denied talosconfig"}
        assert not any(value in str(data) for value in [admin, member, "kube-1", "talos-1"])
        for width, theme in [(1280, "dark"), (390, "light")]:
            browser.set_window_size(width, 800)
            browser.execute_script("localStorage.setItem('talos.appearance', arguments[0])", theme)
            browser.refresh()
            wait("Issued kubeconfig")
            assert browser.execute_script("return document.body.scrollWidth <= innerWidth")
            browser.save_screenshot(str(root / ("audit-" + theme + ".png")))
        print("PASS audit access, actor filter, scoped export and redaction")
        browser.get(edit_url)
        find("input[name=enabled]").click()
        enter("admin-password", admin)
        submit("/security/accounts")
        wait("Disabled")
        browser.delete_all_cookies()
        browser.add_cookie(old_cookie)
        browser.get(base)
        wait("Sign in")
        submit("/sso")
        wait("SSO failed")
        enter("login-user", "reviewer")
        enter("password", member)
        submit("/session")
        wait("Sign-in failed")
        print("PASS linked OIDC subject, permission update revocation and disabled-account denial")
    except Exception:
        print(browser.current_url, find("body").text[:650])
        raise
