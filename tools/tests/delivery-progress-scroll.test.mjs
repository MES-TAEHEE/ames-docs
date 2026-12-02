import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const observers = [];
globalThis.ResizeObserver = class {
    constructor(callback) { this.callback = callback; observers.push(this); }
    observe() {}
    disconnect() { this.disconnected = true; }
};
const source = await readFile(new URL('../../src/06_Web/AMES.Web/wwwroot/js/delivery-progress-scroll.js', import.meta.url), 'utf8');
const { attach, detach } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const events = new Map();
const viewport = {
    scrollTop: 0, clientHeight: 500, scrollHeight: 3000,
    addEventListener: (name, callback) => events.set(name, callback),
    removeEventListener: name => events.delete(name)
};
const root = { querySelector: () => viewport };
let calls = [], complete;
const dotnet = { invokeMethodAsync: (method, revision) => {
    calls.push([method, revision]);
    return new Promise(resolve => { complete = resolve; });
} };
const scroll = top => { viewport.scrollTop = top; events.get('scroll')?.(); };
const settled = () => new Promise(resolve => setImmediate(resolve));

attach(root, dotnet, 1, true); attach(root, dotnet, 1, true);
assert.equal(observers.length, 1);
scroll(1000); assert.equal(calls.length, 0, 'Scrolling before the end must not load another batch');
scroll(2490); scroll(2500);
assert.deepEqual(calls, [['LoadNextRows', 1]], 'Only one request may be pending');
viewport.scrollHeight = 6000;
complete(true); await settled();
attach(root, dotnet, 1, true);
assert.equal(viewport.scrollTop, 2500, 'Appending a batch must preserve the current position');
scroll(5490); assert.equal(calls.length, 2);

// A supplier/status reset must not be overwritten by an older outstanding request.
attach(root, dotnet, 2, true);
assert.equal(viewport.scrollTop, 0);
complete(false); await settled();
scroll(5500); assert.deepEqual(calls.at(-1), ['LoadNextRows', 2]);
complete(false); await settled();
scroll(5490); scroll(5500); assert.equal(calls.length, 3, 'Exhausted results must stop requesting batches');
detach(root);
assert.equal(events.size, 0);
assert.ok(observers[0].disconnected);
console.log('PASS: 50-row load trigger, duplicate prevention, append position, filter reset race, end-of-list and cleanup');
