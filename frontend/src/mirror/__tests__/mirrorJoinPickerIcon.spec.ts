import { mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import MirrorJoinPicker from "@/mirror/MirrorJoinPicker.vue";
import { publishAssetVersion, __resetAssetVersionForTest } from "@/join/assetVersion";
import type { BrowserPlayerOption } from "@/protocol/browserEnvelope";

const originalCreate = Object.getOwnPropertyDescriptor(URL, "createObjectURL");
const originalRevoke = Object.getOwnPropertyDescriptor(URL, "revokeObjectURL");

describe("MirrorJoinPicker character icon cache seam", () => {
  beforeEach(() => {
    Object.defineProperty(URL, "createObjectURL", { configurable: true, value: vi.fn(() => "blob:cached-icon") });
    Object.defineProperty(URL, "revokeObjectURL", { configurable: true, value: vi.fn() });
  });

  afterEach(() => {
    __resetAssetVersionForTest();
    if (originalCreate) Object.defineProperty(URL, "createObjectURL", originalCreate);
    if (originalRevoke) Object.defineProperty(URL, "revokeObjectURL", originalRevoke);
    vi.unstubAllGlobals();
  });

  it("resolves versioned model icons through fetch into blob: URLs instead of native img HTTP loads", async () => {
    publishAssetVersion("v-icon-test");
    const fetcher = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) => new Response(new Uint8Array([1, 2, 3]), {
      status: 200,
      headers: { "Content-Type": "image/png" }
    }));
    vi.stubGlobal("fetch", fetcher);
    const player: BrowserPlayerOption = {
      playerId: "p:host", name: "Host", isHost: true, isRunPlayer: true, connectionCount: 1,
      disconnected: false, isLocal: false, netId: null, isMirrorSeat: false,
      seatStatus: "ready", seatStatusReason: null, characterId: "IRONCLAD"
    };
    const wrapper = mount(MirrorJoinPicker, {
      props: {
        mode: "picker", screenTitle: "Choose", players: [player], pendingJoinName: null,
        prefillName: "", message: null, detail: null, placeholder: null
      }
    });
    await vi.waitFor(() => expect(wrapper.find('[data-testid="player-character-icon"]').exists()).toBe(true));
    expect(fetcher).toHaveBeenCalledTimes(1);
    expect(String(fetcher.mock.calls[0][0])).toBe("/models/characters/IRONCLAD/icon?b=v-icon-test");
    expect(wrapper.find('[data-testid="player-character-icon"]').attributes("src")).toBe("blob:cached-icon");
    wrapper.unmount();
  });
});
