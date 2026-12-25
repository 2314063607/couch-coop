import { describe, expect, it, vi } from "vitest";

import { createAgentBridgeApi, installAgentBridgeIfRequested, nodeGlobalBox } from "@/mirror/agentBridge";
import type { MirrorInputMessage, MirrorClient } from "@/mirror/mirrorClient";
import type { MirrorNode, MirrorState } from "@/mirror/sceneTree";
import type { BrowserSessionEnvelope } from "@/protocol/browserEnvelope";

function makeNode(overrides: Partial<MirrorNode> & { id: string }): MirrorNode {
  return {
    parentId: null,
    name: overrides.id,
    nodeType: "Control",
    showBehindParent: false,
    clipChildren: 0,
    clipContents: false,
    ninePatchMargins: null,
    font: null,
    richBoldFont: null,
    richItalicFont: null,
    richBoldItalicFont: null,
    richBoldFontSizePx: null,
    richItalicFontSizePx: null,
    richBoldFontSpacingPx: null,
    textWrap: null,
    shadow: null,
    richText: false,
    shaderId: null,
    materialRef: null,
    shaderParams: null,
    textureStretchMode: null,
    textureFlipH: false,
    textureFlipV: false,
    transform: null,
    localRect: { x: 0, y: 0, width: 100, height: 40 },
    visible: true,
    focused: false,
    opacity: 1,
    rotation: 0,
    scaleX: 1,
    scaleY: 1,
    pivotX: 0,
    pivotY: 0,
    zIndex: null,
    textureUrl: null,
    textureRegion: null,
    textureMargin: null,
    ninePatch: false,
    modulate: null,
    selfModulate: null,
    fillColor: null,
    range: null,
    text: null,
    ...overrides,
  } as MirrorNode;
}

function harness(opts?: { hostAccess?: boolean; search?: string }) {
  const sent: MirrorInputMessage[] = [];
  const join = vi.fn();
  const nodes = new Map<string, MirrorNode>();
  const orderedIds: string[] = [];
  const push = (n: MirrorNode) => { nodes.set(n.id, n); orderedIds.push(n.id); };

  push(makeNode({ id: "root", name: "Root", transform: [1, 0, 0, 1, 100, 50] }));
  push(makeNode({
    id: "btn", parentId: "root", name: "EmbarkButton", nodeType: "Button",
    localRect: { x: 20, y: 30, width: 160, height: 48 },
    text: { text: "开始冒险", colorHtml: null, fontSizePx: 24, halign: null, valign: null, outlineColorHtml: null, outlineSize: 0 },
  }));
  push(makeNode({ id: "hidden", parentId: "root", name: "SecretButton", visible: false }));

  const client = {
    status: "connected",
    hostAccess: { allowed: opts?.hostAccess ?? true, reason: "allowed", generation: 1, sceneResetGeneration: 1 },
    state: { screenType: "test", nodes, orderedIds, revision: 1 } as unknown as MirrorState,
    session: {
      screen: { kind: "lobby", type: "StartRunLobby", mirrorMode: "mp-character-select", title: "Lobby" },
      session: { name: "Bot", joined: true, playerId: "p:1002" },
      rendererState: { state: "armed", presentationEpoch: 7, presentationRevision: 3 },
    } as unknown as BrowserSessionEnvelope,
    sendInput: vi.fn((m: MirrorInputMessage) => { sent.push(m); return `req-${sent.length}`; }),
  } as unknown as MirrorClient;

  const roster = {
    players: [
      { playerId: "p:1", name: "房主", isHost: true },
      { playerId: "p:1002", name: "测试猫", isHost: false },
    ],
  } as unknown as BrowserSessionEnvelope;

  const deps = { getClient: () => client, getRosterSession: () => roster, join };
  return { api: createAgentBridgeApi(deps), sent, join, deps, client };
}

