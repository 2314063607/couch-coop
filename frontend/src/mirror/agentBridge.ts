import type { BrowserSessionEnvelope } from "@/protocol/browserEnvelope";
import type { MirrorInputMessage, MirrorClient } from "@/mirror/mirrorClient";
import type { MirrorNode, MirrorState } from "@/mirror/sceneTree";

// Opt-in automation bridge for agent-driven browser testing (?agent=1). Never mounted on ordinary pages.
// Reads only what the browser already has in memory and sends the exact same `sendInput` pointer/key
// envelopes a real viewer's pointer/keyboard produces — no game semantic actions and no direct game bridge.

export interface AgentBridgeDeps {
  getClient(): MirrorClient | null;
  getRosterSession(): BrowserSessionEnvelope | null;
  join(name: string, playerId?: string): void;
}

export interface AgentNodeSummary {
  id: string;
  name: string;
  type: string;
  text: string | null;
  // Center point in design coordinates: pass straight to tap(x, y).
  x: number;
  y: number;
  w: number;
  h: number;
  focused?: true;
}

export interface AgentGlobalBox {
  x: number;
  y: number;
  width: number;
  height: number;
  cx: number;
  cy: number;
}

type Vec = { x: number; y: number };

function applyAffine(m: number[], p: Vec): Vec {
  // [a,b,c,d,tx,ty] as emitted by the scene producer: x' = a*x + c*y + tx, y' = b*x + d*y + ty.
  return { x: m[0] * p.x + m[2] * p.y + m[4], y: m[1] * p.x + m[3] * p.y + m[5] };
}

/** Compute a node's global box by walking its parent chain and applying each local matrix. Pure, cycle-guarded. */
export function nodeGlobalBox(
  node: MirrorNode,
  lookup: (id: string) => MirrorNode | undefined
): AgentGlobalBox | null {
  const rect = node.localRect;
  if (!rect || !(rect.width > 0) || !(rect.height > 0)) return null;
  const local: Vec[] = [
    { x: rect.x, y: rect.y },
    { x: rect.x + rect.width, y: rect.y },
    { x: rect.x, y: rect.y + rect.height },
    { x: rect.x + rect.width, y: rect.y + rect.height },
  ];
  const chain: number[][] = [];
  let cur: MirrorNode | undefined = node;
  const seen = new Set<string>();
  for (let depth = 0; cur && depth < 64; depth++) {
    if (seen.has(cur.id)) return null;
    seen.add(cur.id);
    if (cur.transform && cur.transform.length >= 6) chain.push(cur.transform);
    cur = cur.parentId ? lookup(cur.parentId) : undefined;
  }
  const points = local.map((pt) => chain.reduce((acc, m) => applyAffine(m, acc), pt));
  const xs = points.map((p) => p.x);
  const ys = points.map((p) => p.y);
  const x = Math.min(...xs);
  const y = Math.min(...ys);
  const width = Math.max(...xs) - x;
  const height = Math.max(...ys) - y;
  return { x, y, width, height, cx: x + width / 2, cy: y + height / 2 };
}

const INTERESTING_NAME = /button|btn|card|option|choice|pick|confirm|play|start|embark|ready|host|lobby|save|load|deck|shop|reward|rest|map|settings|menu|continue|back|cancel|end|turn|potion|relic|character|hero|mp|coop/i;

function cleanText(value: string | null | undefined, max = 48): string | null {
  if (!value) return null;
  const flat = value.replace(/\s+/g, " ").trim();
  return flat ? flat.slice(0, max) : null;
}

/** Compact interactive summary of the browser's current mirror scene tree. */
export function summarizeSceneNodes(state: MirrorState, maxNodes = 60): AgentNodeSummary[] {
  const cap = Math.max(1, Math.min(200, Math.floor(maxNodes) || 60));
  const lookup = (id: string) => state.nodes.get(id);
  const out: AgentNodeSummary[] = [];
  for (const id of state.orderedIds) {
    if (out.length >= cap) break;
    const node = state.nodes.get(id);
    if (!node || !node.visible || node.opacity < 0.05) continue;
    const box = nodeGlobalBox(node, lookup);
    if (!box || box.width < 2 || box.height < 2) continue;
    if (box.cx < -120 || box.cx > 3400 || box.cy < -120 || box.cy > 1500) continue;
    const text = cleanText(node.text?.text);
    const typeLabel = cleanText(node.nodeType || node.name, 32) ?? "node";
    if (!text && !node.focused && !INTERESTING_NAME.test(`${node.name} ${node.nodeType}`)) continue;
    out.push({
      id: node.id,
      name: node.name.slice(0, 40),
      type: typeLabel,
      text,
      x: Math.round(box.cx),
      y: Math.round(box.cy),
      w: Math.round(box.width),
      h: Math.round(box.height),
      ...(node.focused ? { focused: true } : {}),
    });
  }
  return out;
}

