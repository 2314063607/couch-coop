import { afterEach, describe, expect, it, vi } from "vitest";

const blobState = vi.hoisted(() => ({
  resolve: null as null | ((value: string) => void),
  reject: null as null | (() => void),
  resolveCachedImageBlobUrl: vi.fn(),
  assetKeyForUrl: vi.fn((u: string) => (u.includes("?b=") ? "key" : null))
}));

vi.mock("@/custom/cachedImageBlob", () => ({
  assetKeyForUrl: blobState.assetKeyForUrl,
  resolveCachedImageBlobUrl: blobState.resolveCachedImageBlobUrl
}));

import { ensureFontFace, loadMirrorFont } from "@/mirror/fonts";

describe("fonts.ts IndexedDB-backed font loading", () => {
  afterEach(() => {
    document.querySelectorAll("style[data-mirror-fonts]").forEach(el => { el.textContent = ""; });
    vi.clearAllMocks();
  });

  it("never puts a versioned network URL into the live stylesheet and loads only after the blob rule lands", async () => {
    let resolveBlob!: (s: string) => void;
    blobState.resolveCachedImageBlobUrl.mockReturnValue(new Promise<string>(r => { resolveBlob = r; }));
    ensureFontFace("cached-bold-test", "/res/fonts/zhs/big.otf?b=v1", "700", null);

    const sheetBefore = document.querySelector("style[data-mirror-fonts]")?.textContent ?? "";
    expect(sheetBefore).not.toContain("/res/fonts/zhs/big.otf");
    expect(blobState.resolveCachedImageBlobUrl).toHaveBeenCalledWith("/res/fonts/zhs/big.otf?b=v1");

    const fakeFonts = { load: vi.fn(async () => []) } as unknown as FontFaceSet;
    const loadPromise = loadMirrorFont(fakeFonts, '700 20px "cached-bold-test"', "测试", "cached-bold-test");
    await Promise.resolve();
    expect(fakeFonts.load).not.toHaveBeenCalled();

    resolveBlob("blob:font-cached-bold");
    await loadPromise;
    expect(fakeFonts.load).toHaveBeenCalledTimes(1);
    const sheetAfter = document.querySelector("style[data-mirror-fonts]")?.textContent ?? "";
    expect(sheetAfter).toContain('url("blob:font-cached-bold")');
    expect(sheetAfter).not.toContain("big.otf");
  });

  it("keeps synchronous CSS injection for non-versioned URLs", () => {
    ensureFontFace("plain-font-test", "/res/fonts/plain.ttf", "400", null);
    expect(document.querySelector("style[data-mirror-fonts]")?.textContent).toContain('url("/res/fonts/plain.ttf")');
    expect(blobState.resolveCachedImageBlobUrl).not.toHaveBeenCalled();
  });
});
