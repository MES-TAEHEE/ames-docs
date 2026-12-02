import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const frames = new Map();let frameId = 0;
globalThis.requestAnimationFrame = callback => { frames.set(++frameId, callback);return frameId; };
globalThis.cancelAnimationFrame = id => frames.delete(id);
const flush = () => { for (const [id, callback] of frames) { frames.delete(id);callback(); } };
const observers = [];
class Observer {
    constructor(callback) { this.callback = callback;observers.push(this); }
    observe() {}
    disconnect() { this.disconnected = true; }
}
globalThis.ResizeObserver = Observer;globalThis.MutationObserver = Observer;
class ScrollSurface {
    constructor(width, scrollWidth = width) { this.clientWidth = width;this.scrollWidth = scrollWidth;this.events = new Map();this.left = 0; }
    get scrollLeft() { return this.left; }
    set scrollLeft(value) { const width = this.firstElementChild ? parseFloat(this.firstElementChild.style.width) : this.scrollWidth;this.left = Math.max(0, Math.min(value, width - this.clientWidth)); }
    addEventListener(name, callback) { this.events.set(name, callback); }
    removeEventListener(name, callback) { if (this.events.get(name) === callback) this.events.delete(name); }
    scrollBy({left}) { this.scrollLeft += left;this.events.get('scroll')?.(); }
    scrollTo(left) { this.scrollLeft = left;this.events.get('scroll')?.(); }
}
const source = await readFile(new URL('../../src/06_Web/AMES.Web/wwwroot/js/material-forecast-scroll.js', import.meta.url), 'utf8');
const { attach, move, detach } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const viewport = new ScrollSurface(600, 3000), bar = new ScrollSurface(400);
bar.firstElementChild = {style: {}};
const grid = { querySelector: () => viewport };
const root = { querySelector: selector => selector.includes('grid-shell') ? grid : bar };
attach(root);attach(root);
assert.equal(observers.length, 2, 'Repeated renders must not attach duplicate observers');
assert.equal(bar.firstElementChild.style.width, '2800px', 'Different viewport widths must have identical scroll ranges');
bar.scrollTo(1500);assert.equal(viewport.scrollLeft, 1500);
viewport.scrollTo(2400);assert.equal(bar.scrollLeft, 2400, 'Dragging to the end must reveal the last date');
move(root, -1);assert.equal(viewport.scrollLeft, 1980);assert.equal(bar.scrollLeft, 1980);
viewport.scrollWidth = 5000;observers[1].callback();flush();
bar.scrollTo(4400);assert.equal(viewport.scrollLeft, 4400, 'Column resizing must refresh the scroll range');
detach(root);assert.equal(viewport.events.size, 0);assert.equal(bar.events.size, 0);
assert.ok(observers.every(o => o.disconnected));
move(root, -1);assert.equal(viewport.scrollLeft, 4400, 'Disposed grids must no longer respond');
console.log('PASS: bidirectional scroll, full range, resizing, duplicate attach and cleanup');

const parent = new ScrollSurface(900, 1800), detail = new ScrollSurface(850, 10000), second = new ScrollSurface(850, 8000);
const shared = new ScrollSurface(700);shared.firstElementChild = {style:{}};
let surfaces = [parent, detail, second];
const group = {querySelectorAll:()=>surfaces};
const groupedRoot = {querySelector:selector=>selector.includes('grid-shell')?group:shared};
attach(groupedRoot,true);
assert.equal(shared.firstElementChild.style.width,'9850px');
shared.scrollTo(5000);
assert.equal(parent.scrollLeft,900);assert.equal(detail.scrollLeft,5000);assert.equal(second.scrollLeft,5000);
parent.events.get('scroll')();assert.equal(shared.scrollLeft,5000,'Clamped parent events must not reset the date position');
shared.scrollTo(9150);
assert.equal(detail.scrollLeft,9150);assert.equal(second.scrollLeft,7150,'Each detail must clamp to its own final date');
second.events.get('scroll')();assert.equal(shared.scrollLeft,9150);
detail.scrollTo(2000);assert.equal(shared.scrollLeft,2000);assert.equal(second.scrollLeft,2000);
const added = new ScrollSurface(850,11000);surfaces.push(added);observers[3].callback();flush();
assert.equal(added.scrollLeft,2000,'Newly expanded details must use the current shared date position');
surfaces=[parent,second,added];observers[3].callback();flush();assert.equal(detail.events.size,0);
detach(groupedRoot);assert.ok(surfaces.every(s=>s.events.size===0));assert.equal(shared.events.size,0);
console.log('PASS: one scrollbar synchronizes parent and expanded date grids, handles clamps and attaches/removes details');