export interface AgentBridgeApi {
  readonly version: 1;
  observe(maxNodes?: number): Record<string, unknown>;
  tap(x: number, y: number, button?: "left" | "right"): Record<string, unknown>;
  click(id: string): Record<string, unknown>;
  findAndTap(query: string, occurrence?: number): Record<string, unknown>;
  key(keyName: string): Record<string, unknown>;
  wheel(direction: "up" | "down", x?: number, y?: number, ticks?: number): Record<string, unknown>;
  drag(x1: number, y1: number, x2: number, y2: number): Record<string, unknown>;
  join(name: string, playerId?: string): Record<string, unknown>;
  joinRow(key: string): Record<string, unknown>;
  viewHost(): Record<string, unknown>;
  log(): Array<Record<string, unknown>>;
}

export function createAgentBridgeApi(deps: AgentBridgeDeps): AgentBridgeApi {
  const history: Array<Record<string, unknown>> = [];
  const note = (entry: Record<string, unknown>) => {
    history.push({ at: new Date().toISOString(), ...entry });
    if (history.length > 12) history.shift();
  };

  function stamps(client: MirrorClient): Pick<MirrorInputMessage, "presentationEpoch" | "presentationRevision"> {
    const r = client.session?.rendererState;
    return {
      ...(r?.presentationEpoch !== undefined ? { presentationEpoch: r.presentationEpoch } : {}),
      ...(r?.presentationRevision !== undefined ? { presentationRevision: r.presentationRevision } : {}),
    };
  }

  function send(message: MirrorInputMessage): string | null {
    const client = deps.getClient();
    if (!client) return null;
    return client.sendInput({ ...message, ...stamps(client) });
  }

  function doJoin(name: string, playerId?: string): Record<string, unknown> {
    const trimmed = name.trim();
    if (!trimmed) return { ok: false, reason: "empty-name" };
    deps.join(trimmed, playerId);
    const result = { ok: true, name: trimmed, playerId: playerId ?? null };
    note({ op: "join", ...result });
    return result;
  }

  function tap(x: number, y: number, button: "left" | "right" = "left") {
    const cx = Math.round(x * 100) / 100;
    const cy = Math.round(y * 100) / 100;
    send({ kind: "hover", coordX: cx, coordY: cy });
    const id = send({ kind: "click", button, coordX: cx, coordY: cy });
    const result = { ok: id !== null, requestId: id, x: cx, y: cy };
    note({ op: "tap", ...result });
    return result;
  }

  function findNode(id: string): MirrorNode | undefined {
    return deps.getClient()?.state.nodes.get(id);
  }

  return {
    version: 1,
    observe(maxNodes = 60) {
      const client = deps.getClient();
      const session = client?.session ?? null;
      const rosterSession = deps.getRosterSession() ?? session;
      const players = (rosterSession?.players ?? []).slice(0, 20).map((p) => ({
        playerId: p.playerId,
        name: p.name,
        isHost: p.isHost,
        seatStatus: p.seatStatus,
        disconnected: p.disconnected,
        connectionCount: p.connectionCount,
        ...(p.characterId ? { character: p.characterId } : {}),
      }));
      const extra = session as unknown as Record<string, unknown>;
      return {
        url: typeof location !== "undefined" ? location.href : "",
        status: client?.status ?? "none",
        hostAccess: client ? { allowed: client.hostAccess.allowed, reason: client.hostAccess.reason } : null,
        screen: session
          ? { kind: session.screen.kind, type: session.screen.type, mirrorMode: session.screen.mirrorMode, title: session.screen.title }
          : null,
        self: session?.session
          ? { name: session.session.name, joined: session.session.joined, playerId: session.session.playerId }
          : null,
        assignmentStatus: session?.session?.status ?? null,
        joinRejection: (extra.joinRejection as string | null | undefined) ?? null,
        joinMessage: typeof extra.joinMessage === "string" ? extra.joinMessage : undefined,
        directView: session?.directView ?? null,
        renderer: session?.rendererState
          ? {
              state: session.rendererState.state,
              reason: session.rendererState.reason ?? null,
              width: session.rendererState.presentationWidth ?? null,
              height: session.rendererState.presentationHeight ?? null,
              ready: session.rendererState.presentationReady ?? null,
            }
          : null,
        players,
        sceneScreenType: client?.state.screenType ?? null,
        nodes: client ? summarizeSceneNodes(client.state, maxNodes) : [],
        recent: history.slice(-8),
      };
    },
    tap,
    click(id) {
      const client = deps.getClient();
      const node = client && findNode(id);
      const box = client && node ? nodeGlobalBox(node, (nid) => client.state.nodes.get(nid)) : null;
      if (!box) {
        note({ op: "click", id, ok: false, reason: "node-not-found" });
        return { ok: false, reason: "node-not-found", id };
      }
      return tap(box.cx, box.cy);
    },
    findAndTap(query, occurrence = 0) {
      const client = deps.getClient();
      const q = query.trim().toLowerCase();
      if (!client || !q) return { ok: false, reason: "empty-query" };
      const matches: Array<{ node: MirrorNode; box: AgentGlobalBox; text: string | null }> = [];
      for (const id of client.state.orderedIds) {
        const node = client.state.nodes.get(id);
        if (!node || !node.visible) continue;
        const text = cleanText(node.text?.text, 120);
        const nameHit = node.name.toLowerCase().includes(q);
        if (!nameHit && !(text && text.toLowerCase().includes(q))) continue;
        const box = nodeGlobalBox(node, (nid) => client.state.nodes.get(nid));
        if (box) matches.push({ node, box, text });
      }
      const chosen = matches[occurrence];
      if (!chosen) {
        note({ op: "findAndTap", query, ok: false, count: matches.length });
        return { ok: false, reason: "no-match", count: matches.length };
      }
      const result = tap(chosen.box.cx, chosen.box.cy);
      note({ op: "findAndTap", query, text: chosen.text, name: chosen.node.name });
      return { ...result, text: chosen.text, name: chosen.node.name };
    },
    key(keyName) {
      const id = send({ kind: "key", key: keyName });
      const result = { ok: id !== null, requestId: id, key: keyName };
      note({ op: "key", ...result });
      return result;
    },
    wheel(direction, x = 960, y = 540, ticks = 1) {
      const clamped = Math.max(1, Math.min(10, Math.floor(ticks) || 1));
      const id = send({
        kind: "click",
        button: direction === "up" ? "wheel-up" : "wheel-down",
        coordX: x,
        coordY: y,
        ...(clamped > 1 ? { count: clamped } : {}),
      });
      const result = { ok: id !== null, requestId: id };
      note({ op: "wheel", direction, ...result });
      return result;
    },
    drag(x1, y1, x2, y2) {
      const down = send({ kind: "click", button: "left", pressed: true, coordX: x1, coordY: y1 });
      for (let step = 1; step <= 4; step++) {
        const t = step / 4;
        send({ kind: "hover", coordX: x1 + (x2 - x1) * t, coordY: y1 + (y2 - y1) * t });
      }
      const up = send({ kind: "click", button: "left", pressed: false, coordX: x2, coordY: y2 });
      const result = { ok: down !== null && up !== null, requestId: up };
      note({ op: "drag", from: [x1, y1], to: [x2, y2], ...result });
      return result;
    },
    join: doJoin,
    joinRow(key) {
      const roster = deps.getRosterSession()?.players ?? [];
      const lower = key.trim().toLowerCase();
      const player = roster.find((p) => p.playerId === key)
        ?? roster.find((p) => p.name.toLowerCase() === lower)
        ?? roster.find((p) => p.name.toLowerCase().includes(lower));
      if (!player) {
        note({ op: "joinRow", key, ok: false, reason: "not-in-roster" });
        return { ok: false, reason: "not-in-roster", key };
      }
      return doJoin(player.name, player.playerId ?? undefined);
    },
    viewHost() {
      const roster = deps.getRosterSession()?.players ?? [];
      const host = roster.find((p) => p.isHost);
      if (!host) return { ok: false, reason: "host-row-missing" };
      return doJoin(host.name, host.playerId ?? undefined);
    },
    log() {
      return history.slice();
    },
  };
}

export function installAgentBridgeIfRequested(
  deps: AgentBridgeDeps,
  search?: string
): () => void {
  const target = globalThis as unknown as { window?: Window; __couchAgent?: unknown };
  const query = search ?? (target.window ? target.window.location.search : "");
  if (!target.window || new URLSearchParams(query).get("agent") !== "1") return () => {};
  const api = createAgentBridgeApi(deps);
  target.__couchAgent = api;
  return () => {
    if (target.__couchAgent === api) delete target.__couchAgent;
  };
}
