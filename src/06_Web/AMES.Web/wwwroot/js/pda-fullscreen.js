(() => {
    let activeViewport;

    function update(viewport, expanded) {
        viewport.classList.toggle("pda-viewport-fullscreen", expanded);
        const button = viewport.querySelector("[data-pda-fullscreen]");
        const label = expanded ? "Exit full screen" : "Full screen";
        button.title = label;
        button.setAttribute("aria-label", label);
        button.setAttribute("aria-pressed", String(expanded));
        const icon = button.querySelector(".rzi");
        if (icon) icon.textContent = expanded ? "fullscreen_exit" : "fullscreen";
    }

    function exit() {
        if (!activeViewport) return;
        const viewport = activeViewport;
        activeViewport = null;
        update(viewport, false);
        if (document.fullscreenElement === viewport) void document.exitFullscreen();
    }

    document.addEventListener("click", async event => {
        const button = event.target.closest("[data-pda-fullscreen]");
        if (!button) return;
        const viewport = button.closest("[data-pda-viewport]");
        if (activeViewport === viewport) {
            exit();
            return;
        }
        activeViewport = viewport;
        update(viewport, true);
        if (viewport.requestFullscreen) {
            try { await viewport.requestFullscreen(); }
            catch { /* The fixed viewport remains available on browsers without native fullscreen. */ }
        }
    });

    document.addEventListener("fullscreenchange", () => {
        if (activeViewport && !document.fullscreenElement) exit();
    });
    document.addEventListener("keydown", event => {
        if (event.key === "Escape") exit();
    });
})();