describe("agentBridge (?agent=1 opt-in bridge)", () => {
  it("computes global center by composing parent and local transforms", () => {
    const parent = makeNode({ id: "p", transform: [1, 0, 0, 1, 100, 50] });
    const child = makeNode({ id: "c", parentId: "p", transform: [2, 0, 0, 2, 10, 20], localRect: { x: 5, y: 10, width: 20, height: 10 } });
    const map = new Map([["p", parent], ["c", child]]);
    const box = nodeGlobalBox(child, (id) => map.get(id))!;
    // local center (15, 15) -> scale2 + (10,20) => (40, 50) -> +parent(100,50) => (140, 100)
    expect(box.cx).toBe(140);
    expect(box.cy).toBe(100);
  });

  it("summarizes visible named/text nodes compactly and skips hidden nodes", () => {
    const { api } = harness();
    const obs = api.observe() as { nodes: Array<{ id: string }>; screen: { mirrorMode: string } };
    expect(obs.screen.mirrorMode).toBe("mp-character-select");
    expect(obs.nodes.map((n) => n.id)).toContain("btn");
    expect(obs.nodes.map((n) => n.id)).not.toContain("hidden");
  });

  it("tap and click send real sendInput envelopes with stream presentation stamps", () => {
    const { api, sent } = harness();
    const r = api.click("btn") as { ok: boolean; x: number; y: number };
    // root offset (100,50) + local center (20+80, 30+24) = (200, 104)
    expect(r.ok).toBe(true);
    expect(r.x).toBe(200);
    expect(r.y).toBe(104);
    expect(sent[0]).toMatchObject({ kind: "hover", coordX: 200, coordY: 104, presentationEpoch: 7, presentationRevision: 3 });
    expect(sent[1]).toMatchObject({ kind: "click", button: "left", coordX: 200, coordY: 104, presentationEpoch: 7, presentationRevision: 3 });
    expect(sent.some((m) => m.kind === ("action" as unknown as "click"))).toBe(false);
  });

  it("findAndTap matches visible text and reports misses without sending", () => {
    const { api, sent } = harness();
    const hit = api.findAndTap("开始") as { ok: boolean };
    expect(hit.ok).toBe(true);
    const before = sent.length;
    expect(api.findAndTap("不存在的词")!.ok).toBe(false);
    expect(sent.length).toBe(before);
  });

  it("join / joinRow / viewHost reuse the manual submit entry so host row sets host intent", () => {
    const { api, join } = harness();
    api.joinRow("测试");
    expect(join).toHaveBeenCalledWith("测试猫", "p:1002");
    api.viewHost();
    expect(join).toHaveBeenLastCalledWith("房主", "p:1");
  });

  it("detached/destructured method calls do not depend on `this` binding", () => {
    const { api, join } = harness();
    const { joinRow, viewHost } = api;
    expect(joinRow("测试")).toMatchObject({ ok: true });
    expect(join).toHaveBeenCalledWith("测试猫", "p:1002");
    expect(viewHost()).toMatchObject({ ok: true });
    expect(join).toHaveBeenLastCalledWith("房主", "p:1");
  });

  it("installs only when agent=1 is present and cleans up on dispose", () => {
    const { deps } = harness();
    const g = globalThis as unknown as { window?: unknown; __couchAgent?: unknown };
    const prevWindow = g.window;
    g.window = { location: { search: "?agent=1" } } as unknown as Window;
    try {
      const cleanOff = installAgentBridgeIfRequested(deps, "?foo=1");
      expect(g.__couchAgent).toBeUndefined();
      cleanOff();

      const dispose = installAgentBridgeIfRequested(deps, "?agent=1");
      expect((g.__couchAgent as { version: number } | undefined)?.version).toBe(1);
      dispose();
      expect(g.__couchAgent).toBeUndefined();
    } finally {
      if (prevWindow === undefined) delete g.window;
      else g.window = prevWindow;
    }
  });
});
