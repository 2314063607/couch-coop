using System.Globalization;
using System.Runtime.InteropServices;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using Spirectl.Sts2.Embedding;

namespace CouchCoop.Mod.Custom;

/// <summary>
/// Seat-only, event-driven memory hygiene for idle transitions (capture disarm, failed arm, native disconnect
/// or inter-run standby). Installed only in a <see cref="CouchCoopMod.IsHeadlessClient"/> process.
/// </summary>
/// <remarks>
/// <para><b>Scope and invariants.</b> Never runs on the host, never creates a repeating timer, never stops or
/// respawns a seat process, and never touches textures, fonts, Spine caches, viewport layout or render quality.
/// All engine-touching work is deferred once to the game main thread through <see cref="GameDeferred.Post"/>,
/// and repeated requests are coalesced plus rate-limited by a minimum interval.</para>
///
/// <para><b>Viewport / presentation knobs (intentionally NOT modified here).</b>
/// <c>HeadlessViewportConfigurator.TargetSize</c> is <c>private static readonly</c> and is baked into mirror
/// reassertion and <c>ContentScaleSize</c> (<c>HeadlessViewportConfigurator.cs</c>), so rewriting it at runtime
/// would fight mirror reassertion and change layout. A player who wants to bound the seat's armed presentation
/// width (and therefore its capture pixel memory) should use the EXISTING host-read switch
/// <c>COUCHCOOP_RENDER_STREAM_MAX_WIDTH</c> (<c>StreamingSeatLaunch.MaxPresentationWidthEnvironmentVariable</c>),
/// set on the HOST before seats are launched: it is clamped to [1920, 5400] and defaults to 2520. Note its floor
/// is 1920, so it caps wide-screen growth rather than shrinking 16:9. Likewise the existing host-read
/// <c>COUCHCOOP_RENDER_STREAM_PRELOAD=off</c> disables the lobby atlas resource hints without changing picture
/// quality (textures still stream/load on demand).</para>
///
/// <para><b>Optional environment levers (read inside the seat; both survive seat launch env filtering):</b></para>
/// <list type="bullet">
/// <item><c>COUCHCOOP_SEAT_MEMORY_CLEANUP</c>: unset or <c>on</c>/<c>1</c>/<c>true</c> enables cleanup once
/// <c>Attach</c> is called; <c>off</c>/<c>0</c>/<c>false</c> disables it. Invalid values fall back to enabled.</item>
/// <item><c>COUCHCOOP_SEAT_CLEANUP_MIN_INTERVAL_MS</c>: minimum milliseconds between cleanup passes; default
/// 30000. Unset, non-integer or non-positive values use the default; positive values are clamped to
/// [10000, 600000] so a typo cannot cause frequent blocking collections.</item>
/// </list>
/// </remarks>
public static class SeatMemoryHygiene
{
    public const string CleanupEnvironmentVariable = "COUCHCOOP_SEAT_MEMORY_CLEANUP";
    public const string CleanupMinIntervalEnvironmentVariable = "COUCHCOOP_SEAT_CLEANUP_MIN_INTERVAL_MS";

    public const int DefaultMinIntervalMs = 30_000;
    public const int MinimumAllowedIntervalMs = 10_000;
    public const int MaximumAllowedIntervalMs = 600_000;

    internal const long WorkingSetIdleThresholdMs = 5_000;
    private const long WorkingSetMinIntervalMs = 300_000;
    private const string CaptureSingletonName = "RenderStreamCapture";

    private static readonly object Gate = new();
    private static readonly List<(string Signal, Godot.Callable Callback)> SignalConnections = [];
    private static readonly CleanupThrottle Throttle = new();
    private static IDisposable? _runtimeSubscription;
    private static bool _godotHookScheduled;
    private static bool _captureSignalsHooked;
    private static volatile bool _isAttached;
    private static volatile bool _captureArmed;
    private static int _nativeDisconnected;
    private static int _cleanupQueued;
    private static int _cleanupCount;
    private static long _lastWorkingSetTrimMs;

    /// <summary>True once this seat process accepted <see cref="Attach()"/> with cleanup enabled.</summary>
    public static bool IsAttached => _isAttached;

    /// <summary>Total cleanup passes actually executed (after throttling).</summary>
    public static int CleanupCount => Volatile.Read(ref _cleanupCount);

    /// <summary>
    /// Idempotently attaches seat-only signal hooks (capture armed/disarmed/arm_failed). Only effective in a
    /// headless client process with cleanup enabled; a host process is a strict no-op. Call the
    /// <see cref="Attach(CouchCoopRuntimeHost)"/> overload to also subscribe native connection events.
    /// </summary>
    public static void Attach() => Attach(null);

