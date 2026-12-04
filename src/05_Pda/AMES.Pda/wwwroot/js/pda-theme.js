(() => {
    const key = "ames-pda-theme";
    const theme = document.documentElement.dataset;

    try { theme.pdaTheme = localStorage.getItem(key) === "light" ? "light" : "dark"; }
    catch { theme.pdaTheme = "dark"; }

    window.pdaTheme = {
        toggle() {
            theme.pdaTheme = theme.pdaTheme === "light" ? "dark" : "light";
            try { localStorage.setItem(key, theme.pdaTheme); }
            catch { /* The selected mode still applies to this session. */ }
        }
    };
})();
