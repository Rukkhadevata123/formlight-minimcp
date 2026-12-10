(() => {
    const STORAGE_KEY = "minimcp-theme";
    const root = document.documentElement;
    const media = window.matchMedia("(prefers-color-scheme: dark)");
    let preference = null;

    function renderedTheme() {
        const attr = root.dataset.theme;
        if (attr === "light" || attr === "dark") return attr;
        return media.matches ? "dark" : "light";
    }

    function applyPreference() {
        if (preference !== null) {
            if (root.dataset.theme !== preference) {
                root.dataset.theme = preference;
            }
        } else if ("theme" in root.dataset) {
            delete root.dataset.theme;
        }
    }

    function syncFromStorage() {
        try {
            const stored = localStorage.getItem(STORAGE_KEY);
            preference = stored === "light" || stored === "dark" ? stored : null;
        } catch {
            // Keep the tab's preference when storage is unavailable.
        }
        applyPreference();
    }

    function toggle() {
        preference = renderedTheme() === "dark" ? "light" : "dark";
        try {
            localStorage.setItem(STORAGE_KEY, preference);
        } catch {
            // Ignore storage errors in restricted browsing contexts.
        }
        applyPreference();
    }

    syncFromStorage();

    window.addEventListener("storage", (event) => {
        if (event.key === STORAGE_KEY || event.key === null)
            syncFromStorage();
    });

    window.addEventListener("focus", syncFromStorage);
    document.addEventListener("visibilitychange", () => {
        if (!document.hidden)
            syncFromStorage();
    });

    window.miniMcpTheme = { toggle, restore: applyPreference };
})();
