import { describe, expect, it, vi } from "vitest";

import { renderStreamCoreConfig } from "@/mirror/renderStreamCore";

const status = vi.hoisted(() => ({
  expectedTree: "0ccb21bb561c",
  problem: null,
  textureTranscoderAvailable: false
}));
vi.mock("virtual:couch-render-stream-core", () => ({ default: status }));

describe("renderStreamCoreConfig", () => {
  it.each([false, true])("sets build-versioned URLs (and a transcoder only when served: %s)", (available) => {
    status.textureTranscoderAvailable = available;
    const config = renderStreamCoreConfig();
    expect(config.problem).toBeNull();
    expect(config.core).not.toBeNull();
    const build = status.expectedTree;
    const versioned = (path: string, name: string) => {
      const url = new URL(path);
      expect(url.pathname.endsWith(`/app/render-stream/${name}`)).toBe(true);
      expect([...url.searchParams.entries()]).toEqual([["build", build]]);
      return url.href;
    };
    expect(config.core).toEqual({
      glueUrl: versioned(config.core!.glueUrl, "rs_gsw_wasm_client.js"),
      wasmUrl: versioned(config.core!.wasmUrl, "rs_gsw_wasm_bg.wasm"),
      buildUrl: versioned(config.core!.buildUrl!, "core-build"),
      expectedTree: build
    });
    for (const url of [config.core!.glueUrl, config.core!.wasmUrl, config.core!.buildUrl!]) {
      expect(new URL(url).searchParams.get("build")).toBe(build);
    }
    if (available) {
      expect(config.textureTranscoder).toEqual({
        wasmUrl: versioned(config.textureTranscoder!.wasmUrl, "basis_transcoder.wasm"),
        workerUrl: versioned(config.textureTranscoder!.workerUrl!, "basis-worker.js")
      });
    } else {
      expect(config).not.toHaveProperty("textureTranscoder");
    }
  });
});
