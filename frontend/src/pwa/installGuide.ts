// Pure-DOM PWA install guide shared by the public boot page (`#boot`, `mode: "flow"`) and the SPA shell
// (`InstallButton.vue`, `mode: "floating"`).
//
// MUST STAY VUE-FREE: `@/boot/main.ts` mounts this inside the public bootstrap, which cannot import Vue
// (see `boot/localize.ts`). Do not import `installPrompt.ts` here either — it pulls Vue in for its ShallowRef.
// Only leaf helpers (`@/platform`, `@/safeStorage`) are allowed, plus the browser event API (`beforeinstallprompt`).

import { isIosPlatform } from "@/platform";
import { safeLocalStorage } from "@/safeStorage";

/** The subset of `BeforeInstallPromptEvent` we use; not part of lib.dom yet. */
export interface InstallPromptEventLike {
  preventDefault(): void;
  prompt(): Promise<unknown>;
  userChoice?: Promise<{ outcome: "accepted" | "dismissed" } | undefined>;
}

export interface InstallGuideWindowLike {
  addEventListener(type: string, listener: (event: Event) => void): void;
  removeEventListener(type: string, listener: (event: Event) => void): void;
}

export interface InstallGuideMediaQueryListLike {
  readonly matches: boolean;
  addEventListener?(type: "change", listener: () => void): void;
  removeEventListener?(type: "change", listener: () => void): void;
}

export interface InstallGuideEnv {
  window: InstallGuideWindowLike;
  /** Defaults to secure unless explicitly `false` so tests and callers can omit it. */
  isSecureContext?: boolean;
  userAgent?: string | null;
  maxTouchPoints?: number;
  navigatorStandalone?: boolean;
  matchMedia?: (query: string) => InstallGuideMediaQueryListLike;
  storage?: Pick<Storage, "getItem" | "setItem"> | null;
  now?: () => number;
}

export type InstallGuideMode = "flow" | "floating";

export interface InstallGuideOptions {
  mode: InstallGuideMode;
  env?: InstallGuideEnv;
  /** Locale tag (`zh-Hans` renders Chinese, anything else renders English) or a getter for it. */
  locale?: string | (() => string);
}

export interface InstallGuideHandle {
  /** Idempotently unbinds all listeners and removes the card from its container. */
  dispose(): void;
  /** Whether an unconsumed `beforeinstallprompt` event is currently held. */
  readonly hasNativePrompt: boolean;
}

export const INSTALL_GUIDE_SNOOZE_KEY = "couchcoop.pwaInstallGuide.snoozedUntil";
export const INSTALL_GUIDE_SNOOZE_MS = 24 * 60 * 60 * 1000;

const STYLE_ID = "couchcoop-install-guide-style";
const DISPLAY_MODES = ["standalone", "fullscreen", "minimal-ui"] as const;

interface Copy {
  titleFlow: string;
  titleIos: string;
  titleFloating: string;
  descFlow: string;
  descIos: string;
  primaryNative: string;
  primaryFallback: string;
  expandSteps: string;
  collapseSteps: string;
  closeLabel: string;
  iosSteps: [string, string, string];
  nativeStatus: string;
  nativeSteps: [string, string, string];
  manualStatus: string;
  manualSteps: [string, string, string];
  embeddedBrowserHint: string;
  promptFailedHint: string;
}

const ZH: Copy = {
  titleFlow: "下载安装客户端（PWA）",
  titleIos: "添加到主屏幕（安装 PWA）",
  titleFloating: "下载安装到桌面（PWA）",
  descFlow: "安装到手机桌面或电脑桌面后，像独立软件一样直接启动，缓存更稳、弱网打开更快。",
  descIos: "安装到主屏幕后，点图标就能像独立软件一样直接打开，启动更快更稳定。",
  primaryNative: "一键安装",
  primaryFallback: "下载安装",
  expandSteps: "查看安装步骤",
  collapseSteps: "收起安装步骤",
  closeLabel: "关闭安装提示",
  iosSteps: [
    "用 Safari 打开当前网址（若在微信或第三方浏览器内，请先点右上角菜单，选择「在 Safari 打开」）",
    "点 Safari 底部的「分享」按钮（方框向上箭头的图标）",
    "向下滑动，选择「添加到主屏幕」→ 点「添加」。之后从桌面图标启动即可"
  ],
  nativeStatus: "点击上方「一键安装」按钮，在系统弹窗中确认安装；若系统弹窗没出现，可按下面的菜单步骤操作：",
  nativeSteps: [
    "点击上方「一键安装」按钮，在弹出的系统安装框里确认安装",
    "若弹窗没有出现：点浏览器右上角 ⋮ 菜单",
    "在菜单里选「安装应用」「保存并安装」或「添加到主屏幕」"
  ],
  manualStatus: "浏览器尚未弹出直接安装框（可能正在准备或当前是内置浏览器），可按下面的手动步骤安装：",
  manualSteps: [
    "Chrome / Edge：点右上角 ⋮ 菜单，选「安装应用」或「添加到主屏幕」",
    "桌面版 Chrome 也可以直接点地址栏右侧的安装图标",
    "安装完成后，从桌面或手机主屏幕的图标启动客户端"
  ],
  embeddedBrowserHint: "当前是微信/QQ 内置浏览器，请点右上角「…」选择「在浏览器打开」（推荐 Chrome）后再安装。",
  promptFailedHint: "系统安装弹窗这次没有出现，你可以直接按下面的手动步骤完成安装："
};

