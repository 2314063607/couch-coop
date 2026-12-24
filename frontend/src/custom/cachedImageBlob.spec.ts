import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import {
  __clearCachedImageBlobsForTest,
  __setCachedImageBlobBudgetForTest,
  assetKeyForUrl,
  peekCachedImageBlobUrl,
  pendingCssAssetUrls,
  resolveCachedImageBlobUrl,
  rewriteCssUrlsWithBlobs,
  setCachedImageSrc,
} from "./cachedImageBlob";

const ASSET_A = "/res/images/cached-blob-a.png?b=build1";
const ASSET_B = "/res/images/cached-blob-b.png?b=build1";

function makeResponse(bytes: Uint8Array, init?: { status?: number; type?: string }): Response {
  const headers = new Headers();
  if (init?.type !== undefined) headers.set("Content-Type", init.type);
  return new Response(bytes.buffer as ArrayBuffer, { status: init?.status ?? 200, headers });
}

let nextBlobId = 0;
let revoked: string[] = [];
let createdBlobs: Blob[] = [];
const originalCreate = Object.getOwnPropertyDescriptor(URL, "createObjectURL");
const originalRevoke = Object.getOwnPropertyDescriptor(URL, "revokeObjectURL");

beforeEach(() => {
  nextBlobId = 0;
  revoked = [];
  createdBlobs = [];
  __clearCachedImageBlobsForTest();
  Object.defineProperty(URL, "createObjectURL", {
    configurable: true,
    value: (blob: Blob) => { createdBlobs.push(blob); return `blob:mock-${++nextBlobId}`; },
  });
  Object.defineProperty(URL, "revokeObjectURL", {
    configurable: true,
    value: (url: string) => { revoked.push(url); },
  });
});

afterEach(() => {
  __clearCachedImageBlobsForTest();
  if (originalCreate) Object.defineProperty(URL, "createObjectURL", originalCreate);
  else delete (URL as unknown as Record<string, unknown>).createObjectURL;
  if (originalRevoke) Object.defineProperty(URL, "revokeObjectURL", originalRevoke);
  else delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("resolveCachedImageBlobUrl", () => {
  it("passes non-assetKey URLs through without fetching or creating blobs", async () => {
    const fetchSpy = vi.fn();
    vi.stubGlobal("fetch", fetchSpy);
    await expect(resolveCachedImageBlobUrl("/res/images/no-build.png")).resolves.toBe("/res/images/no-build.png");
    await expect(resolveCachedImageBlobUrl("blob:already")).resolves.toBe("blob:already");
    expect(fetchSpy).not.toHaveBeenCalled();
    expect(createdBlobs).toHaveLength(0);
  });

  it("fetches cacheable bytes once, builds a typed Blob, and serves later calls from memory", async () => {
    const fetchSpy = vi.fn(async () => makeResponse(new Uint8Array([1, 2, 3]), { type: "image/webp" }));
    vi.stubGlobal("fetch", fetchSpy);
    expect(peekCachedImageBlobUrl(ASSET_A)).toBeNull();

    const first = await resolveCachedImageBlobUrl(ASSET_A);
    expect(first).toBe("blob:mock-1");
    expect(fetchSpy).toHaveBeenCalledTimes(1);
    expect(createdBlobs[0].type).toBe("image/webp");
    expect(createdBlobs[0].size).toBe(3);
    expect(peekCachedImageBlobUrl(ASSET_A)).toBe(first);
    await expect(resolveCachedImageBlobUrl(ASSET_A)).resolves.toBe(first);
    expect(fetchSpy).toHaveBeenCalledTimes(1);
  });

  it("defaults Content-Type to image/png when the response header is absent", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => makeResponse(new Uint8Array([9]))));
    await resolveCachedImageBlobUrl(ASSET_A);
    expect(createdBlobs[0].type).toBe("image/png");
  });

  it("coalesces concurrent requests into one fetch and one blob URL", async () => {
    let release!: (r: Response) => void;
    const gate = new Promise<Response>(resolve => { release = resolve; });
    const fetchSpy = vi.fn(() => gate);
    vi.stubGlobal("fetch", fetchSpy);
    const p1 = resolveCachedImageBlobUrl(ASSET_A);
    const p2 = resolveCachedImageBlobUrl(ASSET_A);
    expect(p1).toBe(p2);
    release(makeResponse(new Uint8Array([4, 5])));
    const [u1, u2] = await Promise.all([p1, p2]);
    expect(u1).toBe(u2);
    expect(fetchSpy).toHaveBeenCalledTimes(1);
  });

  it("rejects on !response.ok, clears pending, and allows a later retry to succeed", async () => {
    const fetchSpy = vi.fn()
      .mockResolvedValueOnce(makeResponse(new Uint8Array(0), { status: 404 }))
      .mockResolvedValueOnce(makeResponse(new Uint8Array([7])));
    vi.stubGlobal("fetch", fetchSpy);
    await expect(resolveCachedImageBlobUrl(ASSET_A)).rejects.toThrow(/404/);
    expect(peekCachedImageBlobUrl(ASSET_A)).toBeNull();
    await expect(resolveCachedImageBlobUrl(ASSET_A)).resolves.toBe("blob:mock-1");
    expect(fetchSpy).toHaveBeenCalledTimes(2);
  });

  it("evicts over-budget lookup index entries without ever revoking delivered blob URLs", async () => {
    const fetchSpy = vi.fn(async () => makeResponse(new Uint8Array(60)));
    vi.stubGlobal("fetch", fetchSpy);
    const a = await resolveCachedImageBlobUrl(ASSET_A);
    const b = await resolveCachedImageBlobUrl(ASSET_B);
    const img = document.createElement("img");
    img.src = a;

    __setCachedImageBlobBudgetForTest(120); // three 60-byte entries exceed 120 -> only oldest evicted
    const cUrl = "/res/images/cached-blob-c.png?b=build1";
    await resolveCachedImageBlobUrl(cUrl);
    expect(peekCachedImageBlobUrl(ASSET_A)).toBeNull();
    expect(revoked).not.toContain(a);
    expect(revoked).not.toContain(b);
    expect(peekCachedImageBlobUrl(cUrl)).not.toBeNull();
    expect(img.src).toBe(a);

    // A later miss for the evicted logical URL re-fetches a FRESH blob URL and leaves the old one live.
    const aAgain = await resolveCachedImageBlobUrl(ASSET_A);
    expect(aAgain).not.toBe(a);
    expect(aAgain).toMatch(/^blob:/);
    expect(fetchSpy).toHaveBeenCalledTimes(4);
    expect(peekCachedImageBlobUrl(ASSET_A)).toBe(aAgain);
    expect(revoked).toHaveLength(0);
  });
});

