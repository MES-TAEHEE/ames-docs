const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.resolve(__dirname, '../../../06_Web/AMES.Web/wwwroot/js/zebra-print.js'), 'utf8');

function printerPort({ failWrite = false, failOpen = false, gate = null, openGate = null, connected = true } = {}) {
    const state = { opens: 0, closes: 0, chunks: [], attempts: 0 };
    const writer = { async write(bytes) {
        state.attempts++;
        if (gate) await gate;
        if (failWrite) throw new Error('Disconnected');
        state.chunks.push(Buffer.from(bytes));
    }, releaseLock() {} };
    const port = { writable: null, connected,
        getInfo: () => ({ bluetoothServiceClassId: 0x1101 }),
        async open() { state.opens++; if (openGate) await openGate; if (failOpen) throw new Error('Port in use'); this.writable = { getWriter: () => writer }; },
        async close() { state.closes++; this.writable = null; } };
    return { port, state };
}

function browser({ storage = new Map(), port = printerPort().port, ports = [port], cancelled = false, secure = true, parent = null, timers = null } = {}) {
    const calls = [], requests = [];
    let available = true, click;
    let devices = [
        { uid: 'other', name: 'Other printer', connection: 'driver' },
        { uid: 'zebra', name: 'ZDesigner ZT411-300dpi ZPL', connection: 'driver' }
    ];
    const window = { isSecureContext: secure };
    window.parent = parent || window;
    const context = { window, location: { protocol: 'https:', origin: 'https://mes.example' }, console, TextEncoder,
        setTimeout: timers?.setTimeout || setTimeout, clearTimeout: timers?.clearTimeout || clearTimeout,
        localStorage: { getItem: key => storage.get(key) || null, setItem: (key, value) => storage.set(key, value) },
        document: { addEventListener(type, handler, capture) { assert.equal(type, 'click'); assert.equal(capture, true); click = handler; } },
        navigator: { userActivation: { isActive: true }, serial: { async getPorts() { return ports; }, async requestPort(options) {
            requests.push(options);
            if (cancelled) throw Object.assign(new Error('Cancelled'), { name: 'NotFoundError' });
            return port;
        } } },
        fetch: async (url, options) => {
            calls.push({ url, options });
            if (!available) throw new Error('Failed to fetch');
            return { ok: true, text: async () => url.endsWith('/available') ? JSON.stringify({ printer: devices })
                : url.includes('/default') ? JSON.stringify({ uid: 'other', name: 'Other printer', connection: 'driver' }) : '' };
        } };
    window.location = context.location;
    window.navigator = context.navigator;
    vm.runInNewContext(source, context);
    return { api: window, calls, requests, storage, setDevices: value => devices = value,
        disconnectHelper: () => available = false,
        clickBluetooth: () => click({ target: { closest: () => ({ disabled: false }) } }) };
}

test('Portal uses the service default without fixing a model; explicit selection survives reload', async () => {
    const b = browser();
    assert.equal(b.api.amesZebraPreferredTransport(), 'bluetooth');
    assert.equal((await b.api.amesZebraPrinters({ portalDefault: true })).defaultUid, 'other');
    assert.equal((await b.api.amesZebraSetDefault('zebra')).ok, true);
    const reopened = browser({ storage: b.storage });
    assert.equal(reopened.api.amesZebraPreferredTransport(), 'driver');
    assert.equal((await reopened.api.amesZebraPrinters({ portalDefault: true })).defaultUid, 'zebra');
    // Existing callers outside Portal still use Browser Print's own default.
    assert.equal((await b.api.amesZebraPrinters()).defaultUid, 'other');
});

test('A missing saved printer remains selected but unavailable and cannot fall back to another device', async () => {
    const b = browser();
    await b.api.amesZebraPrinters({ portalDefault: true });
    await b.api.amesZebraSetDefault('zebra');
    b.setDevices([{ uid: 'other', name: 'Other printer' }]);
    const result = await b.api.amesZebraPrinters({ portalDefault: true, forceDiscovery: true });
    assert.equal(result.defaultUid, 'zebra');
    assert.equal(result.printers.find(p => p.uid === 'zebra').available, false);
    assert.equal((await b.api.amesZebraWrite('zebra', '^XA^XZ', true)).ok, false);
    assert.equal(b.calls.filter(c => c.url.endsWith('/write')).length, 0);
});

