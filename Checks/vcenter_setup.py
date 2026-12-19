"""Isolated published manager and loopback vcsim only. Never accept a live vCenter URL."""
import json
import os
import secrets
import sqlite3
import sys
from pathlib import Path
from selenium import webdriver
from selenium.webdriver.support.ui import WebDriverWait, Select
from selenium.webdriver.common.keys import Keys

base = "http://127.0.0.1:" + str(int(sys.argv[1]))
endpoint = "https://127.0.0.1:" + str(int(sys.argv[2])) + "/"
root = Path(sys.argv[3])
assert (root / "data/setup-token").exists() and (root / "vcsim").is_file()
options = webdriver.ChromeOptions()
options.binary_location = "/usr/bin/chromium"
for arg in ["--headless", "--no-sandbox", "--window-size=1360,1050", "--disable-dev-shm-usage"]:
    options.add_argument(arg)
with webdriver.Chrome(options=options, service=webdriver.ChromeService("/usr/bin/chromedriver")) as driver:
    def find(css):
        return WebDriverWait(driver, 10).until(lambda b: b.find_element("css selector", css))

    def wait(condition):
        try:
            WebDriverWait(driver, 60).until(lambda b: condition() or b.find_elements("css selector", "#setup-status.error"))
            assert condition()
        except Exception:
            print(driver.execute_script("return document.body.innerText")[-1100:], driver.get_log("browser")[-2:])
            raise

    def step(text):
        find("#vc-setup button[type=submit]").click()
        wait(lambda: text in driver.execute_script("return document.body.innerText") and find("#setup-back").is_enabled())

    def pick(key, substring):
        field = Select(find("#setup-" + key))
        option = next(o for o in field.options if substring in o.text)
        field.select_by_visible_text(option.text)
        wait(lambda: find("#setup-back").is_enabled())

    driver.get(base)
    password = secrets.token_hex(16)
    find("#token").send_keys((root / "data/setup-token").read_text().strip())
    find("#password").send_keys(password)
    find("#confirm").send_keys(password)
    find("form[action='/session'] button[type=submit]").click()
    legacy = os.getenv("CHECK_CLEANUP") == "legacy"
    folder_label = "/vm ·" if legacy else "/vm/F0"
    pool_label = "Resources ·" if legacy else "RP1"
    find("#url")
    assert not driver.find_elements("css selector", "a[href='/vcenter-setup?mode=cleanup']")
    def scripts(cleanup=False, export=False):
        submit = find("#vc-setup button[type=submit]")
        summary = find("#tab-summary")
        assert summary.get_attribute("aria-selected") == "true"
        assert submit.is_displayed() != export
        summary.send_keys(Keys.ARROW_RIGHT)
        for tab, extension in [("govc", "sh"), ("powercli", "ps1")]:
            selected = find("#tab-" + tab)
            assert selected.get_attribute("aria-selected") == "true"
            assert not submit.is_displayed() and not find("#setup-confirm").is_displayed()
            filename = "tcm-" + ("cleanup" if cleanup else "prepare") + "." + extension
            script = find("#setup-script").get_property("textContent")
            assert endpoint.rstrip("/") in script and "TCM-Compute" in script
            assert "temporary-fixture" not in script and "BEGIN CERTIFICATE" not in script
            assert filename in find("#setup-check code").text
            link = find("#download-script")
            assert link.get_attribute("download") == filename
            assert link.get_attribute("href").startswith("blob:" + base + "/")
            if export:
                assert driver.execute_async_script("""
                    const done = arguments[1];
                    fetch(arguments[0].href).then(response => response.text()).then(done);
                """, link) == script
                find("#panel-script button[aria-label='Copy script']").click()
                wait(lambda: "copied" in find("#panel-script [role=status]").text)
                for width, theme in [(390, "dark"), (1360, "light")]:
                    driver.set_window_size(width, 980)
                    Select(find("#appearance")).select_by_value(theme)
                    driver.execute_script("arguments[0].scrollIntoView({block:'start'})", selected)
                    assert driver.execute_script("return document.documentElement.scrollWidth <= window.innerWidth")
                    if "--inspect" in sys.argv:
                        driver.save_screenshot(f"/tmp/vc-export-{tab}-{width}.png")
            selected.send_keys(Keys.ARROW_RIGHT)
        assert summary.get_attribute("aria-selected") == "true"
        assert find("#setup-script").get_property("textContent") == ""
        assert submit.is_displayed() != export

    def prepare(cleanup=False, mode="prepare", username="temporary-fixture", credential="temporary-fixture-password"):
        find("a[href='/vcenter-setup?mode=cleanup']" if cleanup else "a[href='/vcenter-setup']").click()
        if mode != "prepare":
            Select(find("#setup-mode")).select_by_value(mode)
            assert find("#setup-temp").get_property("value") == ""
        find("#setup-endpoint").send_keys(endpoint)
        find("#setup-operator").send_keys(username)
        find("#setup-temp").send_keys(credential)
        driver.execute_script("arguments[0].value=arguments[1]", find("#setup-ca"), (root / "root.pem").read_text())
        assert driver.execute_async_script("""
            fetch('/vcenter-setup/run',{method:'POST',body:new URLSearchParams({step:'template'})})
                .then(r => arguments[0](r.status))
        """) == 400
        step("Parent VM folder")
        if cleanup:
            if legacy:
                pick("datacenter", "DC1")
                wait(lambda: pool_label in Select(find("#setup-pool")).first_selected_option.text)
                pick("network", "DistributedVirtualPortgroup:")
            assert "Placement suggested" in find("#setup-suggested").text
            for key, expected in [("datacenter", "DC1"), ("compute", "ClusterComputeResource:"), ("folder", folder_label),
                                  ("pool", pool_label), ("network", "DistributedVirtualPortgroup:")]:
                assert expected in Select(find("#setup-" + key)).first_selected_option.text
            if "--inspect" in sys.argv:
                driver.save_screenshot("/tmp/vc-parents.png")
            step("Original environment layout")
            return
        pick("datacenter", "DC1")
        pick("compute", "ClusterComputeResource:")
        pick("folder", folder_label)
        pick("pool", pool_label)
        pick("network", "DistributedVirtualPortgroup:")
        step("Environment template")
        if mode != "prepare":
            assert not find("#setup-handoff").is_displayed()
            return
        for width in [390, 1360]:
            driver.set_window_size(width, 1050)
            assert driver.execute_script("""
                const rect = selector => document.querySelector(selector).getBoundingClientRect();
                const label = rect('label[for=setup-handoff]'), select = rect('#setup-handoff');
                return rect('#setup-current').bottom <= label.top && label.bottom <= select.top &&
                    select.bottom <= rect('#setup-effect').top && document.documentElement.scrollWidth <= window.innerWidth;
            """)
        return Select(find("#setup-handoff"))

    def apply(account):
        step("Review vCenter changes")
        scripts()
        find("#setup-review summary").click()
        pool = next(row for row in find("#setup-review details").text.splitlines() if "TCM-Compute" in row)
        assert all(key in pool for key in ["Resource.AssignVMToPool", "VApp.Import", "VirtualMachine.Config.AddNewDisk", "VirtualMachine.Config.AdvancedConfig"])
        find("#setup-review summary").click()
        principal = find("#setup-principal").text
        name, _, domain = principal.partition("@")
        assert name == account and domain
        driver.set_window_size(390, 840)
        assert driver.execute_script("return document.documentElement.scrollWidth <= window.innerWidth")
        if "--inspect" in sys.argv:
            driver.save_screenshot("/tmp/vc-review.png")
        driver.set_window_size(1360, 1050)
        secret = "Fixt!1<&" + secrets.token_hex(12)
        for key in ["service", "repeat"]:
            find("#setup-" + key).send_keys(secret)
        find("#setup-confirm").send_keys(find("#setup-principal").text)
        step("Service account verified")
        for key in ["temp", "operator", "service", "repeat"]:
            assert find("#setup-" + key).get_property("value") == ""
        return principal, secret

    if os.getenv("CHECK_EXPORT") == "1":
        prepare(mode="export")
        find("#setup-domain").send_keys("sso.example.invalid")
        step("Review vCenter changes")
        assert "Create or verify" in find("#setup-review").get_property("textContent")
        assert not find("#setup-service").is_displayed()
        scripts(export=True)
        find("#setup-back").click()
        assert not find("#download-script").get_attribute("href")
        with sqlite3.connect(root / "data/manager.db") as db:
            assert db.execute("SELECT Credentials FROM Admins").fetchone()[0] is None
            assert db.execute("SELECT count(*) FROM EnvironmentProfiles").fetchone()[0] == 0
        print("PASS read-only workflow, keyboard tabs, govc and PowerCLI previews, clipboard, exact download contents, mobile and desktop")
        sys.exit(0)

    handoff = prepare()
    assert handoff.first_selected_option.get_attribute("value") == "create"
    env = find("#setup-env")
    env.clear()
    env.send_keys("Lab, Test")
    find("#setup-template").click()
    wait(lambda: "Default layout saved" in find("#setup-status").text)
    if "--inspect" in sys.argv:
        driver.save_screenshot("/tmp/vc-layout.png")
    principal, secret = apply("svc-talos-manager")
    with sqlite3.connect(root/"data/manager.db") as db:
        assert db.execute("SELECT Name FROM EnvironmentProfiles ORDER BY Name").fetchall() == [("Lab",), ("Test",)]
        assert db.execute("SELECT Credentials FROM Admins").fetchone()[0]
        assert db.execute("SELECT count(*) FROM AuditEvents WHERE Action LIKE 'vCenter setup%'").fetchone()[0] > 5
    for path in [root/"manager.log", *(root/"data").rglob("*")]:
        if path.is_file():
            assert all(value not in path.read_bytes() for value in [secret.encode(), b"temporary-fixture"])
    driver.get(base + "/?view=Connection")
    assert find("#username").get_property("value") == principal
    assert find("#vc-password").get_property("value") == ""
    print("PASS admin setup, CSRF, layout, placement, mobile review, service-only connection, encrypted credentials and profiles")
    with sqlite3.connect(root/"data/manager.db") as db:
        snapshot = db.execute("SELECT * FROM EnvironmentProfiles ORDER BY Name").fetchall()
    if os.getenv("CHECK_VERIFY") == "1":
        prepare(mode="verify", username=principal, credential=secret)
        assert find("#setup-account").get_property("readOnly")
        step("Required access verified")
        assert find("#setup-temp").get_property("value") == ""
        with sqlite3.connect(root / "data/manager.db") as db:
            assert db.execute("SELECT * FROM EnvironmentProfiles ORDER BY Name").fetchall() == snapshot
        print("PASS independent service account verification")
        sys.exit(0)
    if os.getenv("CHECK_CLEANUP") == "1" or legacy:
        if legacy:
            # Reproduce an older setup without saved profiles or creation records in the disposable fixture.
            with sqlite3.connect(root/"data/manager.db") as db:
                db.execute("DELETE FROM EnvironmentProfiles")
                db.execute("DELETE FROM SetupInventory")
        prepare(cleanup=True)
        for item in ["access", "folders", "pools", "roles", "account"]:
            find(f"input[name=remove-{item}]").click()
        step("Review vCenter changes")
        scripts(cleanup=True)
        review = find("#setup-review").text
        assert "Remove saved connection" in review and "Remove role" in review and ("Unverified" in review) == legacy
        paths = driver.find_elements("css selector", "#setup-review .cleanup-path")
        assert len(paths) == 5
        for path in paths:
            row = path.find_element("xpath", "../..").text
            assert path.text.startswith("/F0/DC1/"), path.text
            if path.text.endswith("/Talos Managed/Lab") or path.text.endswith("/Talos Managed/Test"):
                assert "Parent also selected for deletion" in row
            else:
                assert "Parent retained" in row
        expected_pool = "/Resources/Talos-Lab" if legacy else "/Resources/DC1_C0_RP1/Talos-Lab"
        assert any(expected_pool in path.text for path in paths)
        summary = find(".retained-infrastructure")
        assert all(label in summary.text for label in ["Datacenter", "Compute cluster", "Parent VM folder",
                   "Parent resource pool", "Datastore", "Network", "VMs and Templates", "Hosts and Clusters"])
        assert summary.text.count("(root)") == (2 if legacy else 0)
        assert "GiB free" not in summary.text
        assert len(summary.find_elements("css selector", "a")) == 6
        links = driver.find_elements("css selector", "#setup-review a")
        assert len(links) > 10 and "Access to revoke" in review and "Resources to delete" in review
        account, domain = principal.split("@")
        identities = driver.find_elements("css selector", ".cleanup-access td[data-column='User/Group']")
        assert len(identities) == sum(link.get_attribute("href").endswith("/permissions") for link in links)
        assert all(cell.text.casefold() == (domain + "\\" + account).casefold() for cell in identities)
        assert "Read-only" in review and "TCM-Compute" in review
        for link in links:
            href = link.get_attribute("href")
            assert href.startswith(endpoint + "ui/app/") and ";nav=t/urn:vmomi:" in href
            assert link.get_attribute("target") == "_blank" and "noreferrer" in link.get_attribute("rel")
            assert principal not in href and "temporary-fixture" not in href and "?" not in href
        for route, kind, tab in [("cluster", "ClusterComputeResource", "permissions"), ("host", "HostSystem", "permissions"),
                                 ("folder", "Folder", "summary"), ("resourcepool", "ResourcePool", "summary"),
                                 ("dvs", "DistributedVirtualSwitch", "permissions"), ("datastore", "Datastore", "permissions"), ("dvportgroup", "DistributedVirtualPortgroup", "permissions")]:
            assert any(f"/{route};nav=t/urn:vmomi:{kind}:" in link.get_attribute("href") and
                       link.get_attribute("href").endswith("/" + tab) for link in links), route
        for width in (390, 1360):
            driver.set_window_size(width, 1000)
            assert driver.execute_script("return document.documentElement.scrollWidth <= window.innerWidth")
            if "--inspect" in sys.argv:
                driver.execute_script("arguments[0].scrollIntoView({block:'center'})", summary)
                driver.save_screenshot(f"/tmp/vc-retained-{width}.png")
                driver.execute_script("arguments[0].scrollIntoView({block:'center'})", identities[0])
                driver.save_screenshot(f"/tmp/vc-cleanup-{width}.png")
                driver.execute_script("arguments[0].scrollIntoView({block:'center'})", paths[2])
                driver.save_screenshot(f"/tmp/vc-paths-{width}.png")
        find("#setup-confirm").send_keys(principal)
        find("#vc-setup button[type=submit]").click()
        assert not find("input[name=exclusive]").get_property("checked")
        find("input[name=exclusive]").click()
        step("Cleanup complete")
        assert find("#setup-temp").get_property("value") == ""
        with sqlite3.connect(root/"data/manager.db") as db:
            assert db.execute("SELECT count(*) FROM SetupInventory").fetchone()[0] == 0
            assert db.execute("SELECT Credentials FROM Admins").fetchone()[0] is None
            assert db.execute("SELECT count(*) FROM EnvironmentProfiles").fetchone()[0] == 0
            assert db.execute("SELECT count(*) FROM AuditEvents WHERE Action LIKE 'Cleanup · verified%'").fetchone()[0] > 10
            intent = json.dumps(dict(Name="retired", Vip="192.0.2.9", Placement={}, VCenter=endpoint))
            db.execute("""INSERT INTO Jobs(Name,Vip,Intent,Resources,Journal,Updated,Step,Status,BootstrapStarted,BootstrapConfirmed)
                          VALUES ('#destroyed-1','#destroyed-1',?,'[]','[]',CURRENT_TIMESTAMP,'Removed','Destroyed',0,0)""", (intent,))
        assert not find(".setup-progress").is_displayed() and not find("#cleanup-warning").is_displayed()
        for url in [base + "/?view=Connection", base + "/?job=1"]:
            driver.get(url)
            find("#url")
            assert "Deployment details" not in find("#navigation").text
            assert find("#workspace").get_attribute("data-view") == "Connection"
            assert not driver.find_elements("css selector", "a[href='/vcenter-setup?mode=cleanup']")
        print("PASS unconfigured navigation and direct history link after cleanup")
        print("PASS confirmed cleanup with inventory, profiles, empty folders, pools, grants, roles and SSO account")
        sys.exit(0)
    existing = prepare()
    assert [o.get_attribute("value") for o in existing.options] == ["keep", "replace"]
    assert existing.first_selected_option.get_attribute("value") == "keep"
    keep = os.getenv("CHECK_KEEP_CONNECTION") == "1"
    if not keep:
        existing.select_by_value("replace")
    find("#setup-account").clear()
    find("#setup-account").send_keys("svc-replacement")
    replacement, second_secret = apply("svc-replacement")
    assert ("Manager settings unchanged" if keep else "Existing profiles retained") in find("#setup-complete").text
    for path in [root/"manager.log", *(root/"data").rglob("*")]:
        if path.is_file():
            assert second_secret.encode() not in path.read_bytes()
    with sqlite3.connect(root/"data/manager.db") as db:
        assert db.execute("SELECT * FROM EnvironmentProfiles ORDER BY Name").fetchall() == snapshot
    driver.get(base + "/?view=Connection")
    assert find("#username").get_property("value") == (principal if keep else replacement)
    driver.set_window_size(390, 840)
    find("#review-removal").click()
    assert find("#remove-connection").is_enabled() is False
    assert "Lab, Test" in driver.find_element("tag name", "body").text
    assert driver.execute_script("return document.documentElement.scrollWidth <= window.innerWidth")
    find("#confirm-removal").send_keys(endpoint)
    wait(lambda: find("#remove-connection").is_enabled())
    find("#remove-connection").click()
    WebDriverWait(driver, 10).until(lambda b: b.find_elements("css selector", "#url:not([readonly])"))
    assert find("#username").get_property("value") == ""
    with sqlite3.connect(root/"data/manager.db") as db:
        assert db.execute("SELECT Credentials FROM Admins").fetchone()[0] is None
        assert db.execute("SELECT count(*) FROM EnvironmentProfiles").fetchone()[0] == 0
        assert db.execute("SELECT count(*) FROM SetupDefaults").fetchone()[0] == 1
    assert "Review remaining" in find("a[href='/vcenter-setup?mode=cleanup']").text
    print("PASS", "keep" if keep else "replace", "handoff, retained profiles and confirmed local removal")
