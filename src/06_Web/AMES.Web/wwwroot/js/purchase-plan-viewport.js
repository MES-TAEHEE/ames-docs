// One active grid. Data is cached in .NET; only viewport changes cross the circuit.
const states = new WeakMap();
export function visibleRange(offsets, top, height) {
    const count = offsets.length - 1;
    const find = value => {
        let lo = 0, hi = count;
        while (lo < hi) { const mid = (lo + hi) >> 1;if (offsets[mid + 1] <= value) lo = mid + 1;else hi = mid; }
        return Math.min(lo, Math.max(0, count - 1));
    };
    return count ? [find(Math.max(0, top)), find(Math.max(0, top) + Math.max(1, height)) + 1] : [0, 0];
}
export function sync(root, dotnet, options) {
    if (!root) return;
    let state = states.get(root);
    const viewport = root.querySelector('.rz-data-grid-data');
    if (!viewport) return;
    if (state && state.viewport !== viewport) { detach(root);state = null; }
    if (!state) {
        const bar = root.querySelector('.material-forecast-bottom-scroll');
        state = { root, viewport, bar, dotnet, options, frame: null, inFlight: false, disposed: false, tooltipTimer: null };
        const schedule = () => { if (state.frame == null) state.frame = requestAnimationFrame(() => { state.frame = null;check(state); }); };
        state.scroll = () => {
            if (bar && Math.abs(bar.scrollLeft - viewport.scrollLeft) > 1) bar.scrollLeft = viewport.scrollLeft;
            schedule();
        };
        state.barScroll = () => { if (Math.abs(viewport.scrollLeft - bar.scrollLeft) > 1) viewport.scrollLeft = bar.scrollLeft;schedule(); };
        state.resize = new ResizeObserver(() => { state.resized = true;schedule(); });
        state.resize.observe(viewport);if (bar) state.resize.observe(bar);
        viewport.addEventListener('scroll', state.scroll, { passive: true });bar?.addEventListener('scroll', state.barScroll, { passive: true });
        state.tip = event => {
            const cell = event.target.closest?.('[data-plan-date]');
            if (!cell || !root.contains(cell)) return;
            const revision = state.options.revision, stamp = `${revision}:${cell.closest('[data-purchase-item]')?.dataset.purchaseItem}:${cell.dataset.planDate}`;
            if (cell.dataset.tipStamp === stamp) return;
            clearTimeout(state.tooltipTimer);cell.removeAttribute('title');
            state.tooltipTimer = setTimeout(async () => {
                try {
                    const value = await state.dotnet.invokeMethodAsync('CellTooltip', cell.closest('[data-purchase-item]').dataset.purchaseItem, cell.dataset.planDate, revision);
                    if (!state.disposed && state.options.revision === revision && cell.isConnected) { cell.title = value;cell.dataset.tipStamp = stamp; }
                } catch { /* A closing dialog/circuit may dispose the pending hover. */ }
            }, 140);
        };
        state.leave = () => clearTimeout(state.tooltipTimer);
        state.click = event => {
            const button = event.target.closest?.('.purchase-plan-row-toggle');
            if (button) { const row = button.closest('[data-purchase-item]');row?.classList.add('purchase-plan-row-pending');return; }
            if (event.target.closest?.('.purchase-plan-calendar-heading') || event.target.closest?.('#PurchaseBriefView')) root.classList.add('purchase-plan-changing');
        };
        root.addEventListener('pointerover', state.tip);root.addEventListener('focusin', state.tip);root.addEventListener('pointerleave', state.leave);
        root.addEventListener('click', state.click, true);
        states.set(root, state);state.resized = true;
    }
    const changed = state.options.revision !== options.revision;
    state.dotnet = dotnet;state.options = options;
    // Preserve a logical row anchor across a global Brief switch or a preceding row's expansion.
    if (changed && !options.reset) {
        const old = state.offsets || options.offsets;
        const [anchor] = visibleRange(old, viewport.scrollTop, 1);
        const delta = viewport.scrollTop - (old[anchor] || 0);
        viewport.scrollTop = (options.offsets[Math.min(anchor, options.offsets.length - 1)] || 0) + Math.min(delta, Math.max(0, (options.offsets[anchor + 1] || 0) - (options.offsets[anchor] || 0) - 1));
    }
    state.offsets = options.offsets;
    if (options.reset) viewport.scrollTop = 0;
    if (options.reset || options.resetHorizontal) viewport.scrollLeft = 0;
    if (state.bar) {
        // Read geometry before writing, once per completed render, never observe every cell mutation.
        const width = state.bar.clientWidth + Math.max(0, viewport.scrollWidth - viewport.clientWidth);
        state.bar.firstElementChild.style.width = `${width}px`;state.bar.scrollLeft = viewport.scrollLeft;
    }
    root.classList.remove('purchase-plan-changing');root.classList.remove('purchase-plan-window-updating');
    for (const row of root.querySelectorAll('.purchase-plan-row-pending')) row.classList.remove('purchase-plan-row-pending');
    if (options.animateItem && !matchMedia('(prefers-reduced-motion: reduce)').matches) {
        const row = Array.from(root.querySelectorAll('[data-purchase-item]')).find(row => row.dataset.purchaseItem === options.animateItem);
        row?.animate?.([{opacity:.4,transform:'translateY(3px)'},{opacity:1,transform:'translateY(0)'}], {duration:150,easing:'ease-out'});
    }
    check(state);
}
async function check(state) {
    if (state.disposed || state.inFlight) return;
    const {viewport, options:o} = state;
    const height = Math.max(1, viewport.clientHeight - (viewport.querySelector('thead')?.offsetHeight || 48));
    const [start, end] = visibleRange(o.offsets, viewport.scrollTop, height);
    const first = Math.min(Math.max(0,o.columnCount-1),Math.floor(viewport.scrollLeft / o.columnWidth));
    const last = Math.min(o.columnCount,Math.ceil((viewport.scrollLeft + viewport.clientWidth*.6) / o.columnWidth));
    const measured = {};
    Array.from(state.root.querySelectorAll('[data-purchase-item]')).forEach((row,index) => {
        const expected=o.offsets[o.rowStart+index+1]-o.offsets[o.rowStart+index], actual=row.getBoundingClientRect().height;
        if (actual>0 && Math.abs(actual-expected)>1) measured[row.dataset.purchaseItem]=actual;
    });
    const resized = state.resized;state.resized = false;
    if (!Object.keys(measured).length && !resized && start >= o.rowStart && end <= o.rowEnd && first >= o.columnStart && last <= o.columnEnd) return;
    state.inFlight = true;state.root.classList.add('purchase-plan-window-updating');
    try { await state.dotnet.invokeMethodAsync('SetViewport',viewport.scrollTop,height,viewport.scrollLeft,viewport.clientWidth,o.revision,measured); }
    catch { state.root.classList.remove('purchase-plan-window-updating'); }
    finally { state.inFlight = false;if (!state.disposed && state.options !== o) check(state); }
}
export function move(root,direction) {
    const s = states.get(root);s?.viewport.scrollBy({left:direction*Math.max(200,s.viewport.clientWidth*.42),behavior:'smooth'});
}
export function detach(root) {
    const s = states.get(root);if (!s) return;
    s.disposed = true;s.resize.disconnect();clearTimeout(s.tooltipTimer);if (s.frame != null) cancelAnimationFrame(s.frame);
    s.viewport.removeEventListener('scroll',s.scroll);s.bar?.removeEventListener('scroll',s.barScroll);
    root.removeEventListener('pointerover',s.tip);root.removeEventListener('focusin',s.tip);root.removeEventListener('pointerleave',s.leave);root.removeEventListener('click',s.click,true);
    states.delete(root);
}
