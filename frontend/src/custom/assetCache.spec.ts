import { describe, expect, it, vi } from "vitest";
import { assetKey, readAsset } from "./assetCache";

describe("persistent resource keys", () => {
  const hash = "a".repeat(64);
  it("reuses identical content across seat routes", () => {
    expect(assetKey(new URL(`http://host/render-stream/first/resources/sha256/${hash}`)))
      .toBe(assetKey(new URL(`http://host/render-stream/second/resources/sha256/${hash}`)));
  });
  it("keeps representations and asset versions separate", () => {
    expect(assetKey(new URL(`http://host/resources/sha256/${hash}?format=basis`)))
      .not.toBe(assetKey(new URL(`http://host/resources/sha256/${hash}`)));
    expect(assetKey(new URL("http://host/res/art?b=one")))
      .not.toBe(assetKey(new URL("http://host/res/art?b=two")));
  });
  it("excludes session state and unversioned assets", () => {
    expect(assetKey(new URL("http://host/session"))).toBeNull();
    expect(assetKey(new URL("http://host/res/art"))).toBeNull();
  });
  it("continues when storage is unavailable", async () => {
    vi.stubGlobal("indexedDB", undefined);
    expect(await readAsset("missing")).toBeUndefined();
    vi.unstubAllGlobals();
  });
});
