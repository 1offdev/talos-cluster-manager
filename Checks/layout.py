"""Run against a fresh Checks --browser --maintenance instance only."""
import sys
from pathlib import Path
from selenium import webdriver
from selenium.webdriver.common.keys import Keys
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait, Select

root = Path(sys.argv[1]).resolve()
assert root.name.startswith("manager-check-") and (root / "test-password").is_file()
base = "http://127.0.0.1:5095"
options = webdriver.ChromeOptions()
options.binary_location = "/usr/bin/chromium"
for flag in ["--headless", "--no-sandbox", "--disable-dev-shm-usage", "--disable-background-networking",
             "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1"]:
    options.add_argument(flag)


# Optional second argument is a local copy of axe.min.js. Never load remote scripts.
axe = Path(sys.argv[2]).read_text() if len(sys.argv) > 2 else None
issues = []

with webdriver.Chrome(options=options, service=Service("/usr/bin/chromedriver")) as browser:
    def find(selector):
        return WebDriverWait(browser, 12).until(lambda d: d.find_element("css selector", selector))

    def inspect(name):
        browser.execute_script("window.scrollTo(0,0)")
        assert browser.execute_script("return document.documentElement.scrollWidth <= innerWidth"), name
        assert browser.execute_script("""
            let brand = document.querySelector('.masthead .brand');
            if (!brand) return true;
            let bounds = brand.getBoundingClientRect();
            return bounds.top >= 0 && bounds.bottom <= brand.closest('header').getBoundingClientRect().bottom;
        """), name
        browser.save_screenshot(str(root / (name + ".png")))
        if axe:
            browser.execute_script(axe)
            errors = browser.execute_async_script("""
                const done = arguments[0];
                axe.run({runOnly:{type:'tag', values:['wcag2a','wcag2aa','wcag21a','wcag21aa']}})
                .then(r => done(r.violations.map(v => [v.id, v.nodes.slice(0,4).map(n=>n.target)])));
            """)
            if errors:
                issues.append((name, errors))
                print(name, errors, flush=True)

    browser.set_window_size(1340, 900)
    browser.get(base)
    find("#password")
    inspect("login")
    find("#password").send_keys((root / "test-password").read_text(), Keys.ENTER)
    find(".ops")
    inspect("details")
    for task, selector in [("Virtual machines", ".ops-machines"), ("Health", ".ops-health"),
                           ("Configuration", ".ops-group fieldset"), ("Integrations", ".ops-group h2"),
                           ("Diagnostics", "#deployment-tools"), ("Activity", "#deployment-activity"),
                           ("Teardown", ".ops-teardown"), ("Maintenance", "#maintenance-title")]:
        button = browser.find_element("xpath", f"//nav[@class='ops-nav']/button[normalize-space()='{task}']")
        button.send_keys(Keys.ENTER)
        find(selector)
        WebDriverWait(browser, 5).until(lambda d: button.get_attribute("aria-pressed") == "true")
        inspect("details-" + task.split()[0])
    browser.set_window_size(390, 844)
    Select(find("#appearance")).select_by_value("dark")
    picker = Select(find(".ops-nav select"))
    assert picker.first_selected_option.text == "Maintenance"
    inspect("maintenance-small")
    picker.select_by_visible_text("Talos OS")
    find(".ops-group .row h2")
    inspect("talos-small")
    picker.select_by_visible_text("Overview")
    find(".readiness")
    Select(find("#appearance")).select_by_value("light")
    browser.set_window_size(1340, 900)
    for view in ["Review", "Recovery", "Vips", "Connection"]:
        browser.get(base + "/?view=" + view)
        find(f'main[data-view="{view}"] h1')
        inspect(view.lower())
    browser.get(base + "/?view=Clusters")
    find('main[data-view="Clusters"] button.primary').click()
    find("#profile")
    inspect("create")
    for route in ["audit", "users", "groups", "security", "backups", "updates"]:
        find(f'#navigation a[href="/{route}"]').click()
        find(f'#navigation a[aria-current="page"][href="/{route}"]')
        find("main h1")
        inspect(route)
        browser.set_window_size(320, 760)
        Select(find("#appearance")).select_by_value("dark")
        inspect(route + "-small")
        Select(find("#appearance")).select_by_value("light")
        browser.set_window_size(1340, 900)
    find('#navigation a[href="/?view=Machines"]').click()
    find('main[data-view="Machines"] .fleet-view')
    inspect("inventory")
    browser.set_window_size(1024, 700)
    inspect("compact-inventory")
    browser.set_window_size(390, 800)
    menu = find("#menu-toggle")
    menu.send_keys(Keys.ENTER)
    assert find("#navigation").is_displayed()
    browser.switch_to.active_element.send_keys(Keys.ESCAPE)
    assert browser.switch_to.active_element == menu and not find("#navigation").is_displayed()
    menu.send_keys(Keys.SPACE)
    inspect("menu")
    find("#navigation button").send_keys(Keys.ENTER)
    find('main[data-view="Clusters"] .fleet-view')
    assert not find("#navigation").is_displayed()
    inspect("cluster-small")
    print("PASS desktop and small-screen routes, menu keyboard handling and inventory navigation")
    assert not issues, issues
