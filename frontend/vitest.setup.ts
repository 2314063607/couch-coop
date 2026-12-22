// Node 26 exposes a localStorage global that is unavailable without --localstorage-file. Vitest's jsdom
// environment then leaves the test global undefined even though browser code (and most specs) use it as a
// synchronous Storage. Supply the same small API only when the environment failed to provide one.
class MemoryStorage {
  private readonly values = new Map<string, string>();

  get length(): number { return this.values.size; }
  clear(): void { this.values.clear(); }
  getItem(key: string): string | null { return this.values.get(key) ?? null; }
  key(index: number): string | null { return [...this.values.keys()][index] ?? null; }
  removeItem(key: string): void { this.values.delete(key); }
  setItem(key: string, value: string): void { this.values.set(key, String(value)); }
}

function ensureStorage(name: "localStorage" | "sessionStorage"): void {
  let current: unknown;
  try {
    current = (globalThis as unknown as Record<string, unknown>)[name];
  } catch {
    current = undefined;
  }
  if (current !== undefined && current !== null) return;

  const storage = new MemoryStorage();
  Object.defineProperty(globalThis, name, {
    configurable: true,
    enumerable: true,
    writable: true,
    value: storage
  });
  const targetWindow = (globalThis as unknown as { window?: Record<string, unknown> }).window;
  if (targetWindow && targetWindow !== (globalThis as unknown as Record<string, unknown>)) {
    Object.defineProperty(targetWindow, name, {
      configurable: true,
      enumerable: true,
      writable: true,
      value: storage
    });
  }
}

ensureStorage("localStorage");
ensureStorage("sessionStorage");
