const dashboards = new WeakMap();
const columns = 12, rowHeight = 20, gap = 14;
const integer = (value, fallback, min, max) => Number.isFinite(value) ? Math.max(min, Math.min(max, Math.round(value))) : fallback;
const overlaps = (a, b) => a.x < b.x + b.w && a.x + a.w > b.x && a.y < b.y + b.h && a.y + a.h > b.y;
const preset = {
    production: [0, 0, 6, 12], shipments: [6, 0, 3, 6], 'on-time': [6, 6, 3, 6],
    defects: [9, 0, 3, 18], inventory: [0, 12, 3, 10], monthly: [3, 12, 6, 10],
    oee: [9, 18, 3, 10], schedule: [0, 22, 9, 10]
};
const minimumHeight = id => ['production', 'inventory', 'monthly', 'schedule'].includes(id) ? 9 : 6;
const defaults = ids => arrange(ids.map((id, index) => {
    const [x, y, w, h] = preset[id] ?? [index % 2 * 6, Math.floor(index / 2) * 8, 6, 8];
    return { id, x, y, w, h };
}));

export function arrange(layout, activeId) {
    const sorted = [...layout].sort((a, b) => (b.id === activeId) - (a.id === activeId) || a.y - b.y || a.x - b.x);
    const placed = [];
    for (const original of sorted) {
        const item = { ...original };
        let collisions;
        while ((collisions = placed.filter(other => overlaps(item, other))).length)
            item.y = Math.max(...collisions.map(other => other.y + other.h));
        if (item.id !== activeId)
            while (item.y > 0 && !placed.some(other => overlaps({ ...item, y: item.y - 1 }, other))) item.y--;
        placed.push(item);
    }
    return layout.map(item => placed.find(other => other.id === item.id));
}

export function normalizeLayout(saved, ids) {
    const base = defaults(ids);
    if (!Array.isArray(saved)) return base;
    return arrange(base.map(item => {
        const value = saved.find(row => row && row.id === item.id);
        if (!value) return item;
        const w = integer(value.w, item.w, 3, columns);
        return { id: item.id, x: integer(value.x, item.x, 0, columns - w), y: integer(value.y, item.y, 0, 240),
            w, h: integer(value.h, item.h, minimumHeight(item.id), 24) };
    }));
}

