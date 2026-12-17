import { describe, expect, it, vi } from "vitest";
import { assetKey, readAsset } from "./assetCache";
import { createHash } from "node:crypto";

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
  it("matches a bulk catalog entry to the original classic URL", () => {
    const hash = createHash("sha256").update("res://images/图片.png|format=png").digest("hex");
    expect(assetKey(new URL("http://host/res/images/%E5%9B%BE%E7%89%87.png?format=png&b=version")))
      .toBe(assetKey(new URL(`http://host/custom/cache/res/${hash}?b=version`)));
  });
  it("continues when storage is unavailable", async () => {
    vi.stubGlobal("indexedDB", undefined);
    expect(await readAsset("missing")).toBeUndefined();
    vi.unstubAllGlobals();
  });
});
