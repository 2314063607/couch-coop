// In-memory blob: URL layer on top of network.ts's IndexedDB-backed fetch.
//
// Native <img src>, new Image(), CSS background-image and @font-face loads never go through
// window.fetch, so on plain HTTP (no Service Worker) a revisit can hit the network for them even
// when their bytes sit in IndexedDB. Resolving content-addressed asset URLs through
// `globalThis.fetch` (which network.ts wraps with the IndexedDB store) and handing callers a
// `blob:` object URL keeps repeat visits off the HTTP wire. URLs without an `assetKey` are never
// persisted and pass straight through unchanged.

import { assetKey } from "./assetCache";

export const CACHED_IMAGE_BLOB_BUDGET_BYTES = 384 * 1024 * 1024;

type BlobEntry = { blobUrl: string; bytes: number; used: number };

// Lookup index only: evicting an entry drops the index, never the blob URL itself, because live DOM/CSS
// references may still point at that URL. Every created blob URL stays valid until pagehide releases them all.
const blobs = new Map<string, BlobEntry>();
const allBlobUrls = new Set<string>();
const pending = new Map<string, Promise<string>>();
let totalBytes = 0;
let clock = 0;
let budgetBytes = CACHED_IMAGE_BLOB_BUDGET_BYTES;

function releaseAllBlobsOnPageHide(): void {
  for (const blobUrl of allBlobUrls) {
    try { URL.revokeObjectURL(blobUrl); } catch { /* already revoked */ }
  }
  allBlobUrls.clear();
  blobs.clear();
  totalBytes = 0;
}

if (typeof window !== "undefined" && typeof window.addEventListener === "function") {
  window.addEventListener("pagehide", releaseAllBlobsOnPageHide, { once: true });
}

// The logical URL each <img> was most recently asked to show — guards async resolution against
// a later reassignment landing on a reused element.
const desiredImgUrls = new WeakMap<HTMLImageElement, string>();

/** Content-addressed asset key for `rawUrl`, or null when it is not persistently cacheable. */
export function assetKeyForUrl(rawUrl: string): string | null {
  if (!rawUrl || rawUrl.startsWith("data:") || rawUrl.startsWith("blob:")) return null;
  try {
    const base = typeof globalThis.location?.href === "string" ? globalThis.location.href : "http://localhost/";
    const parsed = new URL(rawUrl, base);
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") return null;
    return assetKey(parsed);
  } catch {
    return null;
  }
}

/** Synchronously return an in-memory `blob:` URL for `url`, or null on a miss. */
export function peekCachedImageBlobUrl(url: string): string | null {
  const entry = blobs.get(url);
  if (!entry) return null;
  entry.used = ++clock;
  return entry.blobUrl;
}

function evictIndexOverBudget(): void {
  while (totalBytes > budgetBytes && blobs.size > 1) {
    let oldestKey: string | null = null;
    let oldestUsed = Infinity;
    for (const [candidateKey, entry] of blobs) {
      if (entry.used < oldestUsed) {
        oldestUsed = entry.used;
        oldestKey = candidateKey;
      }
    }
    if (oldestKey === null) break;
    const victim = blobs.get(oldestKey)!;
    blobs.delete(oldestKey);
    totalBytes -= victim.bytes;
  }
}

function storeBlob(key: string, blobUrl: string, byteLength: number): void {
  allBlobUrls.add(blobUrl);
  const existing = blobs.get(key);
  if (existing) {
    totalBytes -= existing.bytes;
  }
  blobs.set(key, { blobUrl, bytes: byteLength, used: ++clock });
  totalBytes += byteLength;
  // Keep at least the newest index entry even if one asset alone exceeds the budget.
  evictIndexOverBudget();
}

/**
 * Resolve `url` to an in-memory `blob:` URL, fetching bytes via `globalThis.fetch` (and therefore
 * through network.ts's IndexedDB cache) on a memory miss. Non-cacheable URLs resolve to themselves.
 * Rejections are not cached, so a later call retries.
 */