export function initialize(root, storageKey, dotnet) {
    dispose(root);
    const elements = [...root.querySelectorAll('[data-widget]')];
    const ids = elements.map(element => element.dataset.widget);
    let saved;
    try { const raw = localStorage.getItem(storageKey); if (raw?.length < 10000) saved = JSON.parse(raw); } catch { }
    const controller = new AbortController(), options = { signal: controller.signal };
    const state = { root, storageKey, dotnet, elements, ids, layout: normalizeLayout(saved, ids), controller, editing: false, active: null, timer: null, width: root.clientWidth };
    dashboards.set(root, state);
    const notify = (name, ...args) => dotnet.invokeMethodAsync(name, ...args).catch(() => {});
    const paint = () => {
        const compact = root.clientWidth < 700;
        root.dataset.compact = String(compact);
        root.classList.add('is-positioned');
        const pitch = (root.clientWidth + gap) / columns;
        let bottom = 0;
        for (const [index, element] of elements.entries()) {
            const item = state.layout.find(row => row.id === element.dataset.widget);
            const y = compact ? bottom : item.y;
            const height = compact ? Math.max(8, Math.min(12, item.h)) : item.h;
            if (state.active?.id !== item.id) {
                element.style.transform = `translate3d(${compact ? 0 : item.x * pitch}px, ${y * (rowHeight + gap)}px, 0)`;
                element.style.width = `${compact ? root.clientWidth : item.w * pitch - gap}px`;
                element.style.height = `${height * (rowHeight + gap) - gap}px`;
            }
            bottom = compact ? y + height : Math.max(bottom, item.y + item.h);
            if (state.active?.id === item.id) {
                root.style.setProperty('--drop-x', `${item.x * pitch}px`);
                root.style.setProperty('--drop-y', `${item.y * (rowHeight + gap)}px`);
                root.style.setProperty('--drop-width', `${item.w * pitch - gap}px`);
                root.style.setProperty('--drop-height', `${item.h * (rowHeight + gap) - gap}px`);
            }
        }
        root.style.height = `${Math.max(0, bottom * (rowHeight + gap))}px`;
    };
    const persist = () => {
        try { localStorage.setItem(storageKey, JSON.stringify(state.layout)); notify('LayoutStorageStatus', true); }
        catch { notify('LayoutStorageStatus', false); }
    };
    state.paint = paint;
    state.persist = persist;
    const finish = (cancelled = false) => {
        const active = state.active;
        if (!active) return;
        state.active = null;
        root.classList.remove('is-dragging');
        if (cancelled) state.layout = active.before;
        paint();
        elements.forEach(element => element.classList.remove('is-changing'));
        if (root.hasPointerCapture(active.pointerId)) root.releasePointerCapture(active.pointerId);
        if (!cancelled) {
            persist();
            if (active.resize) notify('DashboardResized', active.id);
        }
    };
    state.finish = finish;
    root.addEventListener('pointerdown', event => {
        if (!state.editing || state.active || root.clientWidth < 700 || event.button !== 0) return;
        const handle = event.target.closest('.rpt-drag, .rpt-resize, .rpt-widget-header');
        const element = handle?.closest('[data-widget]');
        if (!element || !root.contains(element)) return;
        event.preventDefault();
        const item = state.layout.find(row => row.id === element.dataset.widget);
        let scroll = root.parentElement;
        while (scroll && (scroll.scrollHeight <= scroll.clientHeight || !/(auto|scroll)/.test(getComputedStyle(scroll).overflowY))) scroll = scroll.parentElement;
        scroll ??= document.scrollingElement;
        state.active = { ...item, pointerId: event.pointerId, clientX: event.clientX, clientY: event.clientY,
            resize: handle.classList.contains('rpt-resize'), element, pitch: (root.clientWidth + gap) / columns,
            before: state.layout.map(row => ({ ...row })), scroll, scrollTop: scroll.scrollTop };
        root.setPointerCapture(event.pointerId);
        root.classList.add('is-dragging');
        element.classList.add('is-changing');
        paint();
    }, options);
    root.addEventListener('pointermove', event => {
        const active = state.active;
        if (!active || active.pointerId !== event.pointerId) return;
        event.preventDefault();
        const bounds = active.scroll.getBoundingClientRect();
        if (event.clientY > Math.min(bounds.bottom, window.innerHeight) - 45) active.scroll.scrollTop += 16;
        else if (event.clientY < Math.max(bounds.top, 0) + 45) active.scroll.scrollTop -= 16;
        const px = event.clientX - active.clientX;
        const py = event.clientY - active.clientY + active.scroll.scrollTop - active.scrollTop;
        const dx = Math.round(px / active.pitch), dy = Math.round(py / (rowHeight + gap));
        const item = active.resize
            ? { id: active.id, x: active.x, y: active.y, w: integer(active.w + dx, active.w, 3, columns - active.x), h: integer(active.h + dy, active.h, minimumHeight(active.id), 24) }
            : { id: active.id, w: active.w, h: active.h, x: integer(active.x + dx, active.x, 0, columns - active.w), y: integer(active.y + dy, active.y, 0, 240) };
        state.layout = arrange(active.before.map(row => row.id === item.id ? item : row), active.id);
        paint();
        // The active card follows pixels; only the drop placeholder snaps to the grid.
        const clamp = (n, min, max) => Math.max(min, Math.min(max, n));
        if (active.resize) {
            active.element.style.width = `${clamp(active.w * active.pitch - gap + px, 3 * active.pitch - gap, (columns - active.x) * active.pitch - gap)}px`;
            active.element.style.height = `${clamp(active.h * (rowHeight + gap) - gap + py, minimumHeight(active.id) * (rowHeight + gap) - gap, 24 * (rowHeight + gap) - gap)}px`;
        } else {
            active.element.style.transform = `translate3d(${clamp(active.x * active.pitch + px, 0, (columns - active.w) * active.pitch)}px, ${Math.max(0, active.y * (rowHeight + gap) + py)}px, 0)`;
        }
    }, options);
    root.addEventListener('pointerup', event => { if (state.active?.pointerId === event.pointerId) finish(); }, options);
    root.addEventListener('pointercancel', () => finish(true), options);
    root.addEventListener('lostpointercapture', () => finish(true), options);
    root.addEventListener('keydown', event => {
        if (event.key === 'Escape') { finish(true); return; }
        if (!state.editing || root.clientWidth < 700 || !['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(event.key)) return;
        const handle = event.target.closest('.rpt-drag, .rpt-resize');
        const id = handle?.closest('[data-widget]')?.dataset.widget;
        if (!id) return;
        event.preventDefault();
        const item = { ...state.layout.find(row => row.id === id) };
        const dx = event.key === 'ArrowLeft' ? -1 : event.key === 'ArrowRight' ? 1 : 0;
        const dy = event.key === 'ArrowUp' ? -1 : event.key === 'ArrowDown' ? 1 : 0;
        const resize = handle.classList.contains('rpt-resize') || event.shiftKey;
        if (resize) { item.w = integer(item.w + dx, item.w, 3, columns - item.x); item.h = integer(item.h + dy, item.h, minimumHeight(id), 24); }
        else { item.x = integer(item.x + dx, item.x, 0, columns - item.w); item.y = integer(item.y + dy, item.y, 0, 240); }
        state.layout = arrange(state.layout.map(row => row.id === id ? item : row), id);
        paint(); persist();
        if (resize) notify('DashboardResized', id);
    }, options);
    state.observer = new ResizeObserver(() => {
        if (Math.abs(state.width - root.clientWidth) < 1) return;
        state.width = root.clientWidth;
        if (root.clientWidth < 700) finish(true);
        paint();
        if (state.active) return;
        clearTimeout(state.timer);
        state.timer = setTimeout(() => notify('DashboardResized', ''), 150);
    });
    state.observer.observe(root);
    paint();
}

export function setEditing(root, editing) {
    const state = dashboards.get(root);
    if (!state) return;
    state.finish(true);
    state.editing = editing;
    root.classList.toggle('is-editing', editing);
}

export function reset(root) {
    const state = dashboards.get(root);
    if (!state) return;
    state.finish(true);
    state.layout = defaults(state.ids);
    state.paint(); state.persist();
    state.dotnet.invokeMethodAsync('DashboardResized', '').catch(() => {});
}

export function dispose(root) {
    const state = dashboards.get(root);
    if (!state) return;
    state.finish(true);
    clearTimeout(state.timer);
    state.controller.abort(); state.observer.disconnect(); dashboards.delete(root);
}
