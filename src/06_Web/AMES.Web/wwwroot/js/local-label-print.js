(() => {
    const spp = "00001101-0000-1000-8000-00805f9b34fb";
    const printerPreference = "ames.localLabel.bluetooth";
    const width = 560;
    const height = 640;
    const rowBytes = width / 8;
    const printerResponseTimeout = 8000;
    const pages = new WeakMap();
    let selectedPort;
    let job;

    function pause(milliseconds, signal) {
        signal.throwIfAborted();
        return new Promise((resolve, reject) => {
            const timer = setTimeout(() => {
                signal.removeEventListener("abort", cancel);
                resolve();
            }, milliseconds);
            function cancel() {
                clearTimeout(timer);
                reject(signal.reason);
            }
            signal.addEventListener("abort", cancel, { once: true });
        });
    }

    async function rasterize(svg) {
        svg.setAttribute("width", String(height));
        svg.setAttribute("height", String(width));
        const blob = new Blob([new XMLSerializer().serializeToString(svg)], { type: "image/svg+xml" });
        const url = URL.createObjectURL(blob);
        const image = new Image();
        try {
            image.src = url;
            await image.decode();
        } finally {
            URL.revokeObjectURL(url);
        }
        const canvas = document.createElement("canvas");
        canvas.width = width;
        canvas.height = height;
        const context = canvas.getContext("2d");
        context.translate(width, 0);
        context.rotate(Math.PI / 2);
        context.drawImage(image, 0, 0, height, width);

        const pixels = context.getImageData(0, 0, width, height).data;
        const raster = new Uint8Array(rowBytes * height);
        for (let y = 0; y < height; y++) {
            for (let x = 0; x < width; x++) {
                const pixel = (y * width + x) * 4;
                if (pixels[pixel + 3] > 127 && pixels[pixel] < 128)
                    raster[y * rowBytes + (x >> 3)] |= 0x80 >> (x & 7);
            }
        }
        return raster;
    }

    async function waitForPrinter(port, signal) {
        const reader = port.readable?.getReader();
        const timeout = new AbortController();
        const deadline = setTimeout(() => timeout.abort(), printerResponseTimeout);
        const cancel = () => timeout.abort();
        signal.addEventListener("abort", cancel, { once: true });
        try {
            const readStatus = async () => {
                while (!(await reader.read()).done) {
                    // Consume status bytes while the printer finishes the job.
                }
            };
            await Promise.race([
                reader ? readStatus() : new Promise(() => {}),
                pause(printerResponseTimeout, timeout.signal)
            ]);
        } catch (error) {
            if (!timeout.signal.aborted) throw error;
        } finally {
            clearTimeout(deadline);
            timeout.abort();
            signal.removeEventListener("abort", cancel);
            if (reader) {
                await reader.cancel().catch(() => {});
                reader.releaseLock();
            }
        }
    }

    async function writeLabel(writer, raster, signal) {
        signal.throwIfAborted();
        // Match the PDA gap media commands and retain the pacing verified for Web Serial.
        await writer.write(Uint8Array.of(0x1b, 0x4e, 0x0d, 0x05, 0x1b, 0x4e, 0x04, 0x0a, 0x1f, 0x11, 0x0a));
        await pause(30, signal);
        await writer.write(Uint8Array.of(0x1d, 0x76, 0x30, 0, rowBytes, 0, height & 0xff, height >> 8));
        for (let offset = 0; offset < raster.length; offset += 128) {
            signal.throwIfAborted();
            await writer.write(raster.subarray(offset, offset + 128));
            await pause(20, signal);
        }
        await pause(300, signal);
        await writer.write(Uint8Array.of(0x1f, 0xf0, 0x05, 0, 0x1f, 0xf0, 0x03, 0));
    }

    function labelSvgs(previews, start) {
        return [...previews.querySelectorAll("[data-local-label-preview] > svg")]
            .slice(start).map(svg => svg.cloneNode(true));
    }

    window.amesLocalLabel = {
        async attach(page, dotnet) {
            let finding = false;
            const notify = (...args) => dotnet.invokeMethodAsync("PrinterSelection", ...args).catch(() => {});
            const choose = async event => {
                const step = event.target.closest?.("[data-local-label-preview-step]");
                if (step) {
                    const strip = page.querySelector(".local-label-previews");
                    const card = strip?.querySelector("[data-local-label-preview]");
                    if (card) {
                        const gap = parseFloat(getComputedStyle(strip).columnGap) || 0;
                        const left = Number(step.dataset.localLabelPreviewStep) * (card.offsetWidth + gap);
                        const behavior = matchMedia("(prefers-reduced-motion: reduce)").matches ? "instant" : "smooth";
                        strip.scrollBy({ left, behavior });
                    }
                    return;
                }
                const button = event.target.closest?.("[data-local-label-find]");
                if (!button || button.disabled || finding || job) return;
                if (!navigator.serial) {
                    await notify(false, false, "unsupported", false);
                    return;
                }
                finding = true;
                void notify(true, !!selectedPort, null, false);
                let error = null;
                let print = false;
                try {
                    // The chooser must start from the native click's user activation.
                    selectedPort = await navigator.serial.requestPort({ filters: [{ bluetoothServiceClassId: spp }] });
                    window.amesLabelPref.set(printerPreference, "yes");
                    print = button.hasAttribute("data-local-label-print-on-select");
                } catch (ex) {
                    if (ex?.name !== "NotFoundError") error = ex.message;
                } finally {
                    finding = false;
                    if (pages.has(page)) await notify(false, !!selectedPort, error, print);
                }
            };
            const disconnect = event => {
                if (event.target !== selectedPort) return;
                selectedPort = undefined;
                void notify(false, false, null, false);
            };
            page.addEventListener("click", choose);
            navigator.serial?.addEventListener("disconnect", disconnect);
            pages.set(page, () => {
                page.removeEventListener("click", choose);
                navigator.serial?.removeEventListener("disconnect", disconnect);
            });
            if (!selectedPort && navigator.serial && window.amesLabelPref.get(printerPreference)) {
                const allowed = await navigator.serial.getPorts().catch(() => []);
                const printers = allowed.filter(port => {
                    const service = port.getInfo().bluetoothServiceClassId;
                    return service === spp || service === 0x1101;
                });
                // The browser exposes a service UUID shared by printers, so only restore an unambiguous choice.
                if (printers.length === 1) selectedPort = printers[0];
            }
            return !!selectedPort;
        },
        detach(page) {
            pages.get(page)?.();
            pages.delete(page);
            if (job?.page && page.contains(job.page)) job.controller.abort();
        },
        stop() {
            job?.controller.abort();
        },
        async send(previews, start, total, dotnet) {
            if (job || !selectedPort) return { sent: start, error: "Select an available Bluetooth printer." };
            const port = selectedPort;
            const controller = new AbortController();
            const { signal } = controller;
            job = { page: previews, controller };
            let sent = start;
            let opened = false;
            let writer;
            let timer;
            let error;
            const resetTimeout = () => {
                clearTimeout(timer);
                timer = setTimeout(() => controller.abort(new Error("The printer timed out.")), 60000);
            };
            const abortWrite = () => { void writer?.abort(signal.reason).catch(() => {}); };
            try {
                const svgs = labelSvgs(previews, start);
                if (!svgs.length || svgs.length !== total - start) throw new Error("The label preview is incomplete.");
                resetTimeout();
                await port.open({ baudRate: 115200 });
                opened = true;
                signal.throwIfAborted();
                writer = port.writable.getWriter();
                signal.addEventListener("abort", abortWrite, { once: true });
                for (const svg of svgs) {
                    signal.throwIfAborted();
                    resetTimeout();
                    await writeLabel(writer, await rasterize(svg), signal);
                    sent++;
                    await dotnet.invokeMethodAsync("UpdateSent", sent);
                }
                await writer.close();
                await waitForPrinter(port, signal);
            } catch (ex) {
                error = signal.aborted ? signal.reason : ex;
            } finally {
                clearTimeout(timer);
                signal.removeEventListener("abort", abortWrite);
                writer?.releaseLock();
                if (opened) {
                    try { await port.close(); }
                    catch (ex) { error ??= ex; }
                }
                job = undefined;
            }
            return { sent, stopped: signal.aborted && signal.reason.name === "AbortError", error: error?.message };
        },
        printGeneral(previews, start) {
            const pages = labelSvgs(previews, start);
            if (!pages.length) return false;
            const source = document.createElement("section");
            source.className = "location-label-print-area";
            for (const svg of pages) {
                const label = document.createElement("div");
                label.className = "location-label-paper";
                label.style.cssText = "width:80mm;height:70mm;";
                label.append(svg);
                source.append(label);
            }
            return window.amesPrintLabels(source, "80mm 70mm");
        }
    };
})();
