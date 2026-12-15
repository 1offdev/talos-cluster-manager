// Apply the saved preference before first paint, including static sign-in pages.
(() => {
    const key = "talos.appearance";
    let preference = "system";
    function apply() {
        document.documentElement.dataset.appearance = preference;
        const selector = document.getElementById("appearance");
        if (selector) selector.value = preference;
    }
    function restore() {
        try {
            const saved = localStorage.getItem(key);
            preference = ["light", "dark"].includes(saved) ? saved : "system";
        } catch { /* Keep the in-memory selection when storage is unavailable. */ }
        apply();
    }
    restore();

    // Enhanced navigation patches the root attributes and form controls without a page load.
    document.addEventListener("DOMContentLoaded", () => {
        apply();
        window.Blazor?.addEventListener("enhancedload", apply);
    }, { once: true });
    window.addEventListener("pageshow", restore);
    window.addEventListener("storage", e => {
        if (e.key === key || e.key === null) restore();
    });
    document.addEventListener("change", e => {
        if (e.target.id !== "appearance") return;
        preference = e.target.value;
        apply();
        try { localStorage.setItem(key, preference); }
        catch { /* The preference still works in this document when storage is blocked. */ }
    });
})();

// The same disclosure works on static pages and the interactive dashboard.
(() => {
    const mobile = matchMedia("(max-width: 59.99rem)");
    const toggle = () => document.getElementById("menu-toggle");
    function close(restore = false) {
        const button = toggle();
        if (button?.ariaExpanded !== "true") return;
        button.ariaExpanded = "false";
        if (restore) button.focus();
    }
    mobile.addEventListener("change", () => close());
    document.addEventListener("keydown", event => {
        if (event.key === "Escape") close(true);
    });
    document.addEventListener("focusin", event => {
        if (!event.target.closest("#navigation, #menu-toggle")) close();
    });
    document.addEventListener("click", event => {
        if (event.target.closest("#menu-toggle")) {
            if (toggle().ariaExpanded === "true") return close(true);
            const nav = document.getElementById("navigation");
            if (!nav) return;
            toggle().ariaExpanded = "true";
            nav.querySelector("[aria-current], a, button:enabled")?.focus();
        } else if (event.target.closest("#navigation button")) {
            close();
            document.getElementById("workspace")?.focus({ preventScroll: true });
        } else if (!event.target.closest("#navigation")) close();
    });
})();

// Shared by static and interactive pages. Only copy the displayed command, never a form value.
document.addEventListener("click", async event => {
    const button = event.target.closest(".command-block button");
    if (!button) return;
    const block = button.closest(".command-block");
    const code = block.querySelector("code");
    const valueOnly = block.dataset.value === "true";
    const status = block.querySelector('[role="status"]');
    try {
        await navigator.clipboard.writeText(code.textContent);
        status.textContent = block.querySelector("strong").textContent + (valueOnly ? " copied." : " command copied.");
    } catch {
        const range = document.createRange();
        range.selectNodeContents(code);
        const selection = window.getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
        status.textContent = valueOnly ? "Clipboard unavailable. Copy the selected value manually." : "Clipboard unavailable. Copy the selected command manually.";
    }
});
