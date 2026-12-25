import { mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { nextTick } from "vue";

import MirrorApp from "@/mirror/MirrorApp.vue";
import { __resetComposerForTest } from "@/i18n";
import { connectMirrorClient } from "@/mirror/mirrorClient";

// Close 4001 / "seat-superseded": the server retired THIS session's host socket because a newer session owns
// the seat now. The page must latch off every automatic rejoin / hold / reconnect path (so an old page cannot
// steal the seat back when SL or routing recovery arrives) while keeping the picker live for a MANUAL join.

class MockWebSocket extends EventTarget {
  static OPEN = 1;
  static instances: MockWebSocket[] = [];
  static blocked: string[] = [];
  readyState = MockWebSocket.OPEN;
  sent: unknown[] = [];
  url: string;

  constructor(url: string) {
    super();
    this.url = url;
    MockWebSocket.instances.push(this);
    const refused = MockWebSocket.blocked.some((fragment) => url.includes(fragment));
    queueMicrotask(() => {
      if (!refused) {
        this.dispatchEvent(new Event("open"));
        return;
      }
      this.readyState = 3;
      this.dispatchEvent(new Event("error"));
    });
  }

  send(data: string) {
    const parsed = JSON.parse(data) as Record<string, unknown>;
    this.sent.push(parsed);
    // A live server answers every ping with a pong so idle/wake probes never kill a healthy socket.
    if (parsed.type === "ping" && typeof parsed.t0 === "number") {
      const t0 = parsed.t0;
      queueMicrotask(() => {
        if (this.readyState === MockWebSocket.OPEN) this.emit({ type: "pong", t0 });
      });
    }
  }

  close() {
    if (this.readyState === 3) return;
    this.readyState = 3;
    this.dispatchEvent(new CloseEvent("close", { code: 1000, reason: "", wasClean: true }));
  }

  closeSuperseded() {
    this.readyState = 3;
    this.dispatchEvent(new CloseEvent("close", { code: 4001, reason: "seat-superseded", wasClean: true }));
  }

  failTransport() {
    this.dispatchEvent(new Event("error"));
  }

  emit(data: unknown) {
    this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify(data) }));
  }

  sentOfType(type: string): Record<string, unknown>[] {
    return this.sent.filter((m): m is Record<string, unknown> => (m as { type?: unknown }).type === type);
  }
}

const SEAT_PORT = 14000;

function sessionMessage(over: Record<string, unknown> = {}) {
  return {
    type: "session",
    session: { name: null, status: "unassigned", joined: false, playerId: null, connectionCount: 0 },
    players: [
      { playerId: "p:1", name: "Hosty", isHost: true, isRunPlayer: true, connectionCount: 1, disconnected: false, isLocal: false, netId: null, isMirrorSeat: false, seatStatus: "ready", seatStatusReason: null, characterId: null },
      { playerId: "p:1003", name: "Alice", isHost: false, isRunPlayer: true, connectionCount: 0, disconnected: false, isLocal: false, netId: 1003, isMirrorSeat: true, seatStatus: "ready", seatStatusReason: null, characterId: null }
    ],
    screen: { kind: "run", type: "Run", title: "Run", mirrorMode: "mp-run" },
    hostName: "host",
    hostAccess: { allowed: true, reason: "allowed", generation: 0 },
    scrollAction: true,
    connectionAttemptId: "attempt-1",
    ...over
  };
}

describe("mirrorClient supersede close info", () => {
  let realWebSocket: unknown;

  beforeEach(() => {
    MockWebSocket.instances = [];
    MockWebSocket.blocked = [];
    realWebSocket = globalThis.WebSocket;
    (globalThis as unknown as { WebSocket: unknown }).WebSocket = MockWebSocket;
  });

  afterEach(() => {
    (globalThis as unknown as { WebSocket: unknown }).WebSocket = realWebSocket;
  });

  it("records lastCloseInfo on 4001 close and leaves it unset on manual close()", () => {
    const client = connectMirrorClient({
      WebSocketCtor: MockWebSocket as unknown as typeof WebSocket,
      location: { href: "http://localhost/", protocol: "http:" }
    });
    const socket = MockWebSocket.instances[0];
    expect(client.lastCloseInfo).toBeUndefined();
    socket.closeSuperseded();
    expect(client.lastCloseInfo).toEqual({ code: 4001, reason: "seat-superseded" });
    expect(client.status).toBe("disconnected");

    const manual = connectMirrorClient({
      WebSocketCtor: MockWebSocket as unknown as typeof WebSocket,
      location: { href: "http://localhost/", protocol: "http:" }
    });
    const manualSocket = MockWebSocket.instances[1];
    manual.close();
    manualSocket.close();
    expect(manual.lastCloseInfo).toBeUndefined();
  });
});

