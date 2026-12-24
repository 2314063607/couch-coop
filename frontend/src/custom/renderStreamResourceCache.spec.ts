import { createHash } from "node:crypto";
import { beforeEach, describe, expect, it, vi } from "vitest";

import type {
  RenderStreamEndpoint,
  RenderStreamTransport,
  RenderStreamTransportFactory
} from "@scenewire/render-stream-client";
import { withRenderStreamResourceCache } from "@/custom/renderStreamResourceCache";

const cacheMocks = vi.hoisted(() => ({
  assetKey: vi.fn<(url: URL) => string | null>(),
  readAsset: vi.fn<(key: string) => Promise<{ bytes: ArrayBuffer; type: string; used: number } | undefined>>(),
  writeAsset: vi.fn<(key: string, entry: { bytes: ArrayBuffer; type: string; used: number }, strict?: boolean, pin?: boolean) => Promise<void>>()
}));

vi.mock("@/custom/assetCache", () => cacheMocks);

const endpoint: RenderStreamEndpoint = {
  url: "ws://game.test/render-stream",
  resourceBase: "http://game.test",
  token: null,
  protocol: 24
};
const events = { open: vi.fn(), message: vi.fn(), close: vi.fn() };
const sha256 = (bytes: Uint8Array) => createHash("sha256").update(bytes).digest("hex");

function fakeInner() {
  let carrier: RenderStreamTransport["carrier"] = "websocket";
  const inner = {
    get carrier() { return carrier; },
    setCarrier(next: RenderStreamTransport["carrier"]) { carrier = next; },
    send: vi.fn(),
    close: vi.fn(),
    fetchResource: vi.fn<RenderStreamTransport["fetchResource"]>(async () => ({ status: 200, body: new Uint8Array([9]).buffer }))
  };
  return inner;
}

function wrap(inner: ReturnType<typeof fakeInner>): RenderStreamTransport {
  const factory: RenderStreamTransportFactory = () => inner;
  return withRenderStreamResourceCache(factory)(endpoint, "render-stream.24", events);
}

