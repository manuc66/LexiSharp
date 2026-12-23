// Fetches a pinned checkpoint file, caching the bytes in the browser's Cache Storage so a
// second visit does not download the Hugging Face checkpoint again. Returns a Blob so Blazor
// streams it into .NET without a base64 copy.
window.lexisharpCheckpoint = {
    async fetchFile(url, cacheName, onProgress) {
        let cache = null;

        try {
            if ("caches" in window) {
                cache = await caches.open(cacheName);
                const cached = await cache.match(url);

                if (cached) {
                    const blob = await cached.blob();
                    await this.report(onProgress, blob.size, blob.size, true);
                    return blob;
                }
            }
        } catch (error) {
            // Private browsing or a disabled storage policy: fall through to the network.
            console.debug("lexisharp checkpoint cache unavailable", error);
            cache = null;
        }

        const response = await fetch(url);

        if (!response.ok) {
            throw new Error(`Hugging Face returned HTTP ${response.status} for ${url}`);
        }

        const total = Number(response.headers.get("content-length")) || 0;
        const chunks = [];
        let loaded = 0;
        let lastReport = 0;

        if (response.body) {
            const reader = response.body.getReader();

            while (true) {
                const { done, value } = await reader.read();

                if (done) {
                    break;
                }

                chunks.push(value);
                loaded += value.length;
                const now = performance.now();

                if (now - lastReport >= 150 || (total > 0 && loaded >= total)) {
                    lastReport = now;
                    await this.report(onProgress, loaded, total, false);
                }
            }
        } else {
            const buffer = await response.arrayBuffer();
            chunks.push(new Uint8Array(buffer));
            loaded = buffer.byteLength;
        }

        const blob = new Blob(chunks, {
            type: response.headers.get("content-type") || "application/octet-stream",
        });

        if (cache) {
            try {
                await cache.put(url, new Response(blob));
            } catch (error) {
                console.debug("lexisharp checkpoint cache write failed", error);
            }
        }

        await this.report(onProgress, loaded, total || loaded, false);
        return blob;
    },

    async report(callback, loaded, total, cached) {
        if (!callback) {
            return;
        }

        try {
            await callback.invokeMethodAsync("Report", loaded, total, cached);
        } catch (error) {
            console.debug("lexisharp checkpoint progress callback failed", error);
        }
    },
};
