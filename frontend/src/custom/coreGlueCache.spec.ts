import { afterEach, describe, expect, it, vi } from "vitest";
import { __clearCoreGlueCacheForTest, resolveCoreGlueBlobUrl } from "./coreGlueCache";

describe("coreGlueCache", () => {
  afterEach(() => {
    __clearCoreGlueCacheForTest();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("keeps unversioned or test URLs unchanged without fetching", async () => {
    const fetcher = vi.fn();
    vi.stubGlobal("fetch", fetcher);
    expect(await resolveCoreGlueBlobUrl("/g.js")).toBe("/g.js");
    expect(fetcher).not.toHaveBeenCalled();
  });

  it("reads build-qualified glue once through fetch and reuses one stable blob URL", async () => {
    const source = "export const RENDER_STREAM_CLIENT_GLUE = 1;\n" + "// pad\n".repeat(40) + "export default () => ({});\n";
    const fetcher = vi.fn(async () => new Response(source, { status: 200 }));
    vi.stubGlobal("fetch", fetcher);
    vi.spyOn(URL, "createObjectURL").mockReturnValue("blob:http://host/glue-1");
    const url = "http://host/app/render-stream/rs_gsw_wasm_client.js?build=abc123";
    const first = resolveCoreGlueBlobUrl(url);
    const second = resolveCoreGlueBlobUrl(url);
    expect(await first).toBe("blob:http://host/glue-1");
    expect(await second).toBe("blob:http://host/glue-1");
    expect(fetcher).toHaveBeenCalledTimes(1);
  });

  it("rejects non-glue responses and allows retrying after failure", async () => {
    const fetcher = vi.fn()
      .mockResolvedValueOnce(new Response("<html>" + "bad gateway".repeat(30) + "</html>", { status: 200 }))
      .mockResolvedValueOnce(new Response("export const RENDER_STREAM_CLIENT_GLUE = 1;\n" + "x".repeat(400), { status: 200 }));
    vi.stubGlobal("fetch", fetcher);
    vi.spyOn(URL, "createObjectURL").mockReturnValue("blob:http://host/glue-2");
    const url = "http://host/app/render-stream/rs_gsw_wasm_client.js?build=def456";
    await expect(resolveCoreGlueBlobUrl(url)).rejects.toThrow("not factory glue");
    expect(await resolveCoreGlueBlobUrl(url)).toBe("blob:http://host/glue-2");
    expect(fetcher).toHaveBeenCalledTimes(2);
  });
});
