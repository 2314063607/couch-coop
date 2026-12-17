import { assetKey, readAsset, writeAsset } from "./assetCache";

export type TrafficDelta = { http?: number; received?: number; sent?: number; saved?: number; hits?: number; compressed?: number };
export function installNetwork(report: (delta: TrafficDelta) => void): void {
  const originalFetch = globalThis.fetch.bind(globalThis);
  globalThis.fetch = async (input, init) => {
    const request = new Request(input, init);
    const url = new URL(request.url);
    const key = request.method === "GET" && !request.headers.has("Range") ? assetKey(url) : null;
    if (key) {
      request.signal.throwIfAborted();
      const cached = await readAsset(key) ?? (url.pathname.startsWith("/res/") ? await readAsset(url.pathname + url.search) : undefined);
      request.signal.throwIfAborted();
      if (cached) {
        report({ saved: cached.bytes.byteLength, hits: 1 });
        return new Response(cached.bytes, { headers: { "Content-Type": cached.type } });
      }
    }
    const response = await originalFetch(request);
    if (key && response.status === 200) {
      const copy = response.clone();
      void copy.arrayBuffer().then(bytes => writeAsset(key, {
        bytes, type: response.headers.get("Content-Type") ?? "application/octet-stream", used: Date.now()
      })).catch(() => {});
    }
    return response;
  };
  const NativeSocket = globalThis.WebSocket;
  globalThis.WebSocket = class extends NativeSocket {
    constructor(url: string | URL, protocols?: string | string[]) {
      super(url, protocols);
      this.addEventListener("message", event => report({ received: size(event.data) }));
      this.addEventListener("open", () => { if (this.extensions.includes("permessage-deflate")) report({ compressed: 1 }); });
    }
    override send(data: string | Blob | BufferSource): void {
      super.send(data);
      report({ sent: size(data) });
    }
  };
  if (typeof PerformanceObserver !== "undefined") {
    new PerformanceObserver(list => {
      for (const entry of list.getEntries() as PerformanceResourceTiming[]) {
        if (!/^https?:/.test(entry.name)) continue;
        report({ http: entry.transferSize });
      }
    }).observe({ type: "resource", buffered: true });
  }
}
function size(data: unknown): number {
  if (typeof data === "string") return new TextEncoder().encode(data).byteLength;
  if (data instanceof Blob) return data.size;
  if (data instanceof ArrayBuffer || ArrayBuffer.isView(data)) return data.byteLength;
  return 0;
}
