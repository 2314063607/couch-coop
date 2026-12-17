import { startRenderStreamWorker } from "@scenewire/render-stream-client/worker-entry";
import { setup } from "@/stream-ext/receiverSetup";
import { installNetwork } from "@/custom/network";

const channelName = (globalThis as unknown as { name?: string }).name;
const trafficChannel = typeof BroadcastChannel !== "undefined" && channelName
  ? new BroadcastChannel(channelName) : null;
installNetwork(delta => trafficChannel?.postMessage({ kind: "traffic", delta }));

startRenderStreamWorker(setup);