const EN: Copy = {
  titleFlow: "Download & install the app (PWA)",
  titleIos: "Add to Home Screen (Install PWA)",
  titleFloating: "Install app to your desktop (PWA)",
  descFlow: "Install to your home screen or desktop to launch like a standalone app, with steadier caching and faster loading on weak networks.",
  descIos: "Add it to your Home Screen to launch straight from an icon like a standalone app — faster and more reliable.",
  primaryNative: "Install now",
  primaryFallback: "Download & install",
  expandSteps: "Show install steps",
  collapseSteps: "Hide install steps",
  closeLabel: "Dismiss install guide",
  iosSteps: [
    "Open this page in Safari (if you are inside WeChat or another in-app browser, tap the top-right menu and choose \"Open in Safari\")",
    "Tap Safari's Share button at the bottom (the square with an arrow pointing up)",
    "Scroll down, tap \"Add to Home Screen\", then tap \"Add\" — launch it from your home screen icon afterwards"
  ],
  nativeStatus: "Tap \"Install now\" above and confirm in the system prompt. If no prompt appears, use the browser menu steps below:",
  nativeSteps: [
    "Tap \"Install now\" above and confirm in the browser's install dialog",
    "If nothing pops up, open the browser's ⋮ menu in the top-right corner",
    "Choose \"Install app\", \"Save and install\", or \"Add to Home screen\""
  ],
  manualStatus: "The browser hasn't offered its direct install prompt yet (it may still be preparing, or you may be in an in-app browser). You can install manually:",
  manualSteps: [
    "Chrome / Edge: open the top-right ⋮ menu and choose \"Install app\" or \"Add to Home screen\"",
    "On desktop Chrome, you can also click the install icon on the right side of the address bar",
    "Once installed, launch the client from the desktop or home-screen icon"
  ],
  embeddedBrowserHint: "You are in the WeChat/QQ built-in browser. Tap \"…\" in the top-right corner and choose \"Open in browser\" (Chrome recommended) first.",
  promptFailedHint: "The system install prompt didn't appear this time — you can still install using the manual steps below:"
};

