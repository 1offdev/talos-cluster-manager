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
