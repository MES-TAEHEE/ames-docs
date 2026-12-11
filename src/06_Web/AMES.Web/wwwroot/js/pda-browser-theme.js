(() => {
    const root = document.documentElement;
    function sync(theme) {
        root.dataset.pdaTheme = theme === "light" ? "light" : "dark";
    }
    if (window.parent !== window) {
        const office = window.parent.document.documentElement;
        const update = () => sync(office.dataset.theme);
        update();
        new MutationObserver(update).observe(office, { attributes: true, attributeFilter: ["data-theme"] });
    } else {
        try { sync(localStorage.getItem("ames.theme")); }
        catch { sync("dark"); }
        window.addEventListener("storage", event => {
            if (event.key === "ames.theme") sync(event.newValue);
        });
    }
})();
