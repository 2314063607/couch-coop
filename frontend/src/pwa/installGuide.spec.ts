import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import {
  INSTALL_GUIDE_SNOOZE_KEY,
  INSTALL_GUIDE_SNOOZE_MS,
  browserInstallGuideEnv,
  mountInstallGuide,
  type InstallGuideEnv
} from "./installGuide";

interface FakeMediaQuery {
  matches: boolean;
  listeners: Set<() => void>;
  addEventListener(type: string, listener: () => void): void;
  removeEventListener(type: string, listener: () => void): void;
  emitChange(): void;
}

function createFakeEnv(overrides: Partial<InstallGuideEnv> = {}) {
  const win = new EventTarget();
  const storageData = new Map<string, string>();
  const queries = new Map<string, FakeMediaQuery>();
  let nowValue = 1_700_000_000_000;

  const storage: Storage = {
    get length() { return storageData.size; },
    clear: () => storageData.clear(),
    getItem: (key: string) => storageData.get(key) ?? null,
    key: (index: number) => [...storageData.keys()][index] ?? null,
    removeItem: (key: string) => { storageData.delete(key); },
    setItem: (key: string, value: string) => { storageData.set(key, String(value)); }
  };

  const matchMedia = (query: string): MediaQueryList => {
    if (!queries.has(query)) {
      const mq: FakeMediaQuery = {
        matches: false,
        listeners: new Set(),
        addEventListener(type, listener) { if (type === "change") this.listeners.add(listener); },
        removeEventListener(type, listener) { if (type === "change") this.listeners.delete(listener); },
        emitChange() { for (const fn of [...this.listeners]) fn(); }
      };
      queries.set(query, mq);
    }
    return queries.get(query)! as unknown as MediaQueryList;
  };

  const env: InstallGuideEnv = {
    window: win,
    isSecureContext: true,
    userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0.0.0 Safari/537.36",
    maxTouchPoints: 0,
    navigatorStandalone: false,
    matchMedia,
    storage,
    now: () => nowValue,
    ...overrides
  };

  for (const mode of ["standalone", "fullscreen", "minimal-ui"]) matchMedia(`(display-mode: ${mode})`);

  return {
    env,
    win,
    storageData,
    queries,
    advanceTime(ms: number) { nowValue += ms; }
  };
}

function makePromptEvent(outcomeOrPromise: "accepted" | "dismissed" | Promise<{ outcome: "accepted" | "dismissed" }> | Error) {
  const event = new Event("beforeinstallprompt", { cancelable: true });
  const prompt = vi.fn().mockResolvedValue(undefined);
  const userChoice =
    outcomeOrPromise instanceof Promise
      ? outcomeOrPromise
      : outcomeOrPromise instanceof Error
        ? Promise.reject(outcomeOrPromise)
        : Promise.resolve({ outcome: outcomeOrPromise });
  Object.assign(event, { prompt, userChoice });
  return { event, prompt, userChoice };
}

const flushMicrotasks = async (): Promise<void> => {
  await Promise.resolve();
  await Promise.resolve();
  await Promise.resolve();
};

let host: HTMLElement;

beforeEach(() => {
  document.documentElement.lang = "zh-Hans";
  localStorage.clear();
  host = document.createElement("div");
  document.body.appendChild(host);
});

afterEach(() => {
  host.remove();
  document.querySelectorAll('[data-testid="pwa-guide-card"]').forEach((el) => el.remove());
});

