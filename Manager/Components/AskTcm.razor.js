// Full-page destinations start a new circuit. Keep only the reading position in this tab.
const positionKey = "tcm.ask.position";

function remember(event) {
    if (!event.target.closest("a.ask-open[data-enhance-nav]") ||
        event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    try {
        sessionStorage.setItem(positionKey, JSON.stringify([Date.now(), event.currentTarget.scrollTop]));
    } catch { /* Session storage is optional. */ }
}

// Navigation stays within this tab and never resubmits or changes the conversation.
function revisit(event) {
    const button = event.target.closest(".ask-jump,.ask-return");
    if (!button) return;
    const feed = event.currentTarget;
    const target = document.getElementById(button.getAttribute("aria-controls"));
    if (!target || !feed.contains(target)) return;
    const previous = feed.querySelector(".ask-return:not([hidden])");
    if (previous) previous.hidden = true;
    const back = target.querySelector(".ask-return");
    if (back) {
        back.setAttribute("aria-controls", button.id);
        back.hidden = false;
    }
    target.focus({ preventScroll: true });
    const offset = target.getBoundingClientRect().top - feed.getBoundingClientRect().top;
    feed.scrollTop += offset - (back ? 12 : feed.clientHeight / 2);
}

export function latest(feed) {
    if (!feed) return;
    feed.addEventListener("click", remember);
    feed.addEventListener("click", revisit);
    const back = feed.querySelector(".ask-return:not([hidden])");
    if (back) back.hidden = true;
    try {
        const saved = sessionStorage.getItem(positionKey);
        sessionStorage.removeItem(positionKey);
        if (saved) {
            const [time, offset] = JSON.parse(saved);
            if (Date.now() - time < 15000 && Number.isFinite(offset)) {
                feed.scrollTop = offset;
                return;
            }
        }
    } catch { /* Fall back to the latest message. */ }
    feed.scrollTop = feed.scrollHeight;
}

// Keep the element in this tab. Never serialize the DOM, arbitrary labels, URLs,
// unreviewed input text, terminal contents or a form. Never read a checkbox's
// value attribute (it can contain an account identifier), only its checked state.
const targets = new WeakMap();
const controls = "input:not([type=hidden]),textarea,select,button,a,summary,[role=button],[role=tab]";
function resolve(node) {
    const group = node.closest("[data-ask-group]");
    if (group) return group.querySelector(":scope > [data-ask-primary]") || group;
    // A field also owns the whitespace between its caption, hint and input.
    const captions = node.querySelectorAll(":scope > .field-title");
    const title = node.closest(".field-title") || (captions.length === 1 ? captions[0] : null);
    const field = title?.querySelector("label")?.control || node.closest("label")?.control ||
        node.closest(controls) || node.closest(".select")?.querySelector("select");
    if (field) return field;
    const display = node.closest('[data-ask-value="display"]');
    if (display) return display;
    if (node.matches("dt") && node.nextElementSibling?.matches('dd[data-ask-value="display"]'))
        return node.nextElementSibling;
    return title || node;
}

// Match both the annotation and the HTML type. Reject untrusted strings before
// interop, including URLs, multiline material, and token-like identifiers.
function approvedText(raw) {
    if (typeof raw !== "string" || raw.length > 200 || /[\r\n]|:\/\/|-----BEGIN|\bbearer\s|[a-z0-9_/+=-]{36,}/i.test(raw)) return;
    const text = raw.trim();
    if (/(?:password|secret|token|api[-_ ]?key)\s*[:=]/i.test(text)) return;
    if (!text) return "";
    if (/^[\p{L}\p{N} .+()·/–—→_:%°,\[\]-]{1,160}$/u.test(text)) return text;
}

function describe(el) {
    const title = el.labels?.[0]?.closest(".field-title");
    const meta = el.closest("[data-ask-label],[data-ask-help]")?.dataset;
    const topic = title?.dataset.askTopic || el.closest("[data-ask-topic]")?.dataset.askTopic;
    const field = el.matches("input,select,textarea");
    let value, minimum, maximum;
    const mode = el.dataset.askValue;
    const blocked = el.closest('[data-ask-private],pre,code,.xterm,#ask-panel') ||
        el.matches('input[type=password],input[type=hidden],textarea,[autocomplete*=password],[autocomplete=one-time-code]');
    if (!blocked) {
        if (el.matches("input[type=number]")) {
            if (/^\d{0,9}$/.test(el.value)) value = el.value;
            if (/^\d{1,8}$/.test(el.min)) minimum = Number(el.min);
            if (/^\d{1,8}$/.test(el.max)) maximum = Number(el.max);
        } else if (el.matches("input[type=checkbox]")) {
            value = el.checked ? "on" : "off";
        } else if (el.matches("input[type=date],input[type=datetime-local]")) {
            value = approvedText(el.value);
        } else if (mode === "choice" && el.matches("select")) {
            value = approvedText(el.selectedOptions[0]?.label);
        } else if (mode === "setting" && el.matches("input:not([type]),input[type=text]")) {
            value = approvedText(el.value);
        } else if (mode === "display" && !field && !el.querySelector("input,textarea,select,button,a,pre,code,[data-ask-private]")) {
            value = approvedText(el.innerText);
        }
    }
    const excluded = (field || mode === "display") && mode !== "address" && value === undefined;
    const kind = el.closest("#navigation") ? "navigation" :
        el.matches("button,[role=button],[role=tab]") ? "button" : el.matches("a") ? "link" :
        el.matches("input[type=checkbox]") ? "checkbox" : el.matches("select") ? "select" :
        field ? "input" : el.matches("summary") ? "summary" :
        el.closest("pre,code,.xterm") ? "output" : el.closest("th,td,table") ? "table" :
        el.closest("[role=status],[role=alert],.warning") ? "status" :
        el.matches("h1,h2,h3,h4") ? "heading" : "content";
    return {
        kind, label: meta?.askLabel || (el.matches("input[type=password]") ? "Password" : undefined),
        help: meta?.askHelp, topic, value, minimum, maximum,
        context: el.closest("[data-ask-context]")?.dataset.askContext,
        disabled: el.matches(":disabled,[aria-disabled=true]"), required: !!el.required,
        readOnly: !!el.readOnly, private: excluded
    };
}

export function current(panel) {
    const target = targets.get(panel)?.deref();
    return target?.isConnected && target.getClientRects().length ? describe(target) : null;
}

export function pick(panel, instant) {
    if (!panel?.isConnected) return null;
    const shield = document.createElement("div");
    shield.className = "ask-shield";
    shield.popover = "manual";
    const outline = document.createElement("div");
    outline.className = "ask-outline";
    const bar = document.createElement("div");
    bar.className = "ask-instructions";
    const prompt = document.createElement("span");
    prompt.setAttribute("role", "status");
    prompt.textContent = instant ? "Select an item to explain" : "Select an item to ask about";
    const cancel = document.createElement("button");
    cancel.type = "button";
    cancel.textContent = "Cancel";
    const hint = document.createElement("small");
    hint.textContent = "Tab to move · Enter to select · Esc to exit";
    bar.append(prompt, hint, cancel);
    shield.append(outline, bar);
    document.body.append(shield);
    shield.showPopover();
    cancel.focus({ preventScroll: true });

    return new Promise(done => {
        const events = new AbortController();
        const options = { capture: true, signal: events.signal };
        const observer = new MutationObserver(() => {
            if (!panel.isConnected) finish();
        });
        observer.observe(document.body, { childList: true, subtree: true });
        // Release the overlay before the default Blazor interop deadline, even on disconnect.
        const timer = setTimeout(() => finish(), 50000);
        function finish(node) {
            events.abort();
            observer.disconnect();
            clearTimeout(timer);
            shield.remove();
            if (node) targets.set(panel, new WeakRef(node));
            done(node ? describe(node) : null);
        }
        function at(event) {
            const hit = document.elementsFromPoint(event.clientX, event.clientY).find(e => !shield.contains(e));
            return hit && !panel.contains(hit) ? resolve(hit) : null;
        }
        function highlight(node, keyboard = false) {
            if (!node) return;
            const rect = (node.closest("[data-ask-group]") || node).getBoundingClientRect();
            Object.assign(outline.style, {
                left: rect.left + "px", top: rect.top + "px", width: rect.width + "px", height: rect.height + "px"
            });
            if (keyboard)
                bar.classList.toggle("above", rect.top > innerHeight - bar.offsetHeight - 32);
        }
        shield.addEventListener("pointermove", event => {
            if (bar.contains(event.target)) return;
            highlight(at(event));
        }, options);
        shield.addEventListener("click", event => {
            event.preventDefault();
            event.stopImmediatePropagation();
            if (bar.contains(event.target)) {
                if (event.target === cancel) finish();
            } else {
                const node = at(event);
                if (node && !node.matches("html,body,.console,.masthead")) finish(node);
            }
        }, options);
        // Keep scrolling available inside the console's independent scroll regions.
        function scroll(node, dy) {
            while (node && node !== document.body) {
                if (node.scrollHeight > node.clientHeight && /auto|scroll/.test(getComputedStyle(node).overflowY)) {
                    const before = node.scrollTop;
                    node.scrollTop += dy;
                    if (before !== node.scrollTop) return;
                }
                node = node.parentElement;
            }
            window.scrollBy(0, dy);
        }
        shield.addEventListener("wheel", event => {
            event.preventDefault();
            scroll(at(event), event.deltaY);
        }, { ...options, passive: false });
        let y;
        shield.addEventListener("touchstart", e => { y = e.touches[0].clientY; }, options);
        shield.addEventListener("touchmove", e => {
            if (e.touches.length !== 1) return;
            e.preventDefault();
            const touch = e.touches[0];
            scroll(at(touch), y - touch.clientY);
            y = touch.clientY;
        }, { ...options, passive: false });
        let selected;
        window.addEventListener("keydown", event => {
            if (event.metaKey || event.ctrlKey || event.altKey) return;
            event.preventDefault();
            event.stopImmediatePropagation();
            if (event.key === "Escape") finish();
            if (event.key === "Enter" || event.key === " ") finish(selected);
            if (event.key !== "Tab") return;
            const candidates = [...document.querySelectorAll(controls + ",h1,h2,h3,[data-ask-group],[data-ask-topic],[data-ask-label],[data-ask-value]")]
                .filter(e => !shield.contains(e) && !panel.contains(e) && !e.closest(".skip,.sr-only,[inert]") &&
                    e.getBoundingClientRect().width > 2 && e.getBoundingClientRect().height > 2 &&
                    getComputedStyle(e).visibility === "visible");
            const items = [...new Set(candidates.map(resolve))];
            if (!items.length) return;
            const index = items.indexOf(selected);
            selected = items[(index < 0 ? (event.shiftKey ? items.length - 1 : 0) :
                (index + (event.shiftKey ? -1 : 1) + items.length) % items.length)];
            selected.scrollIntoView({ block: "nearest" });
            highlight(selected, true);
            const item = describe(selected);
            prompt.textContent = item.label || item.topic?.replace(/^field:/, "") || item.kind;
        }, options);
        window.addEventListener("pagehide", () => finish(), options);
    });
}
