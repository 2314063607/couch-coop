// Persistent (IndexedDB) cache in front of any render-stream carrier's resource GETs.
// `assetKey` decides which URLs are content-addressed / versioned enough to persist; everything
// else goes straight to the underlying carrier transport.

import type { RenderStreamTransportFactory } from "@scenewire/render-stream-client";

import { assetKey, readAsset, writeAsset } from "@/custom/assetCache";
import { sha256Hex } from "../../../../godot-scenewire/render-stream/scripts/lib/sha256";

const SHA256_KEY = /^sha256\/([a-f0-9]{64})/;

export function withRenderStreamResourceCache(factory: RenderStreamTransportFactory): RenderStreamTransportFactory {
  return (endpoint, subprotocol, on) => {
    const inner = factory(endpoint, subprotocol, on);
    return {
      ...inner,
      // Keep `carrier` live: carrierTransport exposes it through a getter that changes on fallback.
      get carrier() { return inner.carrier; },
      async fetchResource(path, init) {
        init.signal.throwIfAborted();
        let key: string | null = null;
        try {
          key = assetKey(new URL(`${endpoint.resourceBase}${path}`, location.href));
        } catch {
          key = null;
        }
        if (key === null) return inner.fetchResource(path, init);

        const cached = await readAsset(key);
        init.signal.throwIfAborted();
        if (cached) {
          init.progress?.();
          // Hand out a fresh copy so a caller that transfers or mutates `body` never corrupts the cache entry.
          return { status: 200, body: cached.bytes.slice(0), sizeHint: cached.bytes.byteLength };
        }

        // Force a whole body so a cache fill never has to drain (and cannot race) a ReadableStream.
        const res = await inner.fetchResource(path, { ...init, stream: false });
        if (res.status === 200 && res.body !== null) {
          // Slice and verify synchronously: the caller may detach `res.body` as soon as we return.
          const copy = res.body.slice(0);
          const expectedHash = SHA256_KEY.exec(key)?.[1];
          if (expectedHash === undefined || sha256Hex(new Uint8Array(copy)) === expectedHash) {
            void writeAsset(key, { bytes: copy, type: "application/octet-stream", used: Date.now() }, false, false)
              .catch(() => {});
          }
        }
        return res;
      }
    };
  };
}