describe("setCachedImageSrc", () => {
  it("assigns non-cacheable URLs synchronously", () => {
    const img = document.createElement("img");
    setCachedImageSrc(img, "/plain.png");
    expect(img.getAttribute("src")).toBe("/plain.png");
  });

  it("never assigns the logical URL first on a cold cacheable load, and drops stale resolutions", async () => {
    let releaseA!: (r: Response) => void;
    const gateA = new Promise<Response>(r => { releaseA = r; });
    vi.stubGlobal("fetch", vi.fn((url: string) => url === ASSET_A ? gateA : Promise.resolve(makeResponse(new Uint8Array([1])))));
    const img = document.createElement("img");
    const readyA = vi.fn();
    const readyB = vi.fn();
    setCachedImageSrc(img, ASSET_A, readyA);
    expect(img.getAttribute("src")).toBeNull(); // did not trigger a native request for ASSET_A

    setCachedImageSrc(img, ASSET_B, readyB);
    await vi.waitFor(() => expect(img.src).toContain("blob:mock-1"));
    expect(readyB).toHaveBeenCalledTimes(1);

    releaseA(makeResponse(new Uint8Array([2])));
    await gateA;
    await Promise.resolve();
    await Promise.resolve();
    expect(img.src).toContain("blob:mock-1"); // ASSET_A resolved late; must not clobber B
    expect(readyA).not.toHaveBeenCalled();
  });

  it("sets an already-cached blob synchronously", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => makeResponse(new Uint8Array([1]))));
    const blobUrl = await resolveCachedImageBlobUrl(ASSET_A);
    const img = document.createElement("img");
    setCachedImageSrc(img, ASSET_A);
    expect(img.src).toBe(blobUrl);
  });
});

describe("rewriteCssUrlsWithBlobs", () => {
  it("replaces cached urls, keeps uncached ones verbatim and warms them, and ignores non-asset urls", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => makeResponse(new Uint8Array([1]))));
    const cached = await resolveCachedImageBlobUrl(ASSET_A);
    const css = `url("${cached}") url('${ASSET_B}') url(${ASSET_A}) url("/res/none.png")`;
    const out = rewriteCssUrlsWithBlobs(css);
    expect(out).toContain(`url("${cached}")`);
    expect(out).toContain(`url('${ASSET_B}')`); // not resolved at rewrite time -> untouched
    expect(out).toContain('url("/res/none.png")');
    expect(pendingCssAssetUrls(css)).toEqual([ASSET_B]);
    await vi.waitFor(() => expect(peekCachedImageBlobUrl(ASSET_B)).not.toBeNull());
    expect(rewriteCssUrlsWithBlobs(`url('${ASSET_B}')`)).toContain("blob:mock-2");
  });

  it("assetKeyForUrl resolves relative asset urls", () => {
    expect(assetKeyForUrl(ASSET_A)).not.toBeNull();
    expect(assetKeyForUrl("/res/no-version.png")).toBeNull();
  });
});

// Kept last: pagehide is a once-listener for the whole page lifetime.
describe("pagehide blob release", () => {
  it("revokes every created blob URL only on pagehide", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => makeResponse(new Uint8Array([1, 2]))));
    const a = await resolveCachedImageBlobUrl(ASSET_A);
    const b = await resolveCachedImageBlobUrl(ASSET_B);
    expect(revoked).toHaveLength(0);

    window.dispatchEvent(new Event("pagehide"));

    expect(revoked).toEqual(expect.arrayContaining([a, b]));
    expect(peekCachedImageBlobUrl(ASSET_A)).toBeNull();
  });
});