const STYLE_CSS = `
.couchcoop-pwa-guide {
  box-sizing: border-box;
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 14px 16px;
  border: 1px solid rgb(124 199 238 / 28%);
  border-radius: 14px;
  background: rgb(20 28 36 / 94%);
  color: #f5f7fa;
  text-align: left;
  font: 14px/1.5 system-ui, -apple-system, "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif;
  box-shadow: 0 8px 28px rgb(0 0 0 / 40%);
  backdrop-filter: blur(8px);
}
.couchcoop-pwa-guide--flow {
  width: 100%;
  max-height: 52vh;
  overflow-y: auto;
  margin-top: 4px;
}
.couchcoop-pwa-guide--floating {
  position: fixed;
  bottom: calc(8px + env(safe-area-inset-bottom));
  left: calc(8px + env(safe-area-inset-left));
  z-index: 2147483644; /* under the picker gear (…645) and the settings/latency layers */
  width: auto;
  max-width: min(340px, calc(100vw - 20px));
  padding: 11px 12px;
  gap: 8px;
  font-size: 13px;
}
.couchcoop-pwa-guide[hidden] {
  display: none !important;
}
.couchcoop-pwa-guide .couchcoop-pwa-guide__header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
}
.couchcoop-pwa-guide .couchcoop-pwa-guide__title {
  margin: 0;
  font-size: 1rem;
  line-height: 1.35;
  font-weight: 650;
  color: #fff6e2;
}
.couchcoop-pwa-guide--floating .couchcoop-pwa-guide__title {
  font-size: 0.9rem;
}
.couchcoop-pwa-guide button.couchcoop-pwa-guide__close {
  flex: none;
  width: 26px;
  min-width: 26px;
  height: 26px;
  padding: 0;
  border: none;
  border-radius: 6px;
  background: transparent;
  color: rgb(245 247 250 / 70%);
  font-size: 20px;
  line-height: 1;
  cursor: pointer;
}
.couchcoop-pwa-guide button.couchcoop-pwa-guide__close:hover {
  background: rgb(255 255 255 / 10%);
  color: #fff;
}
.couchcoop-pwa-guide .couchcoop-pwa-guide__desc {
  margin: 0;
  color: rgb(245 247 250 / 82%);
  font-size: 0.88em;
}
.couchcoop-pwa-guide .couchcoop-pwa-guide__actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px 12px;
}
.couchcoop-pwa-guide button.couchcoop-pwa-guide__primary.install-button {
  flex: 0 1 auto;
  width: auto;
  min-height: 38px;
  padding: 8px 16px;
  border: 1px solid rgb(124 199 238 / 55%);
  border-radius: 9px;
  background: #256b91;
  color: #ffffff;
  font: inherit;
  font-weight: 600;
  cursor: pointer;
}
.couchcoop-pwa-guide button.couchcoop-pwa-guide__primary.install-button:hover {
  background: #2e7fac;
}
.couchcoop-pwa-guide button.couchcoop-pwa-guide__toggle {
  flex: 0 1 auto;
  width: auto;
  padding: 4px 2px;
  border: none;
  background: transparent;
  color: #8fd3f7;
  font: inherit;
  font-size: 0.85em;
  text-decoration: underline;
  text-underline-offset: 3px;
  cursor: pointer;
}
.couchcoop-pwa-guide .couchcoop-pwa-guide__steps {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding-top: 4px;
  border-top: 1px solid rgb(255 255 255 / 10%);
}
.couchcoop-pwa-guide .couchcoop-pwa-guide__steps[hidden] {
  display: none !important;
}
.couchcoop-pwa-guide .couchcoop-pwa-guide__status {
  margin: 0;
  color: rgb(245 247 250 / 88%);
  font-size: 0.88em;
}
.couchcoop-pwa-guide .couchcoop-pwa-guide__list {
  margin: 0;
  padding-left: 1.35em;
  display: flex;
  flex-direction: column;
  gap: 4px;
}
.couchcoop-pwa-guide .couchcoop-pwa-guide__hint {
  margin: 0;
  padding: 6px 8px;
  border-radius: 8px;
  background: rgb(255 190 92 / 14%);
  color: #ffd99a;
  font-size: 0.86em;
}
.couchcoop-pwa-guide button:focus-visible {
  outline: 2px solid #8fd3f7;
  outline-offset: 2px;
}
`;

function ensureStyles(doc: Document): void {
  if (doc.getElementById(STYLE_ID)) return;
  const style = doc.createElement("style");
  style.id = STYLE_ID;
  style.textContent = STYLE_CSS;
  doc.head.appendChild(style);
}

function makeEl<K extends keyof HTMLElementTagNameMap>(
  doc: Document,
  tag: K,
  className: string,
  text?: string
): HTMLElementTagNameMap[K] {
  const el = doc.createElement(tag);
  el.className = className;
  if (text !== undefined) el.textContent = text;
  return el;
}

export function browserInstallGuideEnv(): InstallGuideEnv {
  const nav = navigator as Navigator & { standalone?: boolean };
  return {
    window: window as unknown as InstallGuideWindowLike,
    isSecureContext: typeof window.isSecureContext === "boolean" ? window.isSecureContext : undefined,
    userAgent: nav.userAgent,
    maxTouchPoints: nav.maxTouchPoints,
    navigatorStandalone: nav.standalone,
    matchMedia: typeof window.matchMedia === "function" ? (query) => window.matchMedia(query) : undefined,
    storage: safeLocalStorage(),
    now: () => Date.now()
  };
}

export function isInstallGuideRunningInstalled(
  env: Pick<InstallGuideEnv, "matchMedia" | "navigatorStandalone">
): boolean {
  if (env.navigatorStandalone === true) return true;
  if (!env.matchMedia) return false;
  for (const mode of DISPLAY_MODES) {
    try {
      if (env.matchMedia(`(display-mode: ${mode})`).matches) return true;
    } catch {
      // Older WebViews without display-mode support simply report "not installed".
    }
  }
  return false;
}

function readSnoozedUntil(storage: Pick<Storage, "getItem" | "setItem"> | null | undefined): number {
  try {
    const raw = storage?.getItem(INSTALL_GUIDE_SNOOZE_KEY);
    if (raw === null || raw === undefined) return 0;
    const value = Number(raw);
    return Number.isFinite(value) ? value : 0;
  } catch {
    return 0;
  }
}

