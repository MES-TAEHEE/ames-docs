import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const source = readFileSync(new URL('../../src/06_Web/AMES.Web/wwwroot/js/report-dashboard.js', import.meta.url), 'utf8');
const dashboard = await import('data:text/javascript;base64,' + Buffer.from(source).toString('base64'));
const overlaps = (a, b) => a.x < b.x + b.w && a.x + a.w > b.x && a.y < b.y + b.h && a.y + a.h > b.y;
function valid(layout) {
    for (const item of layout) {
        assert.ok(item.x >= 0 && item.x + item.w <= 12 && item.y >= 0 && item.w >= 3 && item.h >= 6 && item.h <= 24);
        assert.equal(layout.filter(other => other.id !== item.id && overlaps(item, other)).length, 0);
    }
}

test('restoring layout rejects unknown ids and clamps invalid bounds without overlaps', () => {
    const layout = dashboard.normalizeLayout([{ id: 'a', x: 999, y: -10, w: 999, h: NaN }, { id: 'b', x: -1, y: -1, w: -1, h: 999 }, { id: 'forbidden', x: 0, y: 0, w: 12, h: 18 }], ['a', 'b', 'c']);
    valid(layout);
    assert.equal(layout.length, 3);
    assert.equal(layout.some(item => item.id === 'forbidden'), false);
    assert.equal(layout.find(item => item.id === 'a').w, 12);
    assert.deepEqual(dashboard.normalizeLayout(null, ['a', 'b']), dashboard.normalizeLayout('broken', ['a', 'b']));
});

test('moving and enlarging an active widget pushes collisions and preserves all widgets', () => {
    for (let w = 3; w <= 12; w++) {
        const initial = dashboard.normalizeLayout(null, ['a', 'b', 'c', 'd', 'e', 'f', 'g', 'h']);
        const moved = initial.map(item => item.id === 'a' ? { ...item, x: 12 - w, y: 3, w, h: 10 } : item);
        const layout = dashboard.arrange(moved, 'a');
        valid(layout);
        assert.equal(layout.length, 8);
        assert.equal(layout.find(item => item.id === 'a').y, 3);
        assert.equal(layout.find(item => item.id === 'a').w, w);
    }
});

class Element {
    handlers = new Map(); style = { setProperty(name, value) { this[name] = value; } }; dataset = {}; captured = new Set(); classes = new Set();
    classList = { add: value => this.classes.add(value), remove: value => this.classes.delete(value), contains: value => this.classes.has(value), toggle: (value, flag) => flag ? this.classes.add(value) : this.classes.delete(value) };
    addEventListener(name, callback, options) { this.handlers.set(name, [...this.handlers.get(name) ?? [], { callback, options }]); }
    emit(name, event) { for (const listener of this.handlers.get(name) ?? []) if (!listener.options?.signal?.aborted) listener.callback(event); }
    setPointerCapture(id) { this.captured.add(id); }
    hasPointerCapture(id) { return this.captured.has(id); }
    releasePointerCapture(id) { this.captured.delete(id); }
}
const storage = new Map();
function setup(key = 'user-one') {
    const root = new Element(), scroll = new Element();
    scroll.scrollHeight = 2000; scroll.clientHeight = 1000; scroll.scrollTop = 0;
    scroll.getBoundingClientRect = () => ({ top: 0, bottom: 1000 });
    root.parentElement = scroll; root.clientWidth = 1200;
    const widgets = ['a', 'b', 'c'].map(id => { const element = new Element(); element.dataset.widget = id; return element; });
    root.querySelectorAll = () => widgets;
    root.contains = element => widgets.includes(element);
    globalThis.document = { scrollingElement: scroll };
    globalThis.getComputedStyle = () => ({ overflowY: 'auto' });
    globalThis.window = { innerHeight: 1000 };
    globalThis.ResizeObserver = class { constructor(callback) { this.callback = callback; } observe(target) { target.observeResize = this.callback; } disconnect() {} };
    globalThis.localStorage = { getItem: key => storage.get(key) ?? null, setItem: (key, value) => storage.set(key, value) };
    const calls = [];
    dashboard.initialize(root, key, { invokeMethodAsync: (...args) => { calls.push(args); return Promise.resolve(); } });
    const event = (id, resize, x, y, extra = {}) => {
        const handle = new Element(); if (resize) handle.classList.add('rpt-resize');
        handle.closest = () => widgets.find(widget => widget.dataset.widget === id);
        return { button: 0, pointerId: 1, clientX: x, clientY: y, preventDefault() {}, target: { closest: () => handle }, ...extra };
    };
    return { root, widgets, calls, event, key };
}

test('editing is required; pointer dragging saves snapped positions and click targets outside handles do nothing', () => {
    storage.clear();
    const { root, event, key } = setup();
    root.emit('pointerdown', event('a', false, 100, 100));
    assert.equal(root.hasPointerCapture(1), false);
    dashboard.setEditing(root, true);
    root.emit('pointerdown', event('a', false, 100, 100, { target: { closest: () => null } }));
    assert.equal(root.hasPointerCapture(1), false);
    root.emit('pointerdown', event('a', false, 100, 100));
    root.emit('pointermove', event('a', false, 706, 100));
    root.emit('pointerup', event('a', false, 706, 100));
    const saved = JSON.parse(storage.get(key));
    valid(saved);
    assert.equal(saved.find(item => item.id === 'a').x, 6);
    assert.equal(root.hasPointerCapture(1), false);
    dashboard.dispose(root);
    const restored = setup(key);
    assert.equal(restored.widgets[0].style.transform, 'translate3d(607px, 0px, 0)');
    dashboard.dispose(restored.root);
});

