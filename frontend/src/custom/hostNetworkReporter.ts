// One diagnostic owner on the retained HOST socket. Seat and renderer sockets do not probe.
// TCP hides packet loss; completed echo deadlines measure application probe timeouts only.
export const HOST_NETWORK_INTERVAL_MS = 5000;
export const HOST_NETWORK_TIMEOUT_MS = 10000;
export type NetworkTotals = { http: number; received: number; sent: number };
// Stable through socket reconnects, fresh on page navigation; getRandomValues also works on LAN HTTP.
const pageId = Array.from(crypto.getRandomValues(new Uint8Array(16)), n => n.toString(16).padStart(2, "0")).join("");

export function attachHostNetworkReporter(socket: WebSocket, totals: () => NetworkTotals,
  page: Pick<Document, "hidden" | "addEventListener" | "removeEventListener"> = document): () => void {
  let timer: ReturnType<typeof setInterval> | undefined;
  let sequence = 0;
  let pending: { token: number; started: number } | undefined;
  let rtt: number | null = null;
  const outcomes: boolean[] = [];
  function settle(ok: boolean): void {
    outcomes.push(ok);
    if (outcomes.length > 60) outcomes.shift();
  }
  function tick(): void {
    if (socket.readyState !== 1 || page.hidden) { pending = undefined; return; }
    const now = performance.now();
    if (pending && now - pending.started >= HOST_NETWORK_TIMEOUT_MS) {
      settle(false); pending = undefined; rtt = null;
    }
    try {
      socket.send(JSON.stringify({ type: "network-report", page: pageId, ...totals(), rtt,
        samples: outcomes.length, missed: outcomes.filter(ok => !ok).length }));
      if (!pending) {
        const token = -(1e12 + ++sequence);
        socket.send(JSON.stringify({ type: "ping", t0: token }));
        pending = { token, started: now };
      }
    } catch { /* Diagnostics never interfere with joining or gameplay. */ }
  }
  function message(event: MessageEvent): void {
    if (typeof event.data !== "string" || (!event.data.startsWith('{"type":"pong"')
      && !event.data.startsWith('{"type":"session"'))) return;
    try {
      const value = JSON.parse(event.data);
      if (value.type === "session" && value.hostNetworkMonitor === true && timer === undefined) {
        // Wait for the next diagnostic tick; session handling must complete before the first report.
        timer = setInterval(tick, HOST_NETWORK_INTERVAL_MS);
      }
      if (!pending || value.type !== "pong" || value.mainThread === true || value.t0 !== pending.token) return;
      const elapsed = Math.max(0, performance.now() - pending.started);
      const timely = elapsed < HOST_NETWORK_TIMEOUT_MS;
      settle(timely); rtt = timely ? elapsed : null; pending = undefined;
    } catch { /* Not a diagnostic envelope. */ }
  }
  function visibility(): void { pending = undefined; rtt = null; }
  function stop(): void {
    clearInterval(timer); timer = undefined; pending = undefined;
    socket.removeEventListener("message", message);
    socket.removeEventListener("close", stop);
    socket.removeEventListener("error", stop);
    page.removeEventListener("visibilitychange", visibility);
  }
  socket.addEventListener("message", message);
  socket.addEventListener("close", stop);
  socket.addEventListener("error", stop);
  page.addEventListener("visibilitychange", visibility);
  return stop;
}
