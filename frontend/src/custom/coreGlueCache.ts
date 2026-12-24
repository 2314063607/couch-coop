// Loads the self-contained render-stream factory glue through the persistent IndexedDB cache and exposes it as a
// stable per-page blob: module URL. `loader.ts` runs `import(glueUrl)` and caches the factory by URL; a blob URL
// serves identically after a browser HTTP-cache wipe and avoids native module-fetch revalidation on weak links.
import { assetKey } from "./assetCache";

const resolved = new Map<string, string>();
const pending = new Map<string, Promise<string>>();
const created = new Set<string>();

export async function resolveCoreGlueBlobUrl(glueUrl: string): Promise<string> {
  let parsed: URL;
  try { parsed = new URL(glueUrl, globalThis.location?.href ?? "http://localhost/"); }
  catch { return glueUrl; }
  if (!assetKey(parsed)) return glueUrl;

  const key = parsed.href;
  const ready = resolved.get(key);
  if (ready) return ready;
  const inFlight = pending.get(key);
  if (inFlight) return inFlight;

  const task = (async () => {
    const response = await globalThis.fetch(key);
    if (!response.ok) throw new Error(`glue fetch failed: HTTP ${response.status}`);
    const bytes = await response.arrayBuffer();
    if (bytes.byteLength < 256) throw new Error("glue response too small");
    // The factory file exports RENDER_STREAM_CLIENT_GLUE near its top; this rejects HTML/error pages cached by accident.
    const head = new TextDecoder().decode(bytes.slice(0, 4096));
    if (!head.includes("RENDER_STREAM_CLIENT_GLUE")) throw new Error("response is not factory glue");
    const blobUrl = URL.createObjectURL(new Blob([bytes], { type: "text/javascript" }));
    created.add(blobUrl);
    resolved.set(key, blobUrl);
    return blobUrl;
  })().finally(() => { pending.delete(key); });

  pending.set(key, task);
  return task;
}

export function __clearCoreGlueCacheForTest(): void {
  for (const url of created) URL.revokeObjectURL(url);
  created.clear();
  resolved.clear();
  pending.clear();
}