test('resizing notifies the chart; Escape cancels a move without changing the saved layout', () => {
    storage.clear();
    const { root, calls, event, key } = setup();
    dashboard.setEditing(root, true);
    root.emit('pointerdown', event('a', true, 100, 100));
    root.emit('pointermove', event('a', true, 302, 168));
    root.emit('pointerup', event('a', true, 302, 168));
    const saved = storage.get(key);
    assert.equal(JSON.parse(saved).find(item => item.id === 'a').w, 8);
    assert.equal(JSON.parse(saved).find(item => item.id === 'a').h, 10);
    assert.ok(calls.some(call => call[0] === 'DashboardResized' && call[1] === 'a'));
    root.emit('pointerdown', event('a', false, 100, 100));
    root.emit('pointermove', event('a', false, 400, 300));
    root.emit('keydown', { key: 'Escape' });
    assert.equal(storage.get(key), saved);
    assert.equal(root.hasPointerCapture(1), false);
    dashboard.dispose(root);
});

test('keyboard move/resize works and account storage is separate', () => {
    storage.clear();
    const { root, event, key } = setup('user-one');
    dashboard.setEditing(root, true);
    root.emit('keydown', event('a', false, 0, 0, { key: 'ArrowRight' }));
    assert.equal(JSON.parse(storage.get(key)).find(item => item.id === 'a').x, 1);
    root.emit('keydown', event('a', false, 0, 0, { key: 'ArrowDown', shiftKey: true }));
    assert.equal(JSON.parse(storage.get(key)).find(item => item.id === 'a').h, 9);
    dashboard.dispose(root);
    const other = setup('user-two');
    assert.equal(other.widgets[0].style.transform, 'translate3d(0px, 0px, 0)');
    dashboard.dispose(other.root);
});

test('compact view does not overwrite desktop positions and disposal detaches handlers', () => {
    storage.clear();
    const { root, event, key } = setup();
    dashboard.setEditing(root, true);
    root.clientWidth = 600;
    root.emit('pointerdown', event('a', false, 100, 100));
    root.emit('keydown', event('a', false, 0, 0, { key: 'ArrowRight' }));
    assert.equal(storage.has(key), false);
    root.clientWidth = 1200;
    dashboard.dispose(root);
    root.emit('pointerdown', event('a', false, 100, 100));
    assert.equal(root.hasPointerCapture(1), false);
});

test('a scrollbar width change during resizing preserves the active pointer operation', () => {
    storage.clear();
    const { root, event, key } = setup();
    dashboard.setEditing(root, true);
    root.emit('pointerdown', event('a', true, 100, 100));
    root.emit('pointermove', event('a', true, 200, 168));
    root.clientWidth = 1185;
    root.observeResize();
    assert.equal(root.hasPointerCapture(1), true);
    root.emit('pointerup', event('a', true, 200, 168));
    assert.equal(JSON.parse(storage.get(key)).find(item => item.id === 'a').h, 10);
    dashboard.dispose(root);
});

test('drag follows unsnapped pointer pixels while the drop preview snaps; resize is also continuous', () => {
    storage.clear();
    const { root, widgets, event, key } = setup();
    dashboard.setEditing(root, true);
    root.emit('pointerdown', event('a', false, 100, 100));
    root.emit('pointermove', event('a', false, 135, 117));
    assert.equal(widgets[0].style.transform, 'translate3d(35px, 17px, 0)');
    assert.equal(root.style['--drop-x'], '0px');
    assert.equal(root.classes.has('is-dragging'), true);
    root.emit('pointercancel', {});
    assert.equal(widgets[0].style.transform, 'translate3d(0px, 0px, 0)');
    assert.equal(storage.has(key), false);
    root.emit('pointerdown', event('a', true, 100, 100));
    root.emit('pointermove', event('a', true, 125, 113));
    assert.equal(widgets[0].style.width, '618px');
    assert.equal(widgets[0].style.height, '271px');
    root.emit('pointerup', event('a', true, 125, 113));
    assert.equal(widgets[0].style.width, '593px');
    assert.equal(root.classes.has('is-dragging'), false);
    dashboard.dispose(root);
});

test('default report composition mixes hero, compact KPIs and a tall distribution without collisions', () => {
    const layout = dashboard.normalizeLayout(null, ['production', 'defects', 'shipments', 'inventory', 'oee', 'on-time', 'monthly', 'schedule']);
    valid(layout);
    assert.ok(new Set(layout.map(row => row.w + ':' + row.h)).size >= 5);
    assert.equal(layout.find(row => row.id === 'production').w, 6);
    assert.equal(layout.find(row => row.id === 'defects').h, 18);
    assert.equal(layout.find(row => row.id === 'shipments').h, 6);
});

test('restoring undersized chart cards keeps enough height for axes and legends', () => {
    const ids = ['production', 'inventory', 'monthly', 'schedule'];
    const layout = dashboard.normalizeLayout(ids.map(id => ({ id, x: 0, y: 0, w: 3, h: 1 })), ids);
    valid(layout);
    assert.ok(layout.every(item => item.h >= 9));
});