test('Bluetooth Find selects only SPP services, fixes the selected device, and sends no labels', async () => {
    const p = printerPort(), b = browser({ port: p.port });
    const found = await b.api.amesZebraBluetoothFind();
    assert.equal(found.ok, true);
    assert.equal(b.requests[0].filters[0].bluetoothServiceClassId, '00001101-0000-1000-8000-00805f9b34fb');
    assert.equal(p.state.attempts, 0);
    assert.equal(p.state.opens, 0);
    assert.equal(p.state.closes, 0);
    assert.equal(b.api.amesZebraPreferredTransport(), 'bluetooth');
    const devices = await b.api.amesZebraPrinters({ portalDefault: true, transport: 'bluetooth' });
    assert.equal(devices.defaultUid, found.printer.uid);
    assert.equal(devices.printers.find(p => p.uid === found.printer.uid).available, true);
    assert.equal(b.calls.length, 0); // Bluetooth does not require Browser Print to be installed.
});

test('An explicitly selected paired Bluetooth port is printable before its first connection', async () => {
    const p = printerPort({ connected: false }), b = browser({ port: p.port });
    const found = await b.api.amesZebraBluetoothFind();
    assert.equal(found.ok, true);
    assert.equal(found.printer.available, true);
    const devices = await b.api.amesZebraPrinters({ portalDefault: true, transport: 'bluetooth' });
    assert.equal(devices.ok, true);
    assert.equal(devices.printers.find(p => p.uid === found.printer.uid).available, true);
    assert.equal((await b.api.amesZebraSetDefault(found.printer.uid)).ok, true);
    assert.equal(p.state.opens, 0);
    assert.equal((await b.api.amesZebraWrite(found.printer.uid, '^XA^XZ', true)).ok, true);
    assert.equal(p.state.opens, 1);
    assert.equal(p.state.attempts, 1);
    assert.equal(b.calls.length, 0);
});

test('An authorized saved Bluetooth port can be restored while logically disconnected', async () => {
    const b = browser(), selected = await b.api.amesZebraBluetoothFind();
    const p = printerPort({ connected: false }), reopened = browser({ storage: b.storage, ports: [p.port] });
    const devices = await reopened.api.amesZebraPrinters({ portalDefault: true, transport: 'bluetooth' });
    assert.equal(devices.ok, true);
    assert.equal(devices.defaultUid, selected.printer.uid);
    assert.equal(devices.printers[0].available, true);
    assert.equal(p.state.opens, 0);
    assert.equal((await reopened.api.amesZebraWrite(selected.printer.uid, '^XA^XZ', true)).ok, true);
    assert.equal(p.state.opens, 1);
    assert.equal(reopened.calls.length, 0);
});

test('Bluetooth print writes the exact ZPL in bounded chunks to only the selected port', async () => {
    const p = printerPort(), b = browser({ port: p.port });
    const found = await b.api.amesZebraBluetoothFind();
    const zpl = '^XA^CI28^FD' + 'A'.repeat(3500) + '^FS^PQ1^XZ';
    assert.equal((await b.api.amesZebraWrite(found.printer.uid, zpl, true)).ok, true);
    assert.ok(p.state.chunks.every(c => c.length <= 1024));
    assert.equal(Buffer.concat(p.state.chunks).toString('utf8'), zpl);
    assert.equal(p.state.opens, 1);
    assert.equal(p.state.closes, 1);
    assert.equal(b.calls.length, 0);
});

test('A browser reload never guesses which previously-authorized Bluetooth port to print to', async () => {
    const b = browser();
    const found = await b.api.amesZebraBluetoothFind();
    const reopened = browser({ storage: b.storage, ports: [printerPort().port, printerPort().port] });
    const devices = await reopened.api.amesZebraPrinters({ portalDefault: true, transport: 'bluetooth' });
    assert.equal(devices.defaultUid, found.printer.uid);
    assert.equal(devices.printers.find(p => p.uid === found.printer.uid).available, false);
    assert.equal((await reopened.api.amesZebraWrite(found.printer.uid, '^XA^XZ', true)).ok, false);
    assert.equal(reopened.calls.length, 0);
});

test('Same-origin print previews share the fixed Bluetooth connection with the containing Portal page', async () => {
    const p = printerPort(), root = browser({ port: p.port });
    const frame = browser({ storage: root.storage, parent: root.api });
    const found = await frame.api.amesZebraBluetoothFind();
    assert.equal(found.ok, true);
    assert.equal(root.requests.length, 1);
    assert.equal(frame.requests.length, 0);
    assert.equal((await root.api.amesZebraPrinters({ portalDefault: true, transport: 'bluetooth' })).defaultUid, found.printer.uid);
    assert.equal((await root.api.amesZebraWrite(found.printer.uid, '^XA^XZ', true)).ok, true);
    assert.equal(p.state.attempts, 1);
});

