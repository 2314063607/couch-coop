import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const cache = vi.hoisted(() => ({
  readAsset: vi.fn(),
  writeAsset: vi.fn()
}));

vi.mock("./assetCache", async importOriginal => {
  const actual = await importOriginal<typeof import("./assetCache")>();
  return { ...actual, readAsset: cache.readAsset, writeAsset: cache.writeAsset };
});

import {
  getMeasuredRttMs,
  installNetwork,
  isRealtimeSyncMessage,
  NETWORK_RETRY_BASE_DELAY_MS,
  subscribeMeasuredRtt,
  subscribeRealtimeActivity
} from "./network";
import { PRECACHE_REQUEST_HEADER, PRECACHE_REQUEST_VALUE } from "./precacheRequest";

class FakeWebSocket extends EventTarget {
  static OPEN = 1;
  extensions = "";
  constructor(_url: string | URL, _protocols?: string | string[]) { super(); }
  send(_data: string | Blob | BufferSource): void {}
  close(): void {}
}

const originalFetch = globalThis.fetch;
const originalWebSocket = globalThis.WebSocket;
const hash = "a".repeat(64);
let nativeFetch: ReturnType<typeof vi.fn>;

beforeEach(() => {
  cache.readAsset.mockReset().mockResolvedValue(undefined);
  cache.writeAsset.mockReset().mockResolvedValue(undefined);
  nativeFetch = vi.fn();
  globalThis.fetch = nativeFetch as unknown as typeof fetch;
  globalThis.WebSocket = FakeWebSocket as unknown as typeof WebSocket;
  installNetwork(vi.fn());
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  globalThis.WebSocket = originalWebSocket;
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe("resource request single-flight", () => {
  it("shares one network fetch for the same asset key and returns independent response bodies", async () => {
    let resolveFetch!: (response: Response) => void;
    nativeFetch.mockImplementation(() => new Promise<Response>(resolve => { resolveFetch = resolve; }));

    const first = fetch(`http://host/resources/sha256/${hash}`);
    const second = fetch(`http://host/render-stream/seat/resources/sha256/${hash}`);
    await vi.waitFor(() => expect(nativeFetch).toHaveBeenCalledTimes(1));
    resolveFetch(new Response("asset", { status: 200, headers: { "Content-Type": "image/png" } }));
    const responses = await Promise.all([first, second]);

    expect(responses[0]).not.toBe(responses[1]);
    expect(await Promise.all(responses.map(response => response.text()))).toEqual(["asset", "asset"]);
    expect(responses[0].headers.get("Content-Type")).toBe("image/png");
    await vi.waitFor(() => expect(cache.writeAsset).toHaveBeenCalledTimes(1));
    expect(cache.writeAsset).toHaveBeenCalledWith(`sha256/${hash}`, expect.objectContaining({ bytes: expect.any(ArrayBuffer) }));
  });

  it("never persists no-store or degraded spine stand-ins and serves cached responses locally", async () => {
    nativeFetch.mockResolvedValueOnce(new Response("fallback still", {
      status: 200, headers: { "Content-Type": "application/octet-stream", "Cache-Control": "no-store", "X-Spine-Degraded": "1" }
    }));
    const res = await fetch(`http://host/resources/sha256/${hash}`);
    expect(res.headers.get("X-Spine-Degraded")).toBe("1");
    await new Promise(resolve => setTimeout(resolve, 20));
    expect(cache.writeAsset).not.toHaveBeenCalled();

    cache.readAsset.mockResolvedValueOnce({ bytes: new TextEncoder().encode("local").buffer, type: "image/png", used: 1 });
    const hit = await fetch(`http://host/resources/sha256/${hash}`);
    expect(hit.headers.get("Content-Length")).toBe("5");
    expect(await hit.text()).toBe("local");
    expect(nativeFetch).toHaveBeenCalledTimes(1);
  });

  it("aborts only the caller that cancelled and keeps the shared request alive for another waiter", async () => {
    let resolveFetch!: (response: Response) => void;
    let sharedSignal: AbortSignal | undefined;
    nativeFetch.mockImplementation((request: Request) => {
      sharedSignal = request.signal;
      return new Promise<Response>(resolve => { resolveFetch = resolve; });
    });
    const controller = new AbortController();

    const cancelled = fetch(`http://host/resources/sha256/${hash}`, { signal: controller.signal });
    const live = fetch(`http://host/render-stream/seat/resources/sha256/${hash}`);
    await vi.waitFor(() => expect(nativeFetch).toHaveBeenCalledTimes(1));
    controller.abort();
    await expect(cancelled).rejects.toMatchObject({ name: "AbortError" });
    expect(sharedSignal?.aborted).toBe(false);

    resolveFetch(new Response("still live"));
    expect(await (await live).text()).toBe("still live");
  });

  it("shares jittered retries for a transient network failure", async () => {
    vi.useFakeTimers();
    vi.spyOn(Math, "random").mockReturnValue(0);
    let rejectFirst!: (reason: unknown) => void;
    let resolveSecond!: (response: Response) => void;
    nativeFetch
      .mockImplementationOnce(() => new Promise<Response>((_resolve, reject) => { rejectFirst = reject; }))
      .mockImplementationOnce(() => new Promise<Response>(resolve => { resolveSecond = resolve; }));

    const first = fetch(`http://host/resources/sha256/${hash}`);
    const second = fetch(`http://host/render-stream/seat/resources/sha256/${hash}`);
    await vi.advanceTimersByTimeAsync(0);
    expect(nativeFetch).toHaveBeenCalledTimes(1);

    rejectFirst(new TypeError("network dropped"));
    await vi.advanceTimersByTimeAsync(0);
    const minimumDelay = NETWORK_RETRY_BASE_DELAY_MS / 2;
    await vi.advanceTimersByTimeAsync(minimumDelay - 1);
    expect(nativeFetch).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(nativeFetch).toHaveBeenCalledTimes(2);

    resolveSecond(new Response("recovered", { headers: { "Content-Type": "image/png" } }));
    const responses = await Promise.all([first, second]);
    expect(await Promise.all(responses.map(response => response.text()))).toEqual(["recovered", "recovered"]);
    await vi.advanceTimersByTimeAsync(0);
    expect(cache.writeAsset).toHaveBeenCalledTimes(1);
  });

  it.each([502, 503, 504])("retries a transient %i response twice", async status => {
    vi.useFakeTimers();
    nativeFetch
      .mockResolvedValueOnce(new Response("busy", { status }))
      .mockResolvedValueOnce(new Response("busy", { status }))
      .mockResolvedValueOnce(new Response("recovered", { status: 200 }));

    const response = fetch(`http://host/resources/sha256/${hash}`);
    await vi.runAllTimersAsync();
    expect((await response).status).toBe(200);
    expect(nativeFetch).toHaveBeenCalledTimes(3);
  });

  it("stops after two retries and returns the final transient status", async () => {
    vi.useFakeTimers();
    nativeFetch.mockImplementation(async () => new Response("busy", { status: 503 }));

    const response = fetch(`http://host/resources/sha256/${hash}`);
    await vi.runAllTimersAsync();
    expect((await response).status).toBe(503);
    expect(nativeFetch).toHaveBeenCalledTimes(3);
  });

  it("does not retry an AbortError", async () => {
    nativeFetch.mockRejectedValueOnce(new DOMException("request aborted", "AbortError"));

    await expect(fetch(`http://host/resources/sha256/${hash}`)).rejects.toMatchObject({ name: "AbortError" });
    expect(nativeFetch).toHaveBeenCalledTimes(1);
  });

  it("cancels a pending retry immediately", async () => {
    vi.useFakeTimers();
    nativeFetch.mockRejectedValueOnce(new TypeError("network dropped"));
    const controller = new AbortController();

    const request = fetch(`http://host/resources/sha256/${hash}`, { signal: controller.signal });
    const rejection = expect(request).rejects.toMatchObject({ name: "AbortError" });
    await vi.advanceTimersByTimeAsync(0);
    expect(nativeFetch).toHaveBeenCalledTimes(1);

    controller.abort();
    await rejection;
    await vi.runAllTimersAsync();
    expect(nativeFetch).toHaveBeenCalledTimes(1);
  });

  it("rejects after the initial attempt and two retries, then lets a later caller try again", async () => {
    vi.useFakeTimers();
    nativeFetch
      .mockRejectedValueOnce(new TypeError("drop 1"))
      .mockRejectedValueOnce(new TypeError("drop 2"))
      .mockRejectedValueOnce(new TypeError("drop 3"))
      .mockResolvedValueOnce(new Response("recovered"));

    const failed = fetch(`http://host/resources/sha256/${hash}`);
    const rejection = expect(failed).rejects.toThrow("drop 3");
    await vi.runAllTimersAsync();
    await rejection;
    expect(nativeFetch).toHaveBeenCalledTimes(3);

    expect(await (await fetch(`http://host/resources/sha256/${hash}`)).text()).toBe("recovered");
    expect(nativeFetch).toHaveBeenCalledTimes(4);
  });
});

describe("subscribeRealtimeActivity", () => {
  it("fires synchronously on WebSocket message and supports unsubscribe without blocking peers", () => {
    const first = vi.fn(() => { throw new Error("boom"); });
    const second = vi.fn();
    const unsubscribeFirst = subscribeRealtimeActivity(first);
    const unsubscribeSecond = subscribeRealtimeActivity(second);
    try {
      const socket = new WebSocket("ws://host/seat");
      socket.dispatchEvent(new MessageEvent("message", { data: "scene-delta" }));
      expect(first).toHaveBeenCalledTimes(1);
      expect(second).toHaveBeenCalledTimes(1);

      unsubscribeFirst();
      socket.dispatchEvent(new MessageEvent("message", { data: new ArrayBuffer(8) }));
      expect(first).toHaveBeenCalledTimes(1);
      expect(second).toHaveBeenCalledTimes(2);
    } finally {
      unsubscribeFirst();
      unsubscribeSecond();
    }
  });

  it("ignores keepalive and telemetry envelopes but still reports scene/stream work", () => {
    const listener = vi.fn();
    const unsubscribe = subscribeRealtimeActivity(listener);
    try {
      const socket = new WebSocket("ws://host/seat");
      for (const type of ["ping", "pong", "network-report", "client-vitals", "client-diag", "host-access", "session"]) {
        expect(isRealtimeSyncMessage(JSON.stringify({ type, seq: 1 }))).toBe(false);
        socket.dispatchEvent(new MessageEvent("message", { data: JSON.stringify({ type, seq: 1 }) }));
      }
      expect(listener).not.toHaveBeenCalled();

      socket.dispatchEvent(new MessageEvent("message", { data: JSON.stringify({ type: "scene-delta", nodes: [] }) }));
      socket.dispatchEvent(new MessageEvent("message", { data: new ArrayBuffer(8) }));
      socket.dispatchEvent(new MessageEvent("message", { data: "not-json" }));
      expect(listener).toHaveBeenCalledTimes(3);
      expect(isRealtimeSyncMessage(" ")).toBe(false);
    } finally {
      unsubscribe();
    }
  });

  it("fires once per real non-precache cache-key miss, not on hits, shared waiters, or /custom/cache/ URLs", async () => {
    const listener = vi.fn();
    const unsubscribe = subscribeRealtimeActivity(listener);
    try {
      nativeFetch.mockResolvedValue(new Response("asset", { status: 200 }));
      const missUrl = `http://host/resources/sha256/${hash}`;
      const [first, second] = await Promise.all([fetch(missUrl), fetch(missUrl)]);
      await first.text();
      await second.text();
      expect(nativeFetch).toHaveBeenCalledTimes(1);
      expect(listener).toHaveBeenCalledTimes(1);

      // Local IndexedDB hit does not reach originalFetch and must not fire.
      cache.readAsset.mockResolvedValueOnce({ bytes: new TextEncoder().encode("local").buffer, type: "image/png", used: 1 });
      await (await fetch(`http://host/resources/sha256/${hash}?b=other`)).text();
      expect(listener).toHaveBeenCalledTimes(1);

      // Precache-owned /custom/cache/ URLs are excluded even though assetKey recognizes them and misses.
      await (await fetch(`http://host/custom/cache/stream/${hash}`)).text();
      await (await fetch(`http://host/custom/cache/res/${hash}?b=v1`)).text();
      expect(nativeFetch).toHaveBeenCalledTimes(3);
      expect(listener).toHaveBeenCalledTimes(1);
    } finally {
      unsubscribe();
    }
  });

  it("leaves marked precache requests to precache: no realtime activity and no speculative cache write", async () => {
    const listener = vi.fn();
    const unsubscribe = subscribeRealtimeActivity(listener);
    const iconUrl = "http://host/models/characters/IRONCLAD/icon?b=v1";
    try {
      nativeFetch.mockResolvedValueOnce(new Response("icon", { status: 200 }));
      const marked = await fetch(iconUrl, {
        headers: { [PRECACHE_REQUEST_HEADER]: PRECACHE_REQUEST_VALUE }
      });
      expect(await marked.text()).toBe("icon");
      expect(listener).not.toHaveBeenCalled();
      expect(cache.writeAsset).not.toHaveBeenCalled();

      // An ordinary runtime icon miss keeps both signals.
      nativeFetch.mockResolvedValueOnce(new Response("icon", { status: 200 }));
      const live = await fetch(iconUrl);
      expect(await live.text()).toBe("icon");
      expect(listener).toHaveBeenCalledTimes(1);
      await vi.waitFor(() => expect(cache.writeAsset).toHaveBeenCalledTimes(1));
    } finally {
      unsubscribe();
    }
  });

  it("passively measures network RTT from existing ping/pong envelopes without sending probes", () => {
    const socket = new WebSocket("ws://host/host");
    const pong = new MessageEvent("message", { data: JSON.stringify({ type: "pong", t0: 12_345 }) });
    const spy = vi.spyOn(socket, "send");
    const nowSpy = vi.spyOn(performance, "now").mockReturnValueOnce(1_000).mockReturnValueOnce(1_180);
    try {
      socket.send(JSON.stringify({ type: "ping", t0: 12_345 }));
      expect(spy).toHaveBeenCalledTimes(1); // only the game's own ping went out
      socket.dispatchEvent(pong);
      expect(getMeasuredRttMs()).toBe(180);
    } finally {
      nowSpy.mockRestore();
    }
  });

  it("reports changed RTT samples on a dedicated channel, never as realtime activity", () => {
    const socket = new WebSocket("ws://host/host");
    const rttListener = vi.fn();
    const activityListener = vi.fn();
    const unsubscribeRtt = subscribeMeasuredRtt(rttListener);
    const unsubscribeActivity = subscribeRealtimeActivity(activityListener);
    const nowSpy = vi.spyOn(performance, "now")
      .mockReturnValueOnce(1_000).mockReturnValueOnce(1_080)
      .mockReturnValueOnce(2_000).mockReturnValueOnce(2_050)
      .mockReturnValueOnce(3_000).mockReturnValueOnce(3_050);
    try {
      socket.send(JSON.stringify({ type: "ping", t0: 1 }));
      socket.dispatchEvent(new MessageEvent("message", { data: JSON.stringify({ type: "pong", t0: 1 }) }));
      expect(getMeasuredRttMs()).toBe(80);
      expect(rttListener).toHaveBeenCalledTimes(1);

      socket.send(JSON.stringify({ type: "ping", t0: 2 }));
      socket.dispatchEvent(new MessageEvent("message", { data: JSON.stringify({ type: "pong", t0: 2 }) }));
      expect(getMeasuredRttMs()).toBe(50);
      expect(rttListener).toHaveBeenCalledTimes(2);

      // An unchanged sample is not a gate transition.
      socket.send(JSON.stringify({ type: "ping", t0: 3 }));
      socket.dispatchEvent(new MessageEvent("message", { data: JSON.stringify({ type: "pong", t0: 3 }) }));
      expect(getMeasuredRttMs()).toBe(50);
      expect(rttListener).toHaveBeenCalledTimes(2);
      expect(activityListener).not.toHaveBeenCalled();
    } finally {
      unsubscribeRtt();
      unsubscribeActivity();
      nowSpy.mockRestore();
    }
  });
});
