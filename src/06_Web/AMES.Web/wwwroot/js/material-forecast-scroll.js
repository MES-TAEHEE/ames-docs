const states = new WeakMap();

export function attach(root, synchronizeDetails = false) {
    if (!root || states.has(root)) return;
    const grid = root.querySelector('.material-forecast-grid-shell');
    const bar = root.querySelector('.material-forecast-bottom-scroll');
    const spacer = bar?.firstElementChild;
    if (!grid || !bar || !spacer) return;
    let viewports = [], frame;
    const listeners = new Map();
    const range = viewport => Math.max(0, viewport.scrollWidth - viewport.clientWidth);
    const syncFromBar = () => {
        for (const viewport of viewports) {
            const next = Math.min(bar.scrollLeft, range(viewport));
            if (Math.abs(viewport.scrollLeft - next) > 1) viewport.scrollLeft = next;
        }
    };
    const update = () => {
        frame = null;
        const next = synchronizeDetails ? Array.from(grid.querySelectorAll('.rz-data-grid-data')) : [grid.querySelector('.rz-data-grid-data')].filter(Boolean);
        for (const [viewport, listener] of listeners) {
            if (!next.includes(viewport)) {
                viewport.removeEventListener('scroll', listener);listeners.delete(viewport);
            }
        }
        viewports = next;
        for (const viewport of viewports) {
            if (listeners.has(viewport)) continue;
            const listener = () => {
                // A narrower grid clamps at its end; its delayed scroll event must not pull the shared bar back.
                if (Math.abs(viewport.scrollLeft - Math.min(bar.scrollLeft, range(viewport))) <= 1) return;
                bar.scrollLeft = viewport.scrollLeft;syncFromBar();
            };
            listeners.set(viewport, listener);viewport.addEventListener('scroll', listener, { passive: true });
        }
        // Match the scroll range despite the arrow buttons making the bottom bar narrower.
        spacer.style.width = `${bar.clientWidth + Math.max(0, ...viewports.map(range))}px`;
        syncFromBar();
    };
    const schedule = () => { if (frame == null) frame = requestAnimationFrame(update); };
    const resize = new ResizeObserver(schedule);
    const mutation = new MutationObserver(schedule);
    resize.observe(grid);resize.observe(bar);
    mutation.observe(grid, { childList: true, subtree: true, attributes: true, attributeFilter: ['style', 'class'] });
    bar.addEventListener('scroll', syncFromBar, { passive: true });
    states.set(root, {
        move: direction => bar.scrollBy({ left: direction * Math.max(200, (viewports[0]?.clientWidth || bar.clientWidth) * .7), behavior: 'smooth' }),
        dispose: () => {
            resize.disconnect();mutation.disconnect();
            if (frame != null) cancelAnimationFrame(frame);
            for (const [viewport, listener] of listeners) viewport.removeEventListener('scroll', listener);
            bar.removeEventListener('scroll', syncFromBar);
        }
    });
    update();
}

export function move(root, direction) { states.get(root)?.move(direction); }
export function detach(root) { states.get(root)?.dispose();states.delete(root); }