test('Cancelling Bluetooth selection preserves the fixed printer and insecure pages cannot prompt', async () => {
    const storage = new Map();
    const b = browser({ storage });
    await b.api.amesZebraPrinters({ portalDefault: true });
    const saved = storage.get('ames.portal.label-printer');
    const cancelled = browser({ storage, cancelled: true });
    assert.equal((await cancelled.api.amesZebraBluetoothFind()).cancelled, true);
    assert.equal(storage.get('ames.portal.label-printer'), saved);
    const insecure = browser({ secure: false });
    assert.equal((await insecure.api.amesZebraBluetoothFind()).ok, false);
    assert.equal(insecure.requests.length, 0);
});

test('Bluetooth failure never retries a partially sent job', async () => {
    const p = printerPort({ failWrite: true }), b = browser({ port: p.port });
    const found = await b.api.amesZebraBluetoothFind();
    const result = await b.api.amesZebraWrite(found.printer.uid, '^XA^XZ', true);
    assert.equal(result.ok, false);
    assert.equal(result.code, 'BluetoothWriteFailed');
    assert.match(result.error, /Check the printer before retrying/);
    assert.equal(p.state.attempts, 1);
});

test('Bluetooth chooser starts in the native click before the Blazor round trip consumes it', async () => {
    const b = browser();
    b.clickBluetooth();
    assert.equal(b.requests.length, 1);
    b.api.navigator.userActivation.isActive = false;
    assert.equal((await b.api.amesZebraBluetoothFind()).ok, true);
    assert.equal(b.requests.length, 1);
    assert.equal((await b.api.amesZebraBluetoothFind()).code, 'BluetoothSelect');
    assert.equal(b.requests.length, 1);
});

test('Fresh Bluetooth discovery never probes Browser Print', async () => {
    const b = browser();
    const result = await b.api.amesZebraPrinters({ portalDefault: true, transport: 'bluetooth' });
    assert.equal(result.ok, false);
    assert.equal(result.code, 'BluetoothSelect');
    assert.equal(b.calls.length, 0);
    assert.equal(b.requests.length, 0);
});

test('A single authorized SPP port restores the saved Bluetooth printer after reload', async () => {
    const b = browser(), selected = await b.api.amesZebraBluetoothFind();
    const p = printerPort(), reopened = browser({ storage: b.storage, ports: [p.port, { getInfo: () => ({ usbVendorId: 123 }) }] });
    const result = await reopened.api.amesZebraPrinters({ portalDefault: true, transport: 'bluetooth' });
    assert.equal(result.ok, true);
    assert.equal(result.defaultUid, selected.printer.uid);
    assert.equal((await reopened.api.amesZebraWrite(selected.printer.uid, '^XA^XZ', true)).ok, true);
    assert.equal(p.state.attempts, 1);
    assert.equal(reopened.calls.length, 0);
});

test('An unavailable Bluetooth port fails before sending without helper fallback or retry', async () => {
    const p = printerPort({ failOpen: true, connected: false }), b = browser({ port: p.port });
    const selected = await b.api.amesZebraBluetoothFind();
    const result = await b.api.amesZebraWrite(selected.printer.uid, '^XA^XZ', true);
    assert.equal(result.code, 'BluetoothOpenFailed');
    assert.equal(p.state.attempts, 0);
    assert.equal(p.state.opens, 1);
    assert.equal(b.calls.length, 0);
});

test('A failed service refresh disables cached devices rather than reporting ready', async () => {
    const b = browser();
    await b.api.amesZebraPrinters({ portalDefault: true });
    b.disconnectHelper();
    const result = await b.api.amesZebraPrinters({ portalDefault: true, forceDiscovery: true });
    assert.equal(result.ok, false);
    assert.equal(result.code, 'BrowserPrintUnavailable');
    assert.ok(result.printers.every(p => p.available === false));
    const writesBefore = b.calls.filter(c => c.url.endsWith('/write')).length;
    assert.equal((await b.api.amesZebraWrite(result.defaultUid, '^XA^XZ', true)).code, 'SelectedPrinterUnavailable');
    assert.equal(b.calls.filter(c => c.url.endsWith('/write')).length, writesBefore);
});

