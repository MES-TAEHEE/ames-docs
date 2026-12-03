// Send ZPL through paired Bluetooth SPP (Web Serial), or the local Browser Print USB/network service.
(function () {
    const DEFAULT_KEY = 'ames.portal.label-printer';
    const SPP = '00001101-0000-1000-8000-00805f9b34fb';
    let knownPrinters = [];
    let browserDevices = [];
    let owner = window;
    try { while (owner.parent && owner.parent !== owner && owner.parent.location.origin === location.origin) owner = owner.parent; } catch { }
    const bluetooth = owner.amesZebraBluetoothPorts ||= { ports: new Map(), next: 0 };
    let pendingBluetoothChoice;
    const savedPrinter = () => { try { return JSON.parse(localStorage.getItem(DEFAULT_KEY) || 'null'); } catch { return null; } };
    const remember = printer => { try { localStorage.setItem(DEFAULT_KEY, JSON.stringify(printer)); return true; } catch { return false; } };
    const hosts = () => location.protocol === 'https:'
        ? ['https://127.0.0.1:9101', 'https://localhost:9101']
        : ['http://127.0.0.1:9100', 'https://127.0.0.1:9101'];

    // 실패 원인을 주소마다 남긴다 — 화면에 그대로 보여 막힌 곳(미설치·인증서·브라우저 차단)을 가린다
    let serviceHost;
    async function call(path, body) {
        const errs = [];
        // A failed write may already have printed; never resend it to another address.
        for (const h of body === undefined ? hosts() : [serviceHost || hosts()[0]]) {
            try {
                const opt = body === undefined
                    ? { method: 'GET', cache: 'no-store' }
                    : { method: 'POST', headers: { 'Content-Type': 'text/plain;charset=utf-8' }, body: body };
                opt.targetAddressSpace = 'loopback';   // Chrome 로컬 네트워크 접근(LNA) — 다른 브라우저는 무시
                if (typeof AbortSignal !== 'undefined' && AbortSignal.timeout) opt.signal = AbortSignal.timeout(body === undefined ? 2500 : 15000);
                const r = await fetch(h + path, opt);
                if (!r.ok) {
                    const detail = typeof r.text === 'function' ? (await r.text()).trim().slice(0, 300) : '';
                    errs.push(h + ' → HTTP ' + r.status + (detail ? ': ' + detail : '')); continue;
                }
                const t = await r.text();
                serviceHost = h;
                return { ok: true, text: t };
            } catch (e) { errs.push(h + ' → ' + String(e && e.message || e)); }
        }
        console.warn('[zebra-print]', path, errs);
        return { ok: false, error: errs.join(' / ') };
    }

    const parse = t => { try { return t ? JSON.parse(t) : null; } catch { return null; } };
    const view = d => d && d.uid ? { uid: d.uid, name: d.name || d.uid, connection: d.connection || '' } : null;

    // 프린터 목록과 기본 프린터 — { ok, printers:[{uid,name,connection}], defaultUid, error }
    const serialApi = () => window.isSecureContext && typeof navigator !== 'undefined' ? owner.navigator?.serial || navigator.serial : null;
    const isSpp = port => {
        const id = port.getInfo?.().bluetoothServiceClassId;
        return id === 0x1101 || String(id).toLowerCase() === SPP || String(id).toLowerCase() === '0x1101';
    };
    // A paired RFCOMM port may be logically disconnected until the user explicitly prints.
    const bluetoothPrinter = (uid, entry) => ({ uid, name: entry.name, connection: 'bluetooth-serial', available: true });
    window.amesZebraPreferredTransport = () => {
        const connection = String(savedPrinter()?.connection || '').toLowerCase();
        return ['usb', 'network', 'driver'].includes(connection) ? 'driver' : 'bluetooth';
    };
    window.amesZebraPrinters = async function (options = {}) {
        const portal = options.portalDefault === true;
        const saved = portal ? savedPrinter() : null;
        const transport = options.transport || 'browser-print';
        const matchesTransport = p => {
            const connection = String(p.connection || '').toLowerCase();
            return transport === 'bluetooth' ? connection === 'bluetooth-serial'
                : transport === 'browser-print' ? connection !== 'bluetooth-serial' : connection === transport;
        };
        let printers = [], d = null, error = null, code = null;
        if (transport === 'bluetooth') {
            const serial = serialApi();
            if (!serial) return { ok: false, printers: [], defaultUid: null, code: 'BluetoothUnsupported', error: 'Use desktop Chrome or Edge over HTTPS or localhost.' };
            try {
                const ports = (await serial.getPorts()).filter(isSpp);
                // Web Serial exposes no persistent device identifier. Restore only an unambiguous saved port.
                if (saved?.connection === 'bluetooth-serial' && !bluetooth.ports.has(saved.uid) && ports.length === 1)
                    bluetooth.ports.set(saved.uid, { port: ports[0], name: saved.name, writing: false });
                printers = Array.from(bluetooth.ports, ([uid, entry]) => ({ ...bluetoothPrinter(uid, entry), available: ports.includes(entry.port) }));
                d = printers.find(p => p.uid === saved?.uid && p.available);
                if (!d) code = 'BluetoothSelect';
            } catch (e) { code = 'BluetoothPermission'; error = String(e?.message || e); }
        } else {
            printers = knownPrinters.filter(matchesTransport);
            if (!portal || options.forceDiscovery || !printers.length) {
                const avail = await call('/available');
                if (avail.ok) {
                    browserDevices = (parse(avail.text) || {}).printer || [];
                    printers = browserDevices.map(view).filter(p => p && matchesTransport(p));
                    const def = await call('/default?type=printer');
                    const defaultDevice = def.ok ? parse(def.text) : null;
                    d = defaultDevice && printers.some(p => p.uid === defaultDevice.uid) ? view(defaultDevice) : null;
                } else { browserDevices = []; printers = printers.map(p => ({ ...p, available: false })); error = avail.error; code = 'BrowserPrintUnavailable'; }
            }
        }
        const savedForTransport = saved && matchesTransport(saved) ? saved : null;
        if (savedForTransport && !printers.some(p => p.uid === savedForTransport.uid)) printers.unshift({ ...savedForTransport, available: false });
        knownPrinters = knownPrinters.filter(p => !matchesTransport(p)).concat(printers);
        const preferred = savedForTransport ? printers.find(p => p.uid === savedForTransport.uid && p.available !== false)
            : transport === 'bluetooth' ? null : d || printers.find(p => p.available !== false);
        if (portal && !savedForTransport && preferred) remember(preferred);
        if (preferred) { error = null; code = null; }
        else if (!error && !code) code = printers.length ? 'SelectedPrinterUnavailable' : 'NoPrinters';
        return { ok: !!preferred, printers, defaultUid: preferred?.uid || savedForTransport?.uid || null, error, code };
    };

    window.amesZebraSetDefault = async function (uid) {
        const printer = knownPrinters.find(p => p.uid === uid && p.available !== false);
        if (!printer) return { ok: false, error: 'Selected printer is unavailable.' };
        return remember(printer) ? { ok: true, error: null } : { ok: false, error: 'Browser storage is unavailable. The default printer could not be saved.' };
    };

    async function chooseBluetooth() {
        const serial = serialApi();
        if (!serial) return { ok: false, cancelled: false, code: 'BluetoothUnsupported', error: 'Use desktop Chrome or Edge over HTTPS or localhost.' };
        try {
            // Called synchronously from a browser click, before the Blazor Server round trip.
            const port = await serial.requestPort({ filters: [{ bluetoothServiceClassId: SPP }] });
            if (!isSpp(port)) return { ok: false, cancelled: false, code: 'BluetoothSelect', error: 'Select a Bluetooth SPP printer.' };
            const existing = Array.from(bluetooth.ports).find(([, entry]) => entry.port === port);
            const uid = existing?.[0] || 'bt:' + Date.now() + ':' + (++bluetooth.next);
            const entry = existing?.[1] || { port, name: 'Bluetooth printer (SPP)', writing: false };
            const printer = bluetoothPrinter(uid, entry);
            if (!remember(printer)) return { ok: false, cancelled: false, error: 'Browser storage is unavailable. The default printer could not be saved.' };
            bluetooth.ports.set(uid, entry);
            knownPrinters = knownPrinters.filter(p => p.connection !== 'bluetooth-serial').concat(printer);
            return { ok: true, cancelled: false, printer, error: null };
        } catch (e) {
            return { ok: false, cancelled: e?.name === 'NotFoundError', code: 'BluetoothPermission', error: String(e?.message || e) };
        }
    }
    // Capture activation before Blazor sends the click to the server.
    document.addEventListener('click', event => {
        const button = event.target.closest?.('[data-zebra-bluetooth-find]');
        if (button && !button.disabled && !pendingBluetoothChoice) pendingBluetoothChoice = chooseBluetooth();
    }, true);
    window.amesZebraBluetoothFind = async function () {
        if (!pendingBluetoothChoice && navigator.userActivation?.isActive === false)
            return { ok: false, cancelled: false, code: 'BluetoothSelect', error: 'Click Find Zebra to select a printer.' };
        const pending = pendingBluetoothChoice || chooseBluetooth();
        try { return await pending; }
        finally { if (pendingBluetoothChoice === pending) pendingBluetoothChoice = null; }
    };

    window.amesZebraBluetoothConnect = async function (uid) {
        const entry = bluetooth.ports.get(uid);
        if (!entry) return { ok: false, code: 'BluetoothSelect', error: null };
        if (entry.writing || entry.checking) return { ok: false, code: 'BluetoothBusy', error: null };
        entry.checking = true;
        let timer;
        // Probe without sending labels; release even if a slow open completes after the UI timeout.
        const probe = (async () => {
            try {
                if (!entry.port.writable) {
                    await entry.port.open({ baudRate: 9600 });
                    await entry.port.close();
                }
                return { ok: true, error: null };
            } catch (e) {
                return { ok: false, code: 'BluetoothOpenFailed', error: String(e?.message || e) };
            } finally { entry.checking = false; }
        })();
        try {
            return await Promise.race([probe, new Promise(resolve => {
                timer = setTimeout(() => resolve({ ok: false, code: 'BluetoothTimeout', error: null }), 15000);
            })]);
        } finally { clearTimeout(timer); }
    };

    async function writeBluetooth(uid, zpl) {
        const entry = bluetooth.ports.get(uid);
        if (!entry) return { ok: false, code: 'BluetoothSelect', error: 'Select the saved Bluetooth printer again using Find Zebra.' };
        if (entry.writing || entry.checking) return { ok: false, code: 'BluetoothBusy', error: null };
        entry.writing = true;
        let writer, attempted = false;
        try {
            if (!entry.port.writable) await entry.port.open({ baudRate: 9600 });
            writer = entry.port.writable.getWriter();
            const bytes = new TextEncoder().encode(zpl);
            for (let i = 0; i < bytes.length; i += 1024) { attempted = true; await writer.write(bytes.slice(i, i + 1024)); }
            return { ok: true, error: null };
        } catch (e) {
            return { ok: false, code: attempted ? 'BluetoothWriteFailed' : 'BluetoothOpenFailed', error: String(e && e.message || e) + (attempted ? ' Check the printer before retrying.' : '') };
        } finally {
            if (writer) writer.releaseLock();
            try { if (entry.port.writable) await entry.port.close(); } catch { }
            entry.writing = false;
        }
    }

    // ZPL 보내기 — { ok, error }. uid 로 고른 프린터(없으면 기본 프린터)
    window.amesZebraWrite = async function (uid, zpl, requireSelected = false) {
        if (uid && uid.startsWith('bt:')) return writeBluetooth(uid, zpl);
        if (requireSelected && knownPrinters.some(p => p.uid === uid && p.available === false))
            return { ok: false, code: 'SelectedPrinterUnavailable', error: uid || '' };
        // Like Zebra's Device.send, retain the exact discovered device, including provider and connection.
        let device = browserDevices.find(p => p.uid === uid);
        if (!device) {
            const avail = await call('/available');
            if (!avail.ok) return { ok: false, code: 'BrowserPrintUnavailable', error: avail.error };
            browserDevices = (parse(avail.text) || {}).printer || [];
            device = browserDevices.find(p => p.uid === uid);
        }
        if (!device) {
            if (requireSelected) return { ok: false, code: 'SelectedPrinterUnavailable', error: uid || '' };
            const def = await call('/default?type=printer');
            if (!def.ok) return { ok: false, error: def.error };
            device = parse(def.text);
        }
        if (!device || !device.uid) return { ok: false, error: 'no-printer' };
        const w = await call('/write', JSON.stringify({ device: device, data: zpl }));
        return w.ok ? { ok: true, error: null } : { ok: false, code: 'PrintFailed', error: w.error };
    };
})();