export function mountInstallGuide(container: HTMLElement, options: InstallGuideOptions): InstallGuideHandle {
  const env: InstallGuideEnv = options.env ?? browserInstallGuideEnv();
  const doc = container.ownerDocument;
  const now = (): number => (env.now ? env.now() : Date.now());

  let disposed = false;
  let captured: InstallPromptEventLike | null = null;
  let hiddenForSession = false;
  let expanded = options.mode === "flow";
  let lastPromptFailed = false;

  const isIos = isIosPlatform(env.userAgent, env.maxTouchPoints ?? 0);

  const currentLocale = (): string => {
    const raw = typeof options.locale === "function" ? options.locale() : options.locale;
    const fallbackLocale =
      (doc.documentElement?.getAttribute("lang") || "") ||
      (typeof navigator !== "undefined" ? navigator.language : "") ||
      "en";
    const value = raw ?? fallbackLocale;
    return value.toLowerCase() === "zh-hans" ? "zh-Hans" : "en";
  };

  const snoozedNow = (): boolean => readSnoozedUntil(env.storage) > now();

  // The mounted app shell already has MirrorApp's own IosInstallOverlay + IosInstallButton; don't stack a
  // second iOS install card on top of it. The pre-mount #boot flow page has no MirrorApp, so it keeps iOS steps.
  const shouldShow = (): boolean =>
    !disposed &&
    !hiddenForSession &&
    !(options.mode === "floating" && isIos) &&
    env.isSecureContext !== false &&
    !isInstallGuideRunningInstalled(env) &&
    !snoozedNow();

  // Build DOM nodes once and update text/visibility on state changes so `steps` keeps a stable element
  // reference and repeated events never pile up duplicate trees.
  ensureStyles(doc);
  const root = makeEl(doc, "section", `couchcoop-pwa-guide couchcoop-pwa-guide--${options.mode}`);
  root.setAttribute("data-testid", "pwa-guide-card");
  root.setAttribute("role", "region");

  const header = makeEl(doc, "div", "couchcoop-pwa-guide__header");
  const title = makeEl(doc, "h2", "couchcoop-pwa-guide__title");
  const closeButton = makeEl(doc, "button", "couchcoop-pwa-guide__close", "×");
  closeButton.type = "button";
  closeButton.setAttribute("data-testid", "pwa-guide-dismiss");
  header.append(title, closeButton);

  const desc = makeEl(doc, "p", "couchcoop-pwa-guide__desc");

  const actions = makeEl(doc, "div", "couchcoop-pwa-guide__actions");
  const primaryButton = makeEl(doc, "button", "couchcoop-pwa-guide__primary install-button");
  primaryButton.type = "button";
  primaryButton.setAttribute("data-testid", "install-button");
  const toggleButton = makeEl(doc, "button", "couchcoop-pwa-guide__toggle");
  toggleButton.type = "button";
  toggleButton.setAttribute("data-testid", "pwa-guide-toggle");
  actions.append(primaryButton, toggleButton);

  const stepsBox = makeEl(doc, "div", "couchcoop-pwa-guide__steps");
  stepsBox.setAttribute("data-testid", "pwa-guide-steps");
  const status = makeEl(doc, "p", "couchcoop-pwa-guide__status");
  const list = makeEl(doc, "ol", "couchcoop-pwa-guide__list");
  const stepItems = [0, 1, 2].map(() => {
    const item = makeEl(doc, "li", "couchcoop-pwa-guide__step");
    list.appendChild(item);
    return item;
  });
  const hint = makeEl(doc, "p", "couchcoop-pwa-guide__hint");
  stepsBox.append(status, list, hint);

  root.append(header, desc, actions, stepsBox);

  const removeCard = (): void => {
    root.remove();
  };

  const render = (): void => {
    if (disposed || !shouldShow()) {
      removeCard();
      return;
    }
    if (root.parentNode !== container) container.appendChild(root);

    const copy = currentLocale() === "zh-Hans" ? ZH : EN;
    const hasNative = captured !== null;
    const showDescription = options.mode === "flow" || expanded;

    title.textContent = isIos ? copy.titleIos : options.mode === "flow" ? copy.titleFlow : copy.titleFloating;
    closeButton.setAttribute("aria-label", copy.closeLabel);
    closeButton.title = copy.closeLabel;
    desc.textContent = isIos ? copy.descIos : copy.descFlow;
    desc.hidden = !showDescription;

    primaryButton.textContent = hasNative && !isIos ? copy.primaryNative : copy.primaryFallback;
    primaryButton.setAttribute("aria-label", primaryButton.textContent);

    toggleButton.textContent = expanded ? copy.collapseSteps : copy.expandSteps;
    toggleButton.setAttribute("aria-expanded", String(expanded));

    stepsBox.hidden = !expanded;

    let steps: readonly string[] = copy.manualSteps;
    let statusText = copy.manualStatus;
    if (isIos) {
      steps = copy.iosSteps;
      statusText = copy.descIos;
    } else if (hasNative) {
      steps = copy.nativeSteps;
      statusText = lastPromptFailed ? copy.promptFailedHint : copy.nativeStatus;
    }
    status.textContent = statusText;
    stepItems.forEach((item, index) => {
      item.textContent = steps[index] ?? "";
    });

    const embedded = !isIos && !hasNative && /MicroMessenger|QQ\//i.test(env.userAgent ?? "");
    hint.hidden = !embedded;
    hint.textContent = embedded ? copy.embeddedBrowserHint : "";
  };

  const hideInstalled = (): void => {
    captured = null;
    hiddenForSession = true;
    removeCard();
  };

  const onBeforeInstallPrompt = (event: Event): void => {
    if (disposed) return;
    const candidate = event as unknown as InstallPromptEventLike;
    if (!candidate || typeof candidate.prompt !== "function") return;
    try {
      candidate.preventDefault();
    } catch {
      // Some synthetic test events are not cancelable; capturing still works.
    }
    captured = candidate;
    render();
  };

  const onAppInstalled = (): void => {
    if (disposed) return;
    hideInstalled();
  };

  const onDisplayModeChange = (): void => {
    if (disposed) return;
    if (isInstallGuideRunningInstalled(env)) hideInstalled();
  };

  const onToggle = (): void => {
    expanded = !expanded;
    render();
  };

  const scrollStepsIntoView = (): void => {
    try {
      stepsBox.scrollIntoView?.({ behavior: "smooth", block: "nearest" });
    } catch {
      // jsdom and older WebViews may not implement smooth scrolling.
    }
  };

  const onPrimaryClick = async (): Promise<void> => {
    if (disposed || hiddenForSession) return;
    const event = captured;
    if (!event) {
      expanded = true;
      render();
      scrollStepsIntoView();
      return;
    }

    // `BeforeInstallPromptEvent` is single-use: detach it before the first await so a double tap can
    // never call `prompt()` twice on the same event.
    captured = null;
    render();

    let accepted = false;
    try {
      await event.prompt();
      const choice = await event.userChoice;
      accepted = choice?.outcome === "accepted";
    } catch {
      accepted = false;
    }
    if (disposed) return;

    if (accepted) {
      hideInstalled();
      return;
    }

    // Dismissed or rejected: keep the card up, open the manual steps and tell the player what to do next.
    expanded = true;
    lastPromptFailed = true;
    render();
    scrollStepsIntoView();
  };

  const onDismiss = (): void => {
    if (disposed) return;
    hiddenForSession = true;
    captured = null;
    try {
      env.storage?.setItem(INSTALL_GUIDE_SNOOZE_KEY, String(now() + INSTALL_GUIDE_SNOOZE_MS));
    } catch {
      // Private mode / quota errors: hiding for this session still works.
    }
    removeCard();
  };

  env.window.addEventListener("beforeinstallprompt", onBeforeInstallPrompt as (event: Event) => void);
  env.window.addEventListener("appinstalled", onAppInstalled as (event: Event) => void);
  closeButton.addEventListener("click", onDismiss);
  primaryButton.addEventListener("click", () => void onPrimaryClick());
  toggleButton.addEventListener("click", onToggle);

  const mediaQueries: InstallGuideMediaQueryListLike[] = [];
  if (env.matchMedia) {
    for (const mode of DISPLAY_MODES) {
      try {
        const query = env.matchMedia(`(display-mode: ${mode})`);
        query.addEventListener?.("change", onDisplayModeChange);
        mediaQueries.push(query);
      } catch {
        // Ignore UAs that reject display-mode queries.
      }
    }
  }

  render();

  return {
    get hasNativePrompt(): boolean {
      return captured !== null;
    },
    dispose(): void {
      if (disposed) return;
      disposed = true;
      env.window.removeEventListener("beforeinstallprompt", onBeforeInstallPrompt as (event: Event) => void);
      env.window.removeEventListener("appinstalled", onAppInstalled as (event: Event) => void);
      for (const query of mediaQueries) query.removeEventListener?.("change", onDisplayModeChange);
      closeButton.removeEventListener("click", onDismiss);
      captured = null;
      removeCard();
    }
  };
}