test('Printing retains the discovered driver identity and metadata without rediscovering the list', async () => {
    const b = browser();
    const selected = { uid: 'ZDesigner ZT411-300dpi ZPL', name: 'ZT411', connection: 'driver', provider: 'zebra-provider', deviceType: 'printer', version: 5, manufacturer: 'Zebra Technologies' };
    b.setDevices([selected]);
    await b.api.amesZebraPrinters({ portalDefault: true });
    await b.api.amesZebraSetDefault(selected.uid);
    b.setDevices([]); // A later discovery can differ; Zebra's SDK sends the originally selected Device.
    assert.equal((await b.api.amesZebraWrite(selected.uid, '^XA^XZ', true)).ok, true);
    assert.equal(b.calls.filter(c => c.url.endsWith('/available')).length, 1);
    const writes = b.calls.filter(c => c.url.endsWith('/write'));
    assert.equal(writes.length, 1);
    assert.deepEqual(JSON.parse(writes[0].options.body), { device: selected, data: '^XA^XZ' });
});

test('A failed discovery reports Browser Print connectivity, not a missing printer', async () => {
    const b = browser();
    b.disconnectHelper();
    const result = await b.api.amesZebraWrite('selected', '^XA^XZ', true);
    assert.equal(result.ok, false);
    assert.equal(result.code, 'BrowserPrintUnavailable');
    assert.match(result.error, /Failed to fetch/);
    assert.equal(b.calls.filter(c => c.url.endsWith('/write')).length, 0);
});

test('A missing selection reports its identity without falling back to the default printer', async () => {
    const b = browser();
    const result = await b.api.amesZebraWrite('removed-printer', '^XA^XZ', true);
    assert.equal(result.code, 'SelectedPrinterUnavailable');
    assert.equal(result.error, 'removed-printer');
    assert.equal(b.calls.filter(c => c.url.includes('/default') || c.url.endsWith('/write')).length, 0);
});

test('USB, Network and Driver each list only devices of the selected connection type', async () => {
    const b = browser();
    b.setDevices([
        { uid: 'usb-printer', name: 'USB device', connection: 'USB' },
        { uid: 'network-printer', name: 'Network device', connection: 'network' },
        { uid: 'driver-printer', name: 'Installed driver', connection: 'driver' }
    ]);
    for (const [transport, uid] of [['usb', 'usb-printer'], ['network', 'network-printer'], ['driver', 'driver-printer']]) {
        const result = await b.api.amesZebraPrinters({ portalDefault: true, transport, forceDiscovery: true });
        assert.equal(result.ok, true);
        assert.equal(result.printers.length, 1);
        assert.equal(result.printers[0].uid, uid);
        assert.equal(result.defaultUid, uid);
        assert.equal(b.api.amesZebraPreferredTransport(), 'driver');
    }
    // MD callers retain the combined Browser Print list.
    assert.equal((await b.api.amesZebraPrinters()).printers.filter(p => p.uid.endsWith('-printer')).length, 3);
});

test('A saved driver never appears under USB, and an empty USB list cannot select another type', async () => {
    const b = browser();
    await b.api.amesZebraPrinters({ portalDefault: true, transport: 'driver' });
    const result = await b.api.amesZebraPrinters({ portalDefault: true, transport: 'usb', forceDiscovery: true });
    assert.equal(result.ok, false);
    assert.equal(result.printers.length, 0);
    assert.equal(result.defaultUid, null);
    assert.equal(result.code, 'NoPrinters');
    assert.equal(b.api.amesZebraPreferredTransport(), 'driver');
});

test('A stale Browser Print default is not added to the list as an available printer', async () => {
    const b = browser();
    b.setDevices([{ uid: 'current', name: 'Current driver', connection: 'driver' }]);
    const result = await b.api.amesZebraPrinters({ portalDefault: true, transport: 'driver' });
    assert.equal(result.printers.length, 1);
    assert.equal(result.printers[0].uid, 'current');
    assert.equal(result.defaultUid, 'current');
});

test('Changing type retains the full selected device metadata for printing', async () => {
    const b = browser();
    const selected = { uid: 'network', name: 'Network printer', connection: 'network', provider: 'provider', deviceType: 'printer', version: 5 };
    b.setDevices([selected, { uid: 'usb', name: 'USB printer', connection: 'usb' }]);
    await b.api.amesZebraPrinters({ portalDefault: true, transport: 'usb', forceDiscovery: true });
    await b.api.amesZebraPrinters({ portalDefault: true, transport: 'network', forceDiscovery: true });
    assert.equal((await b.api.amesZebraWrite(selected.uid, '^XA^XZ', true)).ok, true);
    const write = b.calls.find(c => c.url.endsWith('/write'));
    assert.deepEqual(JSON.parse(write.options.body).device, selected);
});

test('Concurrent Bluetooth jobs cannot interleave on one printer', async () => {
    let finish;
    const gate = new Promise(resolve => finish = resolve);
    const p = printerPort({ gate }), b = browser({ port: p.port });
    const found = await b.api.amesZebraBluetoothFind();
    const first = b.api.amesZebraWrite(found.printer.uid, '^XA^XZ', true);
    const second = await b.api.amesZebraWrite(found.printer.uid, '^XA^XZ', true);
    assert.equal(second.ok, false);
    finish();
    assert.equal((await first).ok, true);
    assert.equal(p.state.attempts, 1);
});

