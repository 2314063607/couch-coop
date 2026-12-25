using System.Reflection;
using CouchCoop.Mod.Session;
using Suspender = CouchCoop.Mod.Session.CouchCoopHeadlessVisualSuspender;

namespace CouchCoop.Mod.Tests;

/// <summary>
/// Idle FPS policy must not drop a seat to its 8 FPS idle cap while a render-stream viewer is consuming the
/// stream, must restore an already-throttled seat on the next decision once the stream is active, and must
/// keep the original idle throttle for pure DOM-mirror seats with no stream viewer.
/// Pure managed state only: no Godot native calls, no timers, no sleeping.
/// </summary>
public static class IdleStreamViewerTests
{
    public static void Run()
    {
        ActiveStreamSuppressesIdleThrottlePastThreshold();
        StreamActivationRestoresAlreadyThrottledSeat();
        PureDomMirrorStillThrottlesWhenIdle();
        StreamExitHoldCoversDisarmTransition();
        Console.WriteLine("IdleStreamViewerTests: 4 tests passed");
    }

    private static void ActiveStreamSuppressesIdleThrottlePastThreshold()
    {
        using var scope = new SavedStreamState();
        // Simulate HeadlessViewportConfigurator.StreamOwnsPresentation = true on the real Presentation object.
        scope.SetStreamOwnsPresentation(true);
        HeadlessIdleActivity.SetLastActivityMsForTests(Environment.TickCount64 - 5000);
        var msSince = HeadlessIdleActivity.MsSinceActivity();
        Assert(msSince >= 1000, "test setup must place last activity beyond the 1000ms idle threshold");

        Assert(Suspender.IsRenderStreamActiveNow(), "StreamOwnsPresentation=true makes the stream active");
        Assert(!Suspender.ShouldIdleFpsThrottle(hasPendingLoads: false, msSinceActivity: msSince, streamActive: true),
            "active stream prevents idle throttle even after >1000ms without input or DOM deltas");
        Assert(Suspender.ComputeIdleFpsAction(fpsThrottled: false, hasPendingLoads: false, msSinceActivity: msSince, streamActive: true)
            == Suspender.IdleFpsAction.None, "active unthrottled stream seat keeps its baseline frame rate");

        // Also cover the cross-thread viewer flag independently of StreamOwnsPresentation.
        scope.SetStreamOwnsPresentation(false);
        scope.SetFpsThrottled(false);
        Suspender.SetRenderStreamViewerActive(true);
        Assert(Suspender.IsRenderStreamActiveNow(), "viewer-active push flag also marks the stream active");
        Assert(!Suspender.ShouldIdleFpsThrottle(false, 10000, Suspender.IsRenderStreamActiveNow()),
            "viewer-active flag holds baseline FPS past the idle threshold");
        Suspender.SetRenderStreamViewerActive(false);
    }

    private static void StreamActivationRestoresAlreadyThrottledSeat()
    {
        using var scope = new SavedStreamState();
        // Previously dropped to the 8 FPS idle cap (fpsThrottled=true, msSinceActivity well past 1000ms).
        HeadlessIdleActivity.SetLastActivityMsForTests(Environment.TickCount64 - 8000);
        var msSince = HeadlessIdleActivity.MsSinceActivity();

        Assert(Suspender.ComputeIdleFpsAction(fpsThrottled: true, hasPendingLoads: false, msSinceActivity: msSince, streamActive: true)
            == Suspender.IdleFpsAction.RestoreBaseline,
            "already-throttled seat is told to restore baseline (not merely skip throttling) once stream is active");

        // Exercise the Tick branch condition shape: !idle && (_suspended || _fpsThrottled) -> Resume().
        scope.SetStreamOwnsPresentation(true);
        Assert(Suspender.IsRenderStreamActiveNow(), "stream is active through the real presentation flag");
        var idle = Suspender.ShouldIdleFpsThrottle(false, msSince, Suspender.IsRenderStreamActiveNow());
        Assert(!idle, "Tick computes non-idle when the stream is active despite stale HeadlessIdleActivity");
        Assert(Suspender.ComputeIdleFpsAction(true, false, msSince, Suspender.IsRenderStreamActiveNow())
            == Suspender.IdleFpsAction.RestoreBaseline, "Tick decision restores a throttled seat on the very next tick");
    }

