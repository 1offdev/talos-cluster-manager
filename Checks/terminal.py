"""Run against a fresh Checks --browser --accounts --terminal host only."""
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
        from selenium.webdriver.common.keys import Keys
        browser.set_window_size(1440, 980)
        browser.get(base + "/terminal")
        def run(line, result):
            field = find(".active .term-line input")
            field.send_keys(line, Keys.ENTER)
            WebDriverWait(browser, 8).until(lambda d: result in find(".active .term-output").text)

        find(".active option[value='0']").click()
        run("kubectl version --client", "Client Version")
        run("kubectl get secrets", "Unsupported command")
        flux_query = "kubectl -n flux-system get kustomizations.kustomize.toolkit.fluxcd.io demo-bootstrap"
        run(flux_query, "Choose a completed cluster")
        assert browser.execute_async_script("""
            fetch('/terminal/run',{method:'POST',body:new URLSearchParams({line:"govc version",cluster:0})})
                .then(r=>arguments[0](r.status))
        """) == 403
        find(".active [data-action=clear]").click()
        find("[data-mode=quad]").click()
        panes = browser.find_elements("css selector", ".term-pane:not([hidden])")
        assert len(panes) == 4
        for pane, line in zip(panes, ["govc version", "helm version", "talosctl version --client", "litestream version"]):
            pane.find_element("css selector", "input").send_keys(line, Keys.ENTER)
        WebDriverWait(browser, 10).until(lambda d: all("Done" in p.find_element("css selector", ".term-status").text for p in panes))
        browser.save_screenshot(str(root / "quad.png"))
        for mode in ["columns","rows"]:
            find(f"[data-mode={mode}]").click()
            assert len(browser.find_elements("css selector", ".term-pane:not([hidden])")) == 2
        find("[data-mode=tabs]").click()
        assert len(browser.find_elements("css selector", ".term-pane:not([hidden])")) == 1
        field = find(".active input")
        field.send_keys(Keys.ARROW_UP)
        assert field.get_property("value") == "litestream version"
        field.clear()
        field.send_keys("litestream v", Keys.TAB)
        assert field.get_property("value") == "litestream version"
        field.clear()
        browser.execute_script("""
            const data=new DataTransfer(); data.setData('text/plain','govc version\\n');
            arguments[0].dispatchEvent(new ClipboardEvent('paste',{clipboardData:data,bubbles:true}))
        """,field)
        assert field.get_property("value") == "govc version"
        field.send_keys(Keys.ENTER)
        wait("govc 0.")
        browser.execute_cdp_cmd("Browser.grantPermissions", {"origin":base,"permissions":["clipboardReadWrite","clipboardSanitizedWrite"]})
        find(".active [data-action=copy]").click()
        wait("Copied")
        assert "govc 0." in browser.execute_async_script("navigator.clipboard.readText().then(arguments[0])")
        browser.execute_async_script("navigator.clipboard.writeText('helm version').then(arguments[0])")
        find(".active [data-action=paste]").click()
        WebDriverWait(browser,3).until(lambda d: field.get_property("value") == "helm version")
        field.clear()
        output = find(".active .term-output")
        browser.execute_script("arguments[0].append(document.createTextNode('MESSAGE  ' + 'x'.repeat(420)))", output)
        original = output.get_property("textContent")
        assert output.get_property("scrollWidth") > output.get_property("clientWidth")
        width = output.get_property("clientWidth")
        find("#terminal-sidebar").click()
        assert not find("#navigation").is_displayed() and output.get_property("clientWidth") > width
        find("#wrap-terminal").click()
        assert output.get_property("scrollWidth") <= output.get_property("clientWidth")
        assert output.get_property("textContent") == original
        browser.save_screenshot(str(root / "wrap.png"))
        browser.refresh()
        assert find("#wrap-terminal").get_attribute("aria-pressed") == "true"
        assert not find("#navigation").is_displayed()
        find("#expand-terminal").click()
        assert "expanded" in find("#workspace").get_attribute("class")
        find(".active input").send_keys(Keys.ESCAPE)
        assert not find("#navigation").is_displayed()
        find("#terminal-sidebar").click()
        assert find("#navigation").is_displayed()
        find("#wrap-terminal").click()
        assert find(".active .term-output").value_of_css_property("white-space") == "pre"
        print("PASS wrapping, output fidelity, sidebar sizing, saved preferences and expand interaction")
        browser.execute_script("document.documentElement.style.colorScheme='dark'")
        browser.set_window_size(390, 844)
        browser.save_screenshot(str(root / "mobile.png"))
        assert browser.execute_script("return document.body.scrollWidth<=innerWidth")
        browser.set_window_size(1280, 880)
        print("PASS real CLI versions, blocked commands, CSRF, four concurrent panes, tabs, completion, history, paste")
        import json
        import threading
        import time
        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
        from urllib.parse import urlsplit

        version = dict(groupVersion="kustomize.toolkit.fluxcd.io/v1", version="v1")

        class Api(BaseHTTPRequestHandler):
            def do_GET(self):
                path = urlsplit(self.path).path
                reply = {
                    "/api": dict(kind="APIVersions", versions=["v1"]),
                    "/apis": dict(kind="APIGroupList", groups=[dict(name="kustomize.toolkit.fluxcd.io",
                        preferredVersion=version, versions=[version])]),
                    "/apis/" + version["groupVersion"]: dict(kind="APIResourceList",
                        groupVersion=version["groupVersion"], resources=[
                            dict(name="kustomizations", namespaced=True, kind="Kustomization", verbs=["get"])]),
                    "/apis/" + version["groupVersion"] + "/namespaces/flux-system/kustomizations/demo-bootstrap":
                        dict(kind="Table", apiVersion="meta.k8s.io/v1",
                             columnDefinitions=[dict(name="Name",type="string"),dict(name="Ready",type="string")],
                             rows=[dict(cells=["demo-bootstrap","fixture-ready"])]),
                    "/api/v1": dict(kind="APIResourceList", groupVersion="v1", resources=[
                        dict(name="pods", namespaced=True, kind="Pod", verbs=["list","watch"])]),
                    "/api/v1/namespaces/default/pods": dict(kind="PodList", apiVersion="v1",
                        metadata=dict(resourceVersion="1"), items=[
                            dict(kind="Pod", apiVersion="v1", metadata=dict(name="fixture-pod",namespace="default"),
                                 spec=dict(containers=[]), status=dict(phase="Running"))])
                }
                self.send_response(200 if path in reply else 404)
                self.send_header("Content-Type","application/json")
                self.end_headers()
                if "watch=true" in self.path:
                    time.sleep(10)
                else:
                    self.wfile.write(json.dumps(reply.get(path,{})).encode())

        with ThreadingHTTPServer(("127.0.0.1",15097), Api) as api:
            threading.Thread(target=api.serve_forever,daemon=True).start()
            browser.get(base + "/terminal?cluster=2")
            assert find(".active select").get_property("value") == "0"
            wait("Requested cluster unavailable")
            browser.get(base + "/terminal?cluster=1")
            assert find(".active select").get_property("value") == "1"
            run("kubectl config current-context", "fixture")
            run(flux_query, "fixture-ready")
            print("PASS real kubectl against simulated namespaced Flux Kustomization and cluster selection")
            browser.save_screenshot(str(root / "flux.png"))
            run("flux get all -A", "not installed through the manager")
            run("argocd app list", "This GitOps controller")
            WebDriverWait(browser,3).until(lambda d: not find(".active input").get_property("readOnly"))
            run("kubectl get pods -w", "fixture-pod")
            assert find(".active [data-action=run]").text == "Stop"
            find("#add-terminal").click()
            run("helm version","version.BuildInfo")
            find(".term-tabs button.running").click()
            find(".active input").send_keys(Keys.CONTROL,"c")
            wait("Stopped")
            WebDriverWait(browser,5).until(lambda d: not list((root / "scratch").glob("talos-job-terminal-*")))
            api.shutdown()
        print("PASS automatic kubeconfig, real streaming watch across tabs, Ctrl+C and temporary config cleanup")
        browser.get(base + "/users?id=new")
        enter("username", "reviewer")
        enter("member-password", member)
        enter("member-confirm", member)
        find("input[name=cluster-admin]").click()
        enter("admin-password", admin)
        submit("/security/accounts")
        wait("Account saved")
        edit_url = browser.current_url
        admin_cookie = browser.get_cookie("TalosManager")
        browser.delete_all_cookies()
        browser.get(base)
        enter("login-user","reviewer")
        enter("password",member)
        submit("/session")
        wait("cluster-1")
        assert status("/users") == 403
        assert status("/download/2/kubeconfig") == 200
        find('a[href="/terminal"]').click()
        run("kubectl version --client", "Client Version")
        prior = browser.get_cookie("TalosManager")
        browser.delete_all_cookies()
        browser.add_cookie(admin_cookie)
        browser.get(edit_url)
        find("input[name=cluster-admin]").click()
        enter("admin-password", admin)
        submit("/security/accounts")
        wait("Account saved")
        browser.delete_all_cookies()
        browser.add_cookie(prior)
        browser.get(base)
        enter("login-user","reviewer")
        enter("password",member)
        submit("/session")
        wait("No clusters assigned")
        assert not browser.find_elements("css selector",'a[href="/terminal"]')
        assert status("/terminal") == 403
        assert browser.execute_async_script("fetch('/terminal/run',{method:'POST'}).then(r=>arguments[0](r.status))") == 403
        print("PASS cluster admin, demotion, revocation, member menu and endpoint denial")
    except Exception:
        print(browser.current_url,find("body").text[:1200],browser.get_log("browser")[-3:])
        browser.save_screenshot(str(root / "failure.png"))
        raise