describe("withRenderStreamResourceCache", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    cacheMocks.assetKey.mockImplementation((url) => {
      const hash = /\/resources\/sha256\/([a-f0-9]{64})$/.exec(url.pathname)?.[1];
      return hash ? `sha256/${hash}` : null;
    });
    cacheMocks.readAsset.mockResolvedValue(undefined);
    cacheMocks.writeAsset.mockResolvedValue(undefined);
  });

  it("passes non-cacheable URLs through and keeps live carrier and methods", async () => {
    cacheMocks.assetKey.mockReturnValue(null);
    const inner = fakeInner();
    const wrapped = wrap(inner);
    expect(wrapped.carrier).toBe("websocket");
    inner.setCarrier("webtransport");
    expect(wrapped.carrier).toBe("webtransport");
    wrapped.send("hello");
    wrapped.close(1000, "bye");
    expect(inner.send).toHaveBeenCalledWith("hello");
    expect(inner.close).toHaveBeenCalledWith(1000, "bye");

    const signal = new AbortController().signal;
    const res = await wrapped.fetchResource("/custom/thing", { token: "t", signal, stream: true });
    expect(inner.fetchResource).toHaveBeenCalledExactlyOnceWith("/custom/thing", { token: "t", signal, stream: true });
    expect(res.status).toBe(200);
    expect(cacheMocks.readAsset).not.toHaveBeenCalled();
    expect(cacheMocks.writeAsset).not.toHaveBeenCalled();
  });

  it("serves a cache hit without network, calls progress once, and returns an unshared copy", async () => {
    const bytes = new Uint8Array([1, 2, 3, 4]).buffer;
    const stored = { bytes, type: "application/octet-stream", used: 1 };
    cacheMocks.readAsset.mockResolvedValue(stored);
    const inner = fakeInner();
    const wrapped = wrap(inner);
    const progress = vi.fn();
    const signal = new AbortController().signal;
    const path = `/resources/sha256/${"a".repeat(64)}`;

    const first = await wrapped.fetchResource(path, { token: null, signal, progress });
    expect(cacheMocks.readAsset).toHaveBeenCalledWith(`sha256/${"a".repeat(64)}`);
    expect(cacheMocks.assetKey).toHaveBeenCalledWith(expect.any(URL));
    expect(cacheMocks.assetKey.mock.calls[0][0].href).toBe(`${endpoint.resourceBase}${path}`);
    expect(first.status).toBe(200);
    expect(first.sizeHint).toBe(4);
    expect(new Uint8Array(first.body!)).toEqual(new Uint8Array([1, 2, 3, 4]));
    expect(first.body).not.toBe(bytes);
    new Uint8Array(first.body!).fill(0);
    expect(new Uint8Array(bytes)).toEqual(new Uint8Array([1, 2, 3, 4]));
    expect(progress).toHaveBeenCalledTimes(1);
    expect(inner.fetchResource).not.toHaveBeenCalled();
  });

  it("on miss forces a whole body, verifies sha256, writes a copy back, and returns the original response", async () => {
    const payload = new TextEncoder().encode("stream resource payload").buffer;
    const key = `sha256/${sha256(new Uint8Array(payload))}`;
    cacheMocks.readAsset.mockResolvedValueOnce(undefined).mockResolvedValueOnce({ bytes: payload, type: "application/octet-stream", used: 1 });
    const res = { status: 200, body: payload, stream: null, sizeHint: payload.byteLength };
    const inner = fakeInner();
    inner.fetchResource.mockResolvedValueOnce(res);
    const wrapped = wrap(inner);
    const signal = new AbortController().signal;
    const init = { token: "tok", signal, stream: true };

    const result = await wrapped.fetchResource(`/resources/${key}`, init);
    expect(inner.fetchResource).toHaveBeenCalledExactlyOnceWith(`/resources/${key}`, { ...init, stream: false });
    expect(result).toBe(res);
    expect(result.body).toBe(payload);
    expect(cacheMocks.writeAsset).toHaveBeenCalledTimes(1);
    const [writtenKey, entry, strict, pin] = cacheMocks.writeAsset.mock.calls[0];
    expect(writtenKey).toBe(key);
    expect(strict).toBe(false);
    expect(pin).toBe(false);
    expect(entry.type).toBe("application/octet-stream");
    expect(entry.bytes).not.toBe(payload);
    expect(new Uint8Array(entry.bytes)).toEqual(new Uint8Array(payload));

    await wrapped.fetchResource(`/resources/${key}`, init);
    expect(inner.fetchResource).toHaveBeenCalledTimes(1);
  });

  it("skips the write when sha256 mismatches, status is not 200, or body is null", async () => {
    const payload = new TextEncoder().encode("body").buffer;
    const inner = fakeInner();
    const wrapped = wrap(inner);

    cacheMocks.assetKey.mockReturnValueOnce(`sha256/${"b".repeat(64)}`);
    inner.fetchResource.mockResolvedValueOnce({ status: 200, body: payload });
    expect(await wrapped.fetchResource("/resources/sha256/x", { token: null, signal: new AbortController().signal }))
      .toEqual({ status: 200, body: payload });

    cacheMocks.assetKey.mockReturnValueOnce("sha256/" + sha256(new Uint8Array(payload)));
    inner.fetchResource.mockResolvedValueOnce({ status: 404, body: payload });
    await wrapped.fetchResource("/resources/sha256/x", { token: null, signal: new AbortController().signal });

    cacheMocks.assetKey.mockReturnValueOnce("sha256/" + sha256(new Uint8Array(payload)));
    inner.fetchResource.mockResolvedValueOnce({ status: 200, body: null });
    await wrapped.fetchResource("/resources/sha256/x", { token: null, signal: new AbortController().signal });

    expect(cacheMocks.writeAsset).not.toHaveBeenCalled();
  });

  it("honors abort before and during the IndexedDB read", async () => {
    const controller = new AbortController();
    controller.abort();
    const inner = fakeInner();
    const wrapped = wrap(inner);
    await expect(wrapped.fetchResource(`/resources/sha256/${"a".repeat(64)}`, { token: null, signal: controller.signal }))
      .rejects.toMatchObject({ name: "AbortError" });
    expect(cacheMocks.readAsset).not.toHaveBeenCalled();
    expect(inner.fetchResource).not.toHaveBeenCalled();

    const second = new AbortController();
    cacheMocks.readAsset.mockImplementationOnce(async () => {
      second.abort();
      return { bytes: new Uint8Array([1]).buffer, type: "application/octet-stream", used: 1 };
    });
    const progress = vi.fn();
    await expect(wrapped.fetchResource(`/resources/sha256/${"a".repeat(64)}`, { token: null, signal: second.signal, progress }))
      .rejects.toMatchObject({ name: "AbortError" });
    expect(progress).not.toHaveBeenCalled();
    expect(inner.fetchResource).not.toHaveBeenCalled();
  });
});
