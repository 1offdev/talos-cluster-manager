// Apply the saved preference before first paint, including static sign-in pages.
(() => {
    const key = "talos.appearance";
    const root = document.documentElement;
    function apply(preference) {
        root.dataset.appearance = ["light", "dark"].includes(preference) ? preference : "system";
        const selector = document.getElementById("appearance");
        if (selector) selector.value = root.dataset.appearance;
    }
    try { apply(localStorage.getItem(key)); }
    catch { apply("system"); }

    window.addEventListener("pageshow", () => apply(root.dataset.appearance));
    window.addEventListener("storage", e => {
        if (e.key === key) apply(e.newValue);
    });
    document.addEventListener("change", e => {
        if (e.target.id !== "appearance") return;
        apply(e.target.value);
        try { localStorage.setItem(key, root.dataset.appearance); }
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
