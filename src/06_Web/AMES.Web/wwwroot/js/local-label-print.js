(() => {
    const spp = "00001101-0000-1000-8000-00805f9b34fb";
    const width = 560;
    const height = 640;
    const rowBytes = width / 8;
    const pause = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));
    const printerResponseTimeout = 8000;
    let printing = false;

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

    async function waitForPrinter(port) {
        const reader = port.readable?.getReader();
        if (!reader) {
            await pause(printerResponseTimeout);
            return;
        }

        let timer;
        const deadline = new Promise(resolve => { timer = setTimeout(resolve, printerResponseTimeout); });
        const readStatus = async () => {
            while (!(await reader.read()).done) {
                // Consume status bytes while the printer finishes the label.
            }
        };
        try {
            await Promise.race([readStatus(), deadline]);
        } finally {
            clearTimeout(timer);
            await reader.cancel().catch(() => {});
            reader.releaseLock();
        }
    }

    async function send(port, raster, onDrained) {
        await port.open({ baudRate: 115200 });
        let writer;
        try {
            writer = port.writable.getWriter();
            // Use the same gap media and raster dimensions as the PDA.
            await writer.write(Uint8Array.of(0x1b, 0x4e, 0x0d, 0x05, 0x1b, 0x4e, 0x04, 0x0a, 0x1f, 0x11, 0x0a));
            await pause(30);
            await writer.write(Uint8Array.of(0x1d, 0x76, 0x30, 0, rowBytes, 0, height & 0xff, height >> 8));
            for (let offset = 0; offset < raster.length; offset += 128) {
                await writer.write(raster.subarray(offset, offset + 128));
                await pause(20);
            }
            // Give the device time to consume the raster before finalizing the job.
            await pause(300);
            await writer.write(Uint8Array.of(0x1f, 0xf0, 0x05, 0, 0x1f, 0xf0, 0x03, 0));
            // Closing the port can discard buffered bytes. Drain the print command first.
            await writer.close();
            onDrained();
            // The Phomemo RFCOMM driver keeps the connection open to read the printer's response.
            await waitForPrinter(port);
        } finally {
            writer?.releaseLock();
            await port.close();
        }
    }

    document.addEventListener("click", async event => {
        const button = event.target.closest?.("[data-local-label-bluetooth]");
        if (!button || button.disabled || printing) return;
        const job = button.closest("[data-local-label-job]");
        const status = job.querySelector("[data-local-label-status]");
        if (!navigator.serial) {
            status.textContent = job.dataset.unsupported;
            return;
        }
        const svg = job.querySelector("#local-unit-item-print > svg").cloneNode(true);
        printing = true;
        button.disabled = true;
        status.textContent = job.dataset.sending;
        let selecting = true;
        try {
            // The browser requires the chooser to start from the native click.
            const port = await navigator.serial.requestPort({ filters: [{ bluetoothServiceClassId: spp }] });
            selecting = false;
            await send(port, await rasterize(svg), () => { status.textContent = job.dataset.waiting; });
            status.textContent = job.dataset.sent;
        } catch (error) {
            status.textContent = selecting && error?.name === "NotFoundError"
                ? "" : [job.dataset.error, error?.message].filter(Boolean).join(" ");
        } finally {
            button.disabled = false;
            printing = false;
        }
    }, true);
})();