test('Bluetooth connection check opens and releases the chosen port without printing', async () => {
    const p = printerPort({ connected: false }), b = browser({ port: p.port });
    const selected = await b.api.amesZebraBluetoothFind();
    assert.equal((await b.api.amesZebraBluetoothConnect(selected.printer.uid)).ok, true);
    assert.equal(p.state.opens, 1);
    assert.equal(p.state.closes, 1);
    assert.equal(p.state.attempts, 0);
    assert.equal(b.calls.length, 0);
    assert.equal((await b.api.amesZebraWrite(selected.printer.uid, '^XA^XZ', true)).ok, true);
    assert.equal(p.state.opens, 2);
    assert.equal(p.state.attempts, 1);
});

test('Bluetooth connection failure is returned immediately without sending or changing printers', async () => {
    const p = printerPort({ failOpen: true }), b = browser({ port: p.port });
    const selected = await b.api.amesZebraBluetoothFind();
    const result = await b.api.amesZebraBluetoothConnect(selected.printer.uid);
    assert.equal(result.ok, false);
    assert.equal(result.code, 'BluetoothOpenFailed');
    assert.match(result.error, /Port in use/);
    assert.equal(p.state.attempts, 0);
    assert.equal(b.calls.length, 0);
    assert.equal((await b.api.amesZebraBluetoothFind()).printer.uid, selected.printer.uid);
    assert.equal((await b.api.amesZebraBluetoothConnect(selected.printer.uid)).code, 'BluetoothOpenFailed');
    assert.equal(p.state.opens, 2);
});

test('A stalled Bluetooth check times out, blocks overlapping sends, and releases a late connection', async () => {
    let finishOpen, fireTimeout, timerCleared = false;
    const openGate = new Promise(resolve => finishOpen = resolve);
    const p = printerPort({ openGate }), b = browser({ port: p.port, timers: {
        setTimeout(fn, ms) { assert.equal(ms, 15000); fireTimeout = fn; return 1; },
        clearTimeout() { timerCleared = true; }
    } });
    const selected = await b.api.amesZebraBluetoothFind();
    const checking = b.api.amesZebraBluetoothConnect(selected.printer.uid);
    assert.equal((await b.api.amesZebraBluetoothConnect(selected.printer.uid)).code, 'BluetoothBusy');
    assert.equal((await b.api.amesZebraWrite(selected.printer.uid, '^XA^XZ', true)).code, 'BluetoothBusy');
    fireTimeout();
    assert.equal((await checking).code, 'BluetoothTimeout');
    assert.equal(timerCleared, true);
    assert.equal(p.state.attempts, 0);
    finishOpen();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(p.state.closes, 1);
    assert.equal(p.port.writable, null);
    assert.equal((await b.api.amesZebraBluetoothConnect(selected.printer.uid)).ok, true);
});

test('Find Zebra refreshes Windows driver discovery without browser caching or a print job', async () => {
    const b = browser();
    const first = await b.api.amesZebraPrinters({ portalDefault: true, transport: 'driver' });
    const added = { uid: 'new-driver', name: 'ZDesigner ZD411-203dpi ZPL', connection: 'driver', provider: 'zebra-provider' };
    b.setDevices([{ uid: first.defaultUid, name: 'Previous printer', connection: 'driver' }, added,
        { uid: 'network', name: 'Direct network printer', connection: 'network' }]);
    const refreshed = await b.api.amesZebraPrinters({ portalDefault: true, transport: 'driver', forceDiscovery: true });
    assert.equal(refreshed.printers.length, 2);
    assert.ok(refreshed.printers.some(p => p.uid === added.uid));
    assert.equal(refreshed.defaultUid, first.defaultUid);
    const discovery = b.calls.filter(c => c.url.endsWith('/available'));
    assert.equal(discovery.length, 2);
    assert.ok(discovery.every(c => c.options.cache === 'no-store'));
    assert.equal(b.calls.filter(c => c.url.endsWith('/write')).length, 0);
});

test('Old USB and network preferences resolve to the remaining Windows Driver option', async () => {
    for (const connection of ['usb', 'network', 'driver']) {
        const storage = new Map([['ames.portal.label-printer', JSON.stringify({ uid: 'old', name: 'Old', connection })]]);
        const b = browser({ storage });
        assert.equal(b.api.amesZebraPreferredTransport(), 'driver');
    }
});