    private static void PureDomMirrorStillThrottlesWhenIdle()
    {
        using var scope = new SavedStreamState();
        scope.SetStreamOwnsPresentation(false);
        scope.SetViewerFlag(false);
        scope.SetLastStreamActiveMs(0);
        Assert(!Suspender.IsRenderStreamActiveNow(), "a pure DOM mirror seat has no active render stream");

        Assert(Suspender.ShouldIdleFpsThrottle(hasPendingLoads: false, msSinceActivity: 1001, streamActive: false),
            "pure DOM seat over 1000ms with no pending loads is idle");
        Assert(Suspender.ComputeIdleFpsAction(fpsThrottled: false, hasPendingLoads: false, msSinceActivity: 1001, streamActive: false)
            == Suspender.IdleFpsAction.ApplyIdleThrottle, "idle DOM seat applies the 8 FPS idle throttle");
        Assert(Suspender.ComputeIdleFpsAction(fpsThrottled: true, hasPendingLoads: false, msSinceActivity: 2000, streamActive: false)
            == Suspender.IdleFpsAction.None, "already-throttled idle DOM seat stays throttled");

        // Existing non-idle guards for DOM seats are preserved.
        Assert(!Suspender.ShouldIdleFpsThrottle(false, 999, false), "999ms is still below the 1000ms idle threshold");
        Assert(!Suspender.ShouldIdleFpsThrottle(true, 5000, false), "pending asset loads still hold the active frame rate");
        Assert(Suspender.ComputeIdleFpsAction(true, false, 999, false) == Suspender.IdleFpsAction.RestoreBaseline,
            "DOM scene/input activity before the threshold restores an already-throttled seat");
    }

    private static void StreamExitHoldCoversDisarmTransition()
    {
        using var scope = new SavedStreamState();
        var now = Environment.TickCount64;
        Assert(Suspender.ComputeStreamActivityHold(true, false, now, now, 2000), "stream presentation owns stream-active state");
        Assert(Suspender.ComputeStreamActivityHold(false, true, now, now, 2000), "viewer flag holds stream-active state");
        Assert(Suspender.ComputeStreamActivityHold(false, false, now, now + 1999, 2000),
            "brief exit hold bridges Disarmed presentation restore into mirror resume");
        Assert(!Suspender.ComputeStreamActivityHold(false, false, now, now + 2000, 2000),
            "after the exit hold a pure mirror seat returns to ordinary idle throttling");
        Assert(!Suspender.ComputeStreamActivityHold(false, false, 0, now + 50000, 2000),
            "a seat that never streamed is never held active by the exit hold");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"IdleStreamViewerTests: {message}");
    }

    // Restores every touched process-wide field so suites sharing the test process never observe leaked state.
    private sealed class SavedStreamState : IDisposable
    {
        private readonly bool _ownsPresentation;
        private readonly bool _viewerActive;
        private readonly bool _fpsThrottled;
        private readonly long _lastStreamActiveMs;

        private static readonly object PresentationOwner =
            typeof(HeadlessViewportConfigurator)
                .GetField("PresentationOwner", BindingFlags.Static | BindingFlags.NonPublic)!
                .GetValue(null)!;

        private static readonly FieldInfo OwnsPresentationField =
            PresentationOwner.GetType().GetField("_streamOwnsPresentation", BindingFlags.Instance | BindingFlags.NonPublic)!;

        public SavedStreamState()
        {
            _ownsPresentation = HeadlessViewportConfigurator.StreamOwnsPresentation;
            _viewerActive = (bool)Field("_renderStreamViewerActive").GetValue(null)!;
            _fpsThrottled = (bool)Field("_fpsThrottled").GetValue(null)!;
            _lastStreamActiveMs = (long)Field("_lastStreamActiveMs").GetValue(null)!;
            // Ensure tests never post deferred Engine.MaxFps writes into a headless test process.
            SetFpsThrottled(false);
        }

        public void SetStreamOwnsPresentation(bool value) => OwnsPresentationField.SetValue(PresentationOwner, value);
        public void SetViewerFlag(bool value) => Field("_renderStreamViewerActive").SetValue(null, value);
        public void SetFpsThrottled(bool value) => Field("_fpsThrottled").SetValue(null, value);
        public void SetLastStreamActiveMs(long value) => Field("_lastStreamActiveMs").SetValue(null, value);

        public void Dispose()
        {
            SetStreamOwnsPresentation(_ownsPresentation);
            SetViewerFlag(_viewerActive);
            SetFpsThrottled(_fpsThrottled);
            SetLastStreamActiveMs(_lastStreamActiveMs);
            HeadlessIdleActivity.Mark();
        }

        private static FieldInfo Field(string name)
            => typeof(Suspender).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!;
    }
}
