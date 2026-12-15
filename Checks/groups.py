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
        browser.get(base + "/groups")
        enter("group-name", "operators")
        find('input[name="member"]').click()
        enter("group-mapping", "example-operators")
        enter("admin-password", admin)
        submit("/security/groups")
        wait("Use only one membership source")
        enter("group-name", "operators")
        find('input[name="member"]').click()
        find("details summary").click()
        find('input[name=grant-1][value=DownloadTalosconfig]').click()
        enter("admin-password", admin)
        submit("/security/groups")
        wait("Group saved.")
        local_group = browser.current_url
        browser.get(base + "/users")
        assert "operators" in find(".user-list").text
        browser.get(base + "/groups")
        enter("group-name", "linked")
        enter("group-mapping", "example-readers")
        browser.find_elements("css selector", "details summary")[1].click()
        find('input[name=grant-2][value=DownloadKubeconfig]').click()
        enter("admin-password", admin)
        submit("/security/groups")
        wait("Group saved.")
        linked_group = browser.current_url
        for width, theme in [(1200, "dark"), (390, "light")]:
            browser.set_window_size(width, 870)
            browser.execute_script("localStorage.setItem('talos.appearance', arguments[0])", theme)
            browser.refresh()
            wait("Group saved.")
            assert browser.execute_script("return document.body.scrollWidth <= innerWidth")
            browser.save_screenshot(str(root / ("groups-" + theme + ".png")))
        browser.set_window_size(1250, 900)
        browser.get(base)
        owner_cookie = browser.get_cookie("TalosManager")
        browser.delete_all_cookies()
        browser.get(base)
        enter("login-user", "reviewer")
        enter("password", member)
        submit("/session")
        wait("cluster-1")
        assert status("/groups") == 403
        assert status("/download/1/kubeconfig") == status("/download/1/talosconfig") == 200
        assert status("/download/2/kubeconfig") == 404
        wait("talosconfig")
        print("PASS direct and local group access combined, signed group unavailable to password sessions", flush=True)
        submit("/logout")
        submit("/sso")
        wait("cluster-2")
        assert status("/download/2/kubeconfig") == 200
        assert status("/download/2/talosconfig") == 404
        assert status("/groups") == 403
        sso_cookie = browser.get_cookie("TalosManager")
        browser.delete_all_cookies()
        browser.add_cookie(owner_cookie)
        browser.get(base + "/audit?category=Session")
        wait("Mapped groups · linked")
        assert "example-readers" not in find("body").text
        browser.get(local_group)
        find("#group-enabled").click()
        enter("admin-password", admin)
        submit("/security/groups")
        wait("Group saved.")
        assert not find("#group-enabled").is_selected()
        browser.get(linked_group)
        enter("group-mapping", "EXAMPLE-readers")
        enter("admin-password", admin)
        submit("/security/groups")
        wait("Group saved.")
        browser.get(base + "/audit?category=Access")
        wait("Group operators")
        wait("Group linked")
        assert "example-readers" not in find("body").text
        browser.delete_all_cookies()
        browser.add_cookie(sso_cookie)
        browser.get(base)
        wait("cluster-1")
        assert status("/download/1/kubeconfig") == 200
        assert status("/download/1/talosconfig") == status("/download/2/kubeconfig") == 404
        submit("/logout")
        submit("/sso")
        wait("cluster-1")
        assert status("/download/2/kubeconfig") == 404
        print("PASS signed ID token mapping, stale grant rejection, group disable, case sensitivity and audit")
    except Exception:
        print(browser.current_url, find("body").text[:600])
        raise