describe("MirrorApp superseded session latch", () => {
  let realWebSocket: unknown;
  let app: ReturnType<typeof mount> | null = null;

  const settle = async () => {
    await Promise.resolve();
    await Promise.resolve();
    await nextTick();
  };

  const hostSockets = () => MockWebSocket.instances.filter((s) => !s.url.includes(`:${SEAT_PORT}`));
  const seatSockets = () => MockWebSocket.instances.filter((s) => s.url.includes(`:${SEAT_PORT}`));
  const initialHostSocket = () => hostSockets()[0];

  beforeEach(() => {
    __resetComposerForTest();
    window.history.replaceState(null, "", "/");
    globalThis.sessionStorage?.clear();
    MockWebSocket.instances = [];
    MockWebSocket.blocked = [];
    realWebSocket = globalThis.WebSocket;
    (globalThis as unknown as { WebSocket: unknown }).WebSocket = MockWebSocket;
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
  });

  afterEach(() => {
    app?.unmount();
    app = null;
    vi.useRealTimers();
    (globalThis as unknown as { WebSocket: unknown }).WebSocket = realWebSocket;
    __resetComposerForTest();
  });

  it("stops holdSeatView, reconnectToHost and auto-rejoin when a superseded host socket closes (with ?name=)", async () => {
    window.history.replaceState(null, "", "/?name=Alice");
    app = mount(MirrorApp);
    await settle();

    // Auto-join fires once from ?name=Alice.
    initialHostSocket().emit(sessionMessage());
    await settle();
    expect(initialHostSocket().sentOfType("join")).toHaveLength(1);

    // Seat redirect whose socket never opens: holdSeatView arms its retry ladder.
    MockWebSocket.blocked = [`:${SEAT_PORT}`];
    initialHostSocket().emit(sessionMessage({ headlessMirrorPort: SEAT_PORT }));
    await settle();
    expect(seatSockets()).toHaveLength(1);
    expect(app.find('[data-testid="mirror-spinner"]').exists()).toBe(true);

    // Server retires the old session's host coordination socket with 4001.
    initialHostSocket().closeSuperseded();
    await settle();

    // Let every backoff timer (hold retry, reconnectToHost ladder) fire many times over, stepping in small
    // slices so ping/pong microtasks drain between timer callbacks like a live loop.
    for (let i = 0; i < 60; i++) {
      vi.advanceTimersByTime(500);
      await settle();
    }

    // Exactly ONE new host socket was opened: the display-only picker connection. No reconnect loop.
    expect(hostSockets()).toHaveLength(2);
    const displayHost = hostSockets()[1];
    displayHost.emit(sessionMessage());
    await settle();
    expect(displayHost.sentOfType("join")).toHaveLength(0);
    expect(seatSockets()).toHaveLength(1); // no more holdSeatView attempts either
    expect(app.find('[data-testid="mirror-join-message"]').text()).toContain("已被新会话取代");
    expect(app.find('[data-testid="player-picker"]').exists()).toBe(true);
  });

  it("unlocks ONLY on manual submitJoin and then joins and redirects normally", async () => {
    const mounted = mount(MirrorApp);
    app = mounted;
    await settle();
    initialHostSocket().emit(sessionMessage());
    await settle();
    await mounted.findAll('[data-testid="player-picker"] button')[1].trigger("click");
    await settle();
    initialHostSocket().emit(sessionMessage({ headlessMirrorPort: SEAT_PORT }));
    await settle();
    expect(seatSockets()).toHaveLength(1);

    // Active seat view drops because server closed host coordination socket (seat socket still open here).
    initialHostSocket().closeSuperseded();
    await settle();

    for (let i = 0; i < 40; i++) {
      vi.advanceTimersByTime(500);
      await settle();
    }
    expect(hostSockets()).toHaveLength(2);
    const displayHost = hostSockets()[1];
    displayHost.emit(sessionMessage());
    await settle();
    expect(displayHost.sentOfType("join")).toHaveLength(0);
    expect(mounted.find('[data-testid="mirror-join-message"]').text()).toContain("已被新会话取代");

    // Manual tap on Alice's row unlocks and sends a real join on the live host socket.
    const aliceButton = mounted.findAll('[data-testid="player-picker"] button').find((b) => b.text().includes("Alice"));
    expect(aliceButton).toBeDefined();
    await aliceButton!.trigger("click");
    await settle();

    expect(displayHost.sentOfType("join")).toEqual([
      expect.objectContaining({ name: "Alice", playerId: "p:1003" })
    ]);
    expect(mounted.text()).toContain("Joining…");

    // Fresh join completes on a NEW seat view socket once unblocked.
    MockWebSocket.blocked = [];
    displayHost.emit(sessionMessage({ headlessMirrorPort: SEAT_PORT }));
    await settle();
    expect(seatSockets()).toHaveLength(2);
  });

  it("handles error-before-close race: an error event that already armed reconnect cannot bypass the latch", async () => {
    window.history.replaceState(null, "", "/?name=Alice");
    app = mount(MirrorApp);
    await settle();
    const oldHost = initialHostSocket();
    oldHost.emit(sessionMessage());
    await settle();
    expect(oldHost.sentOfType("join")).toHaveLength(1);

    // error fires first -> status becomes disconnected -> normal drop schedules reconnectTimer;
    // close with 4001 arrives right after -> lastCloseInfo is surfaced via the re-notification.
    oldHost.failTransport();
    await settle();
    oldHost.closeSuperseded();
    await settle();

    for (let i = 0; i < 40; i++) {
      vi.advanceTimersByTime(500);
      await settle();
    }

    expect(hostSockets()).toHaveLength(2);
    const displayHost = hostSockets()[1];
    displayHost.emit(sessionMessage());
    await settle();
    expect(displayHost.sentOfType("join")).toHaveLength(0);
  });
});