export function resolveCachedImageBlobUrl(url: string): Promise<string> {
  if (assetKeyForUrl(url) === null) return Promise.resolve(url);
  const hit = peekCachedImageBlobUrl(url);
  if (hit !== null) return Promise.resolve(hit);
  const inFlight = pending.get(url);
  if (inFlight) return inFlight;

  const task = (async (): Promise<string> => {
    if (typeof URL === "undefined" || typeof URL.createObjectURL !== "function") return url;
    const response = await globalThis.fetch(url);
    if (!response.ok) {
      throw new Error(`Cached asset fetch failed (${response.status}) for ${url}`);
    }
    const bytes = await response.arrayBuffer();
    const type = response.headers.get("Content-Type") || "image/png";
    const blobUrl = URL.createObjectURL(new Blob([bytes], { type }));
    storeBlob(url, blobUrl, bytes.byteLength);
    return blobUrl;
  })();
  const tracked = task.finally(() => {
    if (pending.get(url) === tracked) pending.delete(url);
  });
  pending.set(url, tracked);
  return tracked;
}

/**
 * Point `img` at `url` without issuing a native HTTP request for cacheable asset URLs:
 * non-cacheable URLs assign synchronously; cached blobs assign synchronously; an uncached blob
 * keeps the element's current `src` until resolution lands (only if it is still the requested url).
 */
export function setCachedImageSrc(img: HTMLImageElement, url: string, onReady?: () => void): void {
  desiredImgUrls.set(img, url);
  if (assetKeyForUrl(url) === null) {
    img.src = url;
    return;
  }
  const hit = peekCachedImageBlobUrl(url);
  if (hit !== null) {
    img.src = hit;
    return;
  }
  void resolveCachedImageBlobUrl(url).then((resolved) => {
    if (desiredImgUrls.get(img) !== url) return;
    img.src = resolved;
    onReady?.();
  }, () => {
    // Leave any prior image in place on failure; pending is cleared so a later set can retry.
  });
}

const CSS_URL_RE = /url\(\s*(?:"([^"]*)"|'([^']*)'|([^)]*))\s*\)/g;

/** Cacheable http/relative URLs inside `css` that are not in the in-memory blob map yet. */
export function pendingCssAssetUrls(css: string): string[] {
  const found: string[] = [];
  const seen = new Set<string>();
  for (const match of css.matchAll(CSS_URL_RE)) {
    const raw = (match[1] ?? match[2] ?? match[3] ?? "").trim();
    if (!raw || seen.has(raw)) continue;
    if (assetKeyForUrl(raw) === null || peekCachedImageBlobUrl(raw) !== null) continue;
    seen.add(raw);
    found.push(raw);
  }
  return found;
}

/**
 * Rewrite `url(...)` references whose bytes already have an in-memory `blob:` URL to point at that
 * blob URL. Unresolved cacheable URLs are left untouched and kicked off for caching so a later pass
 * (or a follow-up callback) can swap them to blobs.
 */
export function rewriteCssUrlsWithBlobs(css: string): string {
  if (!css || !css.includes("url(")) return css;
  return css.replace(CSS_URL_RE, (whole: string, dq?: string, sq?: string, bare?: string) => {
    const raw = (dq ?? sq ?? bare ?? "").trim();
    if (!raw || assetKeyForUrl(raw) === null) return whole;
    const hit = peekCachedImageBlobUrl(raw);
    if (hit !== null) return `url("${hit}")`;
    void resolveCachedImageBlobUrl(raw).catch(() => {});
    return whole;
  });
}

const cssWriteTokens = new WeakMap<HTMLElement, Map<string, object>>();

/**
 * Write `el.style[prop]` with in-memory blob URLs substituted, and once any remaining cacheable
 * URLs resolve update just that CSS property again — provided nothing else wrote a different
 * logical `value` to the property in the meantime.
 */
export function applyCssPropertyWithBlobs(
  el: HTMLElement,
  prop: "backgroundImage" | "borderImageSource",
  value: string,
): void {
  el.style[prop] = rewriteCssUrlsWithBlobs(value);
  const missing = pendingCssAssetUrls(value);
  if (missing.length === 0) return;
  const token = {};
  let byProp = cssWriteTokens.get(el);
  if (!byProp) { byProp = new Map(); cssWriteTokens.set(el, byProp); }
  byProp.set(prop, token);
  void Promise.all(missing.map(url => resolveCachedImageBlobUrl(url).catch(() => null))).then(() => {
    if (byProp.get(prop) !== token) return;
    el.style[prop] = rewriteCssUrlsWithBlobs(value);
  });
}

// --- test seams (never called in production) -----------------------------------------------------------------

export function __clearCachedImageBlobsForTest(): void {
  blobs.clear();
  pending.clear();
  totalBytes = 0;
  clock = 0;
  budgetBytes = CACHED_IMAGE_BLOB_BUDGET_BYTES;
}

export function __setCachedImageBlobBudgetForTest(bytes: number): void {
  budgetBytes = bytes;
  evictIndexOverBudget();
}
