// Only named navigation actions go to the server. Never forward terminal replies, paste, mouse or keyboard events.
class TalosScreens extends HTMLElement {
    connectedCallback() {
        queueMicrotask(() => {
            if (!this.isConnected) return;
            this.toggle = this.querySelector("[data-toggle]");
            this.status = this.querySelector("[role=status]");
            this.toggle.onclick = () => this.session ? this.stop("Stopped") : this.start();
            this.all = this.querySelector("[data-all]");
            if (this.all) this.all.onchange = () => {
                const action = this.all.value;
                if (action) this.panes.forEach(pane => this.navigate(pane, action));
            };
            this.panes = Array.from(this.querySelectorAll("article"), (article, index) => {
                const button = article.querySelector("button");
                button.onclick = () => {
                    const expand = button.ariaPressed !== "true";
                    button.ariaPressed = String(expand);
                    button.textContent = expand ? "Show all" : "Expand";
                    button.dataset.askLabel = button.textContent;
                    button.dataset.askHelp = expand ? "Restores the dashboard grid for all nodes on this page." : "Enlarges this node’s dashboard while other clients keep running.";
                    button.ariaLabel = button.textContent + " " + button.dataset.name;
                    this.fit?.();
                    button.scrollIntoView({block:"nearest"});
                };
                const pane = { index, frame:article.querySelector(".screen-frame"), state:article.querySelector("[data-state]"),
                    controls:article.querySelectorAll("[data-action]"), note:article.querySelector(".resource-note") };
                for (const control of pane.controls) control.onclick = () => this.navigate(pane, control.dataset.action);
                const keys = { ArrowUp:"up", ArrowDown:"down", PageUp:"pageUp", PageDown:"pageDown", Home:"home", End:"end" };
                pane.frame.onkeydown = event => {
                    if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || !Object.hasOwn(keys, event.key)) return;
                    event.preventDefault();
                    this.navigate(pane, keys[event.key]);
                };
                return pane;
            });
        });
    }

    refreshControls() {
        for (const pane of this.panes) {
            for (const control of pane.controls) {
                control.disabled = !pane.ready || pane.busy;
                if (control.dataset.action === "end") {
                    const summary = pane.screen === "summary";
                    control.textContent = control.dataset.askLabel = summary ? "Follow tail" : "End";
                    control.dataset.askHelp = summary
                        ? "Jumps to the latest console messages and resumes automatic scrolling as new messages arrive."
                        : "Moves to the end of this node’s current list. Home returns to the beginning.";
                }
                if (control.hasAttribute("aria-pressed"))
                    control.ariaPressed = String(pane.screen === control.dataset.action);
            }
            pane.note.hidden = pane.screen !== "resources";
        }
        if (this.all) {
            this.all.disabled = !this.panes.some(p => p.ready) || this.panes.some(p => p.busy);
            const screens = new Set(this.panes.filter(p => p.ready).map(p => p.screen));
            this.all.value = screens.size === 1 ? [...screens][0] : "";
        }
    }

    async navigate(pane, action) {
        if (!pane.ready || pane.busy || !this.session || action === pane.screen) return;
        const session = this.session;
        pane.busy = true;
        this.refreshControls();
        const form = this.querySelector("form");
        try {
            const body = new URLSearchParams({
                __RequestVerificationToken:form.elements.__RequestVerificationToken.value,
                viewer:this.viewer, index:pane.index, action
            });
            const response = await fetch(form.action + "/navigate", {
                method:"POST", body, signal:session.signal, redirect:"error"
            });
            if (!response.ok) throw new Error();
            if (!session.signal.aborted && ["summary","monitor","resources"].includes(action)) pane.screen = action;
        } catch {
            if (!session.signal.aborted) pane.state.textContent = "Control unavailable. Try again or restart the dashboards.";
        } finally {
            if (!session.signal.aborted) {
                pane.busy = false;
                this.refreshControls();
            }
        }
    }

    disconnectedCallback() {
        if (this.session) this.stop("Closed");
    }

    stop(reason) {
        this.removeAttribute("running");
        this.session?.abort();
        this.session = null;
        this.observer?.disconnect();
        this.fit = null;
        for (const pane of this.panes) {
            pane.ready = pane.busy = false;
            pane.term?.dispose();
            pane.term = null;
            pane.frame.firstElementChild.replaceChildren();
            pane.frame.style.height = "0px";
            pane.state.textContent = "Disconnected";
        }
        this.refreshControls();
        this.status.textContent = reason;
        this.toggle.textContent = this.toggle.dataset.askLabel = "Start dashboards";
        this.toggle.dataset.askHelp = "Opens a read-only Talos dashboard for each selected node. Select a single node first to limit the number of clients.";
    }

    async start() {
        // Wait for Blazor to render the selected node before submitting the server-validated list.
        const picker = this.parentElement.querySelector("#dashboard-nodes");
        if (picker && picker.value !== this.querySelector("input[name=selected]").value) {
            this.status.textContent = "Updating selection… Try Start again in a moment.";
            return;
        }
        const session = this.session = new AbortController();
        this.setAttribute("running", "");
        this.toggle.textContent = this.toggle.dataset.askLabel = "Stop dashboards";
        this.toggle.dataset.askHelp = "Closes the active dashboard clients on this page and releases their resources. The nodes and their workloads keep running.";
        this.status.textContent = "Opening dashboards…";
        const form = this.querySelector("form");
        let last = Date.now();
        const timer = setInterval(() => {
            if (session.signal.aborted) return;
            if (Date.now() - last > 20000) this.stop("Stream timed out. Check the connection and proxy buffering.");
        }, 3000);
        session.signal.addEventListener("abort", () => clearInterval(timer), {once:true});
        try {
            const { Terminal } = await import(new URL(this.dataset.module, document.baseURI).href);
            if (session.signal.aborted) return;
            this.fit = () => {
                for (const {frame} of this.panes) {
                    const host = frame.firstElementChild;
                    const terminal = host.firstElementChild;
                    // Measure the untransformed terminal. The host already includes the previous scale.
                    const width = terminal.offsetWidth, height = terminal.offsetHeight;
                    if (!frame.clientWidth || !width || !height) continue;
                    const expanded = this.panes.length > 1 && frame.parentElement.querySelector("button").ariaPressed === "true";
                    const scale = expanded ? 1 : Math.min(1, Math.max(.5, (frame.clientWidth - 2) / width));
                    terminal.style.transform = "scale(" + scale + ")";
                    host.style.width = Math.ceil(width * scale) + "px";
                    host.style.height = Math.ceil(height * scale) + "px";
                    frame.style.height = "auto";
                }
            };
            this.observer = new ResizeObserver(this.fit);
            for (const pane of this.panes) {
                pane.screen = "summary";
                pane.state.textContent = "Waiting for output…";
                const term = pane.term = new Terminal({
                    cols:120, rows:40, fontSize:14, scrollback:0, disableStdin:true,
                    cursorInactiveStyle:"none", theme:{background:"#171717"}, allowProposedApi:false,
                    linkHandler:{activate:()=>{}}
                });
                term.open(pane.frame.firstElementChild);
                this.observer.observe(pane.frame);
                this.observer.observe(pane.frame.firstElementChild.firstElementChild);
            }
            const response = await fetch(form.action, {
                method:"POST", body:new URLSearchParams(new FormData(form)), signal:session.signal, redirect:"error"
            });
            if (session.signal.aborted) return;
            if (!response.ok) {
                const messages = {403:"Administrator access required.",409:"Node list changed. Reload this page.",
                    429:"All dashboard sessions are busy.",503:"The manager requires the script terminal utility."};
                this.stop(messages[response.status] || "Dashboard unavailable. Check the manager tools and session.");
                return;
            }
            this.viewer = response.headers.get("Dashboard-Viewer");
            const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
            let pending = "";
            while (!session.signal.aborted) {
                const {done, value} = await reader.read();
                if (done) break;
                const lines = (pending + value).split("\n");
                pending = lines.pop();
                if (pending.length > 65536) throw new Error();
                for (const line of lines) {
                    if (session.signal.aborted) return;
                    const {index,bytes} = JSON.parse(line);
                    last = Date.now();
                    this.status.textContent = "Stream connected · " + new Date(last).toISOString().slice(11,19) + " UTC";
                    if (index === -1) continue;
                    const pane = this.panes[index];
                    if (!bytes) {
                        pane.ready = false;
                        this.refreshControls();
                        pane.state.textContent = "Dashboard stopped. Check the node’s Talos API and the manager tools.";
                        continue;
                    }
                    if (!pane.ready) { pane.ready = true; this.refreshControls(); }
                    pane.state.textContent = "Last screen update · " + new Date(last).toISOString().slice(11,19) + " UTC";
                    const chunk = Uint8Array.from(atob(bytes), c => c.charCodeAt(0));
                    await new Promise(resolve => pane.term.write(chunk, resolve));
                }
            }
            if (!session.signal.aborted) this.stop("Session ended. Check Talos API access and restart the dashboards.");
        } catch {
            if (!session.signal.aborted) this.stop("Disconnected. Check your sign-in and network connection.");
        } finally {
            clearInterval(timer);
        }
    }
}

customElements.define("talos-screens", TalosScreens);
