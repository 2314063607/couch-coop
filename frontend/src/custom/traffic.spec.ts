import { afterEach, expect, it, vi } from "vitest";
import type { TrafficDelta } from "./network";

const network = vi.hoisted(() => ({ report: undefined as ((delta: TrafficDelta) => void) | undefined }));
vi.mock("./network", () => ({ installNetwork: (report: (delta: TrafficDelta) => void) => { network.report = report; } }));
afterEach(() => { vi.unstubAllGlobals(); vi.useRealTimers(); vi.resetModules(); });

it("keeps page and renderer-worker lifetime totals after the player's statistics are reset", async () => {
  vi.useFakeTimers();
  let channel: { onmessage?: (event: { data: unknown }) => void };
  vi.stubGlobal("BroadcastChannel", class { constructor() { channel = this; } onmessage?: (event: { data: unknown }) => void; });
  const traffic = await import("./traffic");
  traffic.installTraffic();
  network.report!({ http: 100, received: 200, sent: 30 });
  channel!.onmessage!({ data: { kind: "traffic", delta: { http: 400, received: 500, sent: 60 } } });
  expect(traffic.hostNetworkTotals()).toEqual({ http: 500, received: 700, sent: 90 });
  traffic.resetTraffic();
  expect(traffic.traffic.received).toBe(0);
  expect(traffic.hostNetworkTotals()).toEqual({ http: 500, received: 700, sent: 90 });
  network.report!({ received: 7 });
  expect(traffic.hostNetworkTotals().received).toBe(707);
});