describe("mountInstallGuide", () => {
  it("renders a visible Chinese flow card with expanded steps on HTTPS when not installed", () => {
    const fake = createFakeEnv();
    const handle = mountInstallGuide(host, { mode: "flow", env: fake.env, locale: "zh-Hans" });

    const card = host.querySelector<HTMLElement>('[data-testid="pwa-guide-card"]');
    expect(card).not.toBeNull();
    expect(card!.parentElement).toBe(host);
    expect(card!.textContent).toMatch(/添加到主屏幕|下载安装/);
    expect(card!.textContent).toContain("下载安装客户端（PWA）");
    expect(card!.querySelector<HTMLElement>('[data-testid="pwa-guide-steps"]')!.hidden).toBe(false);
    expect(card!.querySelectorAll("ol li")).toHaveLength(3);
    expect(handle.hasNativePrompt).toBe(false);
    expect(document.getElementById("couchcoop-install-guide-style")).not.toBeNull();

    handle.dispose();
  });

  it("renders nothing on non-HTTPS, standalone/fullscreen display-mode, or navigator.standalone", () => {
    const insecure = createFakeEnv({ isSecureContext: false });
    mountInstallGuide(host, { mode: "flow", env: insecure.env });
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();

    const standalone = createFakeEnv();
    standalone.queries.get("(display-mode: standalone)")!.matches = true;
    mountInstallGuide(host, { mode: "flow", env: standalone.env });
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();

    const fullscreen = createFakeEnv();
    fullscreen.queries.get("(display-mode: fullscreen)")!.matches = true;
    mountInstallGuide(host, { mode: "floating", env: fullscreen.env });
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();

    const iosStandalone = createFakeEnv({ navigatorStandalone: true });
    mountInstallGuide(host, { mode: "flow", env: iosStandalone.env });
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();
  });

  it("captures beforeinstallprompt and hides the card after an accepted prompt, calling prompt() once", async () => {
    const fake = createFakeEnv();
    const handle = mountInstallGuide(host, { mode: "flow", env: fake.env, locale: "zh-Hans" });
    let resolveChoice!: (value: { outcome: "accepted" }) => void;
    const userChoice = new Promise<{ outcome: "accepted" }>((resolve) => { resolveChoice = resolve; });
    const { event, prompt } = makePromptEvent(userChoice);

    fake.win.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
    expect(handle.hasNativePrompt).toBe(true);

    const button = host.querySelector<HTMLButtonElement>('[data-testid="install-button"]')!;
    expect(button).not.toBeNull();
    expect(button.textContent).toBe("一键安装");
    button.click();
    button.click(); // a second tap must NOT re-use the single-use event

    expect(prompt).toHaveBeenCalledTimes(1);
    expect(handle.hasNativePrompt).toBe(false);
    // Still present while awaiting the user's choice.
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).not.toBeNull();

    resolveChoice({ outcome: "accepted" });
    await flushMicrotasks();
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();

    handle.dispose();
  });

  it("keeps the card visible and expands steps when the native prompt is dismissed or rejects", async () => {
    const fake = createFakeEnv();
    mountInstallGuide(host, { mode: "floating", env: fake.env, locale: "zh-Hans" });

    // Floating mode starts collapsed.
    expect(host.querySelector<HTMLElement>('[data-testid="pwa-guide-steps"]')!.hidden).toBe(true);

    const dismissed = makePromptEvent("dismissed");
    fake.win.dispatchEvent(dismissed.event);
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).not.toBeNull();

    host.querySelector<HTMLButtonElement>('[data-testid="install-button"]')!.click();
    await flushMicrotasks();

    expect(dismissed.prompt).toHaveBeenCalledTimes(1);
    const card = host.querySelector<HTMLElement>('[data-testid="pwa-guide-card"]');
    expect(card).not.toBeNull();
    expect(card!.querySelector<HTMLElement>('[data-testid="pwa-guide-steps"]')!.hidden).toBe(false);
    expect(card!.textContent).toContain("安装应用");

    // A subsequent rejected prompt() also keeps the manual steps open.
    const rejected = makePromptEvent(new Error("no user activation"));
    fake.win.dispatchEvent(rejected.event);
    host.querySelector<HTMLButtonElement>('[data-testid="install-button"]')!.click();
    await flushMicrotasks();
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).not.toBeNull();
    expect(host.querySelector<HTMLElement>('[data-testid="pwa-guide-steps"]')!.hidden).toBe(false);
  });

  it("falls back to expanding manual steps when clicked without a native prompt", () => {
    const fake = createFakeEnv();
    mountInstallGuide(host, { mode: "floating", env: fake.env, locale: "zh-Hans" });

    expect(host.querySelector<HTMLElement>('[data-testid="pwa-guide-steps"]')!.hidden).toBe(true);
    host.querySelector<HTMLButtonElement>('[data-testid="install-button"]')!.click();

    expect(host.querySelector<HTMLElement>('[data-testid="pwa-guide-steps"]')!.hidden).toBe(false);
    expect(host.textContent).toContain("浏览器尚未弹出直接安装框");
  });

  it("shows the WeChat/QQ in-app browser hint when the UA contains MicroMessenger or QQ/", () => {
    const fake = createFakeEnv({
      userAgent: "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) MicroMessenger/8.0.50"
    });
    // iOS branch wins over the Android embedded-browser hint.
    const iosHandle = mountInstallGuide(host, { mode: "flow", env: fake.env, locale: "zh-Hans" });
    expect(host.textContent).toContain("Safari");
    iosHandle.dispose();

    const androidWechat = createFakeEnv({
      userAgent: "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 MicroMessenger/8.0.50"
    });
    const androidHandle = mountInstallGuide(host, { mode: "flow", env: androidWechat.env, locale: "zh-Hans" });
    expect(host.querySelector('[data-testid="pwa-guide-card"]')!.textContent).toContain("微信/QQ 内置浏览器");
    androidHandle.dispose();
  });

  it("renders the iOS Share -> Add to Home Screen steps for iPhone/iPad user agents", () => {
    const fake = createFakeEnv({
      userAgent: "Mozilla/5.0 (iPhone; CPU iPhone OS 17_2 like Mac OS X) AppleWebKit/605.1.15 Version/17.2 Mobile/15E148 Safari/604.1"
    });
    mountInstallGuide(host, { mode: "flow", env: fake.env, locale: "zh-Hans" });

    const card = host.querySelector<HTMLElement>('[data-testid="pwa-guide-card"]')!;
    expect(card.textContent).toContain("添加到主屏幕（安装 PWA）");
    expect(card.textContent).toContain("Safari");
    expect(card.textContent).toContain("分享");
    expect(card.textContent).toContain("添加到主屏幕");
  });

  it("dismiss button removes the card, stores a 24h snooze, and suppresses remounts during cooldown", () => {
    const fake = createFakeEnv();
    const first = mountInstallGuide(host, { mode: "flow", env: fake.env, locale: "zh-Hans" });

    host.querySelector<HTMLButtonElement>('[data-testid="pwa-guide-dismiss"]')!.click();
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();

    const stored = Number(fake.storageData.get(INSTALL_GUIDE_SNOOZE_KEY));
    expect(stored).toBe(1_700_000_000_000 + INSTALL_GUIDE_SNOOZE_MS);

    // Even if Chrome fires beforeinstallprompt during the cooldown, this dismissed instance stays away.
    fake.win.dispatchEvent(makePromptEvent("accepted").event);
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();

    const second = mountInstallGuide(host, { mode: "flow", env: fake.env, locale: "zh-Hans" });
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();
    second.dispose();

    fake.advanceTime(INSTALL_GUIDE_SNOOZE_MS + 1);
    const third = mountInstallGuide(host, { mode: "flow", env: fake.env, locale: "zh-Hans" });
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).not.toBeNull();
    third.dispose();
  });

  it("toggles floating steps via the toggle button and follows locale getter", () => {
    const fake = createFakeEnv();
    let locale = "zh-Hans";
    mountInstallGuide(host, { mode: "floating", env: fake.env, locale: () => locale });

    const toggle = host.querySelector<HTMLButtonElement>('[data-testid="pwa-guide-toggle"]')!;
    expect(toggle.textContent).toContain("查看安装步骤");
    toggle.click();
    expect(host.querySelector<HTMLElement>('[data-testid="pwa-guide-steps"]')!.hidden).toBe(false);
    expect(toggle.textContent).toContain("收起安装步骤");

    locale = "en";
    toggle.click();
    expect(host.querySelector('[data-testid="pwa-guide-card"]')!.textContent).toContain("Show install steps");
  });

  it("hides and clears native prompt on appinstalled and display-mode change to installed", () => {
    const fake = createFakeEnv();
    const handle = mountInstallGuide(host, { mode: "flow", env: fake.env });

    fake.win.dispatchEvent(makePromptEvent("accepted").event);
    expect(handle.hasNativePrompt).toBe(true);
    fake.win.dispatchEvent(new Event("appinstalled"));
    expect(handle.hasNativePrompt).toBe(false);
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();

    // A second mount reacts to a display-mode change into standalone (e.g. installed from browser menu).
    const fake2 = createFakeEnv();
    const handle2 = mountInstallGuide(host, { mode: "flow", env: fake2.env });
    fake2.win.dispatchEvent(makePromptEvent("accepted").event);
    expect(handle2.hasNativePrompt).toBe(true);

    const mql = fake2.queries.get("(display-mode: standalone)") as unknown as FakeMediaQuery;
    mql.matches = true;
    mql.emitChange();
    expect(handle2.hasNativePrompt).toBe(false);
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();
  });

  it("dispose() is idempotent, unbinds window and media-query listeners, and empties the mount", () => {
    const fake = createFakeEnv();
    const handle = mountInstallGuide(host, { mode: "flow", env: fake.env });
    expect(host.children.length).toBeGreaterThan(0);

    handle.dispose();
    expect(() => handle.dispose()).not.toThrow();
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();
    expect(host.children.length).toBe(0);

    fake.win.dispatchEvent(makePromptEvent("accepted").event);
    expect(handle.hasNativePrompt).toBe(false);
    for (const mq of fake.queries.values()) {
      expect((mq as unknown as FakeMediaQuery).listeners.size).toBe(0);
    }
  });

  it("browserInstallGuideEnv() builds a working env from real globals and storage access is guarded", () => {
    const env = browserInstallGuideEnv();
    expect(env.window).toBeDefined();
    expect(typeof env.userAgent).toBe("string");

    const throwingStorage = {
      getItem() { throw new Error("blocked"); },
      setItem() { throw new Error("blocked"); }
    };
    const fake = createFakeEnv({ storage: throwingStorage });
    const handle = mountInstallGuide(host, { mode: "flow", env: fake.env, locale: "zh-Hans" });
    expect(host.querySelector('[data-testid="pwa-guide-card"]')).not.toBeNull();
    expect(() => host.querySelector<HTMLButtonElement>('[data-testid="pwa-guide-dismiss"]')!.click()).not.toThrow();
    handle.dispose();
  });
});

describe("floating vs flow iOS overlap guard", () => {
  it("hides floating iOS guide because MirrorApp has its own iOS overlay, while flow still guides iOS", () => {
    const mountContainer = document.createElement("div");
    document.body.appendChild(mountContainer);
    const env = {
      window: { addEventListener() {}, removeEventListener() {} },
      isSecureContext: true,
      userAgent: "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Version/17.0 Mobile/15E148 Safari/604.1",
      maxTouchPoints: 5,
      storage: null
    };
    const floating = mountInstallGuide(mountContainer, { mode: "floating", env, locale: "zh-Hans" });
    expect(mountContainer.querySelector('[data-testid="pwa-guide-card"]')).toBeNull();
    const flow = mountInstallGuide(mountContainer, { mode: "flow", env, locale: "zh-Hans" });
    expect(mountContainer.querySelector('[data-testid="pwa-guide-card"]')).not.toBeNull();
    floating.dispose();
    flow.dispose();
    mountContainer.remove();
  });
});