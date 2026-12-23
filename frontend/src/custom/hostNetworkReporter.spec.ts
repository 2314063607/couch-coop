import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { attachHostNetworkReporter } from "./hostNetworkReporter";

class Socket extends EventTarget {
  readyState = 1;
  sent: Record<string, any>[] = [];
  send(data: string): void { this.sent.push(JSON.parse(data)); }
  receive(data: unknown): void { this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify(data) })); }
}
class Page extends EventTarget { hidden = false; }
let socket: Socket;
let page: Page;
let stop: () => void;
beforeEach(() => {
  vi.useFakeTimers();
  socket = new Socket(); page = new Page();
  stop = attachHostNetworkReporter(socket as unknown as WebSocket,
    () => ({ http: 1000, received: 2000, sent: 300 }), page);
});
afterEach(() => { stop(); vi.useRealTimers(); });
const reports = () => socket.sent.filter(value => value.type === "network-report");
const pings = () => socket.sent.filter(value => value.type === "ping");

describe("host network reporting", () => {
  it("stays silent on older servers and negotiates only once, including large sessions", () => {
    socket.receive({ type: "session" }); vi.advanceTimersByTime(15000);
    expect(socket.sent).toHaveLength(0);
    socket.receive({ type: "session", hostNetworkMonitor: true, players: "x".repeat(5000) });
    socket.receive({ type: "session", hostNetworkMonitor: true });
    vi.advanceTimersByTime(5000);
    expect(reports()).toHaveLength(1); expect(pings()).toHaveLength(1);
    expect(reports()[0]).toMatchObject({ http: 1000, received: 2000, sent: 300, samples: 0, missed: 0 });
    expect(reports()[0].page).toMatch(/^[a-f0-9]{32}$/);
  });

  it("measures matching network echoes without accepting unrelated or main-thread pongs", () => {
    socket.receive({ type: "session", hostNetworkMonitor: true }); vi.advanceTimersByTime(5000);
    const { t0 } = pings()[0]; vi.advanceTimersByTime(80);
    socket.receive({ type: "pong", t0: -1 });
    socket.receive({ type: "pong", t0, mainThread: true });
    socket.receive({ type: "pong", t0 }); vi.advanceTimersByTime(4920);
    expect(reports()[1]).toMatchObject({ samples: 1, missed: 0, rtt: 80 });
  });

  it("counts one timeout after ten seconds, ignores late replies and bounds the history", () => {
    socket.receive({ type: "session", hostNetworkMonitor: true }); vi.advanceTimersByTime(5000);
    const old = pings()[0].t0;
    vi.advanceTimersByTime(10000);
    expect(reports().at(-1)).toMatchObject({ samples: 1, missed: 1, rtt: null });
    socket.receive({ type: "pong", t0: old });
    vi.advanceTimersByTime(600000);
    expect(reports().at(-1)).toMatchObject({ samples: 60, missed: 60 });
  });

  it("does not treat background suspension as packet loss and stops on disconnect", () => {
    socket.receive({ type: "session", hostNetworkMonitor: true }); vi.advanceTimersByTime(5000);
    page.hidden = true; page.dispatchEvent(new Event("visibilitychange")); vi.advanceTimersByTime(30000);
    expect(reports()).toHaveLength(1);
    page.hidden = false; page.dispatchEvent(new Event("visibilitychange")); vi.advanceTimersByTime(5000);
    expect(reports().at(-1)).toMatchObject({ samples: 0, missed: 0 });
    socket.dispatchEvent(new Event("close")); const count = socket.sent.length;
    vi.advanceTimersByTime(30000); expect(socket.sent).toHaveLength(count);
    expect(vi.getTimerCount()).toBe(0);
  });

  it("keeps telemetry below 300 application bytes per healthy five-second cycle", () => {
    socket.receive({ type: "session", hostNetworkMonitor: true }); vi.advanceTimersByTime(5000);
    const outbound = socket.sent.reduce((n, value) => n + new TextEncoder().encode(JSON.stringify(value)).length, 0);
    const pong = JSON.stringify({ type: "pong", t0: pings()[0].t0 });
    expect(outbound + pong.length).toBeLessThan(300);
  });
});
