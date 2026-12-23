import { reactive } from "vue";
import { installNetwork, type TrafficDelta } from "./network";
import { trafficChannel } from "./channel";

const empty = () => ({ http: 0, received: 0, sent: 0, saved: 0, hits: 0, compressed: 0 });
// Independent of the player's Reset Statistics button; includes the renderer worker's deltas.
const lifetime = { http: 0, received: 0, sent: 0 };
export const hostNetworkTotals = () => ({ ...lifetime });
let previous = empty();
try { previous = { ...previous, ...JSON.parse(sessionStorage.getItem("couchcoop-traffic") ?? "{}") }; } catch {}
export const traffic = reactive(previous);
let queued = false;
function record(delta: TrafficDelta): void {
  for (const key of ["http", "received", "sent"] as const) {
    const value = delta[key];
    if (typeof value === "number" && Number.isFinite(value) && value > 0) lifetime[key] += value;
  }
  for (const key of Object.keys(traffic) as (keyof typeof traffic)[]) traffic[key] += delta[key] ?? 0;
  if (!queued) {
    queued = true;
    setTimeout(() => {
      queued = false;
      try { sessionStorage.setItem("couchcoop-traffic", JSON.stringify(traffic)); } catch {}
    }, 1000);
  }
}
export function resetTraffic(): void { const compressed = traffic.compressed; Object.assign(traffic, empty(), { compressed }); record({}); }
export function installTraffic(): void {
  installNetwork(record);
  if (typeof BroadcastChannel !== "undefined") {
    const channel = new BroadcastChannel(trafficChannel);
    channel.onmessage = event => { if (event.data?.kind === "traffic") record(event.data.delta); };
  }
}