    /// <summary>
    /// Idempotently attaches capture signal hooks and, when <paramref name="runtime"/> is supplied and not yet
    /// subscribed, subscribes <see cref="CouchCoopRuntimeHost.SubscribeMultiplayerConnection"/> so a transition
    /// to <see cref="MultiplayerConnectionPhase.Disconnected"/> also triggers one safe cleanup pass.
    /// </summary>
    public static void Attach(CouchCoopRuntimeHost? runtime)
    {
        if (!ShouldRunForProcess(CouchCoopMod.IsHeadlessClient,
                System.Environment.GetEnvironmentVariable(CleanupEnvironmentVariable)))
        {
            return;
        }

        lock (Gate)
        {
            _isAttached = true;

            if (runtime is not null && _runtimeSubscription is null)
            {
                try
                {
                    _runtimeSubscription = runtime.SubscribeMultiplayerConnection(OnMultiplayerConnection);
                }
                catch (Exception exception)
                {
                    CouchCoopLog.Stderr(
                        $"[seat-mem] connection event subscription unavailable: {exception.GetType().Name}: {exception.Message}");
                }
            }

            if (!_godotHookScheduled && CouchCoopMod.EngineAvailable)
            {
                _godotHookScheduled = true;
                try
                {
                    SceneTreeInstall.Start("[seat-mem] capture-signal hook", (_, _) => HookCaptureSignalsOnMainThread());
                }
                catch (Exception exception)
                {
                    _godotHookScheduled = false;
                    CouchCoopLog.Stderr(
                        $"[seat-mem] capture signal hook schedule failed: {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Runs one idempotent, throttled cleanup pass on the game main thread (deferred one frame). Safe to call
    /// repeatedly from existing event callbacks. No-op on the host, when disabled by environment, or when no
    /// Godot engine is available.
    /// </summary>
    public static void RunSafeCleanupOnce(string reason)
    {
        if (!ShouldRunForProcess(CouchCoopMod.IsHeadlessClient,
                System.Environment.GetEnvironmentVariable(CleanupEnvironmentVariable)))
        {
            return;
        }
        if (!CouchCoopMod.EngineAvailable || CouchCoopMod.HostExiting) return;

        if (Interlocked.Exchange(ref _cleanupQueued, 1) != 0) return;
        try
        {
            var posted = GameDeferred.Post(() =>
            {
                Interlocked.Exchange(ref _cleanupQueued, 0);
                try
                {
                    RunCleanupOnMainThread(string.IsNullOrWhiteSpace(reason) ? "unspecified" : reason.Trim());
                }
                catch (Exception exception)
                {
                    CouchCoopLog.Stderr(
                        $"[seat-mem] cleanup pass skipped after error: {exception.GetType().Name}: {exception.Message}");
                }
            });
            if (!posted) Interlocked.Exchange(ref _cleanupQueued, 0);
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref _cleanupQueued, 0);
            CouchCoopLog.Stderr($"[seat-mem] cleanup post failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static void OnMultiplayerConnection(MultiplayerConnectionSnapshot snapshot)
    {
        if (!CouchCoopMod.IsHeadlessClient) return;
        Volatile.Write(ref _nativeDisconnected,
            snapshot.Phase == MultiplayerConnectionPhase.Disconnected ? 1 : 0);
        if (snapshot.Phase == MultiplayerConnectionPhase.Disconnected)
            RunSafeCleanupOnce("native-disconnected");
    }

    // Main-thread only: invoked via SceneTreeInstall once the root exists.
    private static void HookCaptureSignalsOnMainThread()
    {
        lock (Gate)
        {
            if (_captureSignalsHooked) return;
            if (!CouchCoopMod.EngineAvailable || Godot.Engine.GetMainLoop() is not Godot.SceneTree) return;
            if (!Godot.Engine.HasSingleton(CaptureSingletonName)) return;
            var singleton = Godot.Engine.GetSingleton(CaptureSingletonName);
            if (singleton is null || !Godot.GodotObject.IsInstanceValid(singleton)) return;

            var connections = new (string Signal, Godot.Callable Callback)[]
            {
                // Connect directly to the singleton rather than GodotRenderStreamCapture.Subscribe so we do
                // not re-trigger GrcAudioCue side effects a second time on every arm/disarm.
                ("armed", Godot.Callable.From<Godot.Variant>(_ => { _captureArmed = true; })),
                ("disarmed", Godot.Callable.From<Godot.Variant>(_ =>
                {
                    _captureArmed = false;
                    RunSafeCleanupOnce("capture-disarmed");
                })),
                ("arm_failed", Godot.Callable.From<string>(_ =>
                {
                    _captureArmed = false;
                    RunSafeCleanupOnce("capture-arm-failed");
                })),
            };

            var added = new List<(string Signal, Godot.Callable Callback)>();
            foreach (var (signal, callback) in connections)
            {
                if (!singleton.HasSignal(signal))
                {
                    CouchCoopLog.Stderr($"[seat-mem] capture signal '{signal}' missing; skipping hook");
                    continue;
                }
                if (singleton.Connect(signal, callback) != Godot.Error.Ok)
                {
                    CouchCoopLog.Stderr($"[seat-mem] capture signal '{signal}' connect failed; skipping hook");
                    continue;
                }
                added.Add((signal, callback));
            }

            SignalConnections.AddRange(added);
            _captureSignalsHooked = true;
        }
    }

    // Main-thread only, reached solely via GameDeferred.Post in a real game process.
    private static void RunCleanupOnMainThread(string reason)
    {
        if (!ShouldRunForProcess(CouchCoopMod.IsHeadlessClient,
                System.Environment.GetEnvironmentVariable(CleanupEnvironmentVariable)))
        {
            return;
        }
        if (CouchCoopMod.HostExiting) return;

        var minInterval = ParseMinIntervalMs(
            System.Environment.GetEnvironmentVariable(CleanupMinIntervalEnvironmentVariable));
        if (!Throttle.TryAcquire(System.Environment.TickCount64, minInterval)) return;

        // Existing safe native-heap release: glibc malloc_trim(0) on Linux; latches itself off on Windows.
        HeadlessMallocTrim.Trim();

        // One-shot blocking collection WITHOUT heap compaction: frees dead managed objects (and LOH pages the
        // runtime can release) on a teardown/standby transition without compacting pinned Godot handles.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: true, compacting: false);

        var wsTrimmed = false;
        if (ShouldTrimWorkingSet(OperatingSystem.IsWindows(), _captureArmed, HeadlessGameContinuity.Standby,
                Volatile.Read(ref _nativeDisconnected) != 0, HeadlessIdleActivity.MsSinceActivity()))
        {
            var lastWs = Interlocked.Read(ref _lastWorkingSetTrimMs);
            var nowMs = System.Environment.TickCount64;
            if (lastWs == 0 || nowMs - lastWs >= WorkingSetMinIntervalMs)
            {
                wsTrimmed = TryTrimOwnWorkingSet(nowMs);
            }
        }

        Interlocked.Increment(ref _cleanupCount);
        CouchCoopLog.Info(
            $"[seat-mem] safe cleanup done reason={reason} count={CleanupCount} working_set_trimmed={wsTrimmed}");
    }

    // Windows-only, current-process pseudo-handle only. (-1, -1) returns free pages to the standby/modified
    // lists rather than paging them to disk. Strictly gated on !captureArmed, idle >= 5s and standby/disconnect.
    private static bool TryTrimOwnWorkingSet(long nowMs)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var handle = GetCurrentProcess();
            if (handle == IntPtr.Zero) return false;
            var ok = SetProcessWorkingSetSize(handle, new IntPtr(-1), new IntPtr(-1));
            if (ok) System.Threading.Interlocked.Exchange(ref _lastWorkingSetTrimMs, nowMs);
            return ok;
        }
        catch (Exception exception) when (exception is DllNotFoundException
            or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    internal static bool ParseCleanupEnabled(string? raw)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "off" or "0" or "false": return false;
            default: return true;
        }
    }

    internal static int ParseMinIntervalMs(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultMinIntervalMs;
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value <= 0)
            return DefaultMinIntervalMs;
        return Math.Clamp(value, MinimumAllowedIntervalMs, MaximumAllowedIntervalMs);
    }

    internal static bool ShouldRunForProcess(bool isHeadlessClient, string? cleanupRaw)
        => isHeadlessClient && ParseCleanupEnabled(cleanupRaw);

    internal static bool ShouldTrimWorkingSet(
        bool isWindows, bool captureArmed, bool standby, bool nativeDisconnected, long idleMs)
        => isWindows && !captureArmed && (standby || nativeDisconnected) && idleMs >= WorkingSetIdleThresholdMs;

    /// <summary>Minimum-interval throttle (in-memory only; no timer, no state polling).</summary>
    internal sealed class CleanupThrottle
    {
        private readonly object _gate = new();
        private bool _hasRun;
        private long _lastRunMs;

        internal bool TryAcquire(long nowMs, int minIntervalMs)
        {
            lock (_gate)
            {
                if (_hasRun && nowMs - _lastRunMs < minIntervalMs) return false;
                _hasRun = true;
                _lastRunMs = nowMs;
                return true;
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(
        IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);
}
