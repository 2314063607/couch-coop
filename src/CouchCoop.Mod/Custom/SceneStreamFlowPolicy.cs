namespace CouchCoop.Mod.Custom;

internal static class SceneStreamFlowPolicy
{
    internal const int MaxSceneCredits = 2;
    internal const int SceneAckTimeoutProbeCredits = 1;
    internal const long SceneAckTimeoutMs = 1500;

    /// <summary>
    /// Whether a zero-credit window has waited long enough without an ack to grant a probe. When a positive
    /// smoothed ack round-trip interval is supplied, the threshold adapts to 3x that interval clamped to
    /// [350ms, 1500ms]; a non-positive (or unknown) value preserves the fixed 1500ms default.
    /// </summary>
    internal static bool AckTimedOut(int credits, long elapsedMs, double smoothedAckRttMs = 0)
    {
        var thresholdMs = smoothedAckRttMs > 0
            ? Math.Clamp(smoothedAckRttMs * 3.0, 350.0, SceneAckTimeoutMs)
            : SceneAckTimeoutMs;
        return credits <= 0 && elapsedMs >= thresholdMs;
    }

    internal static int GrantTimeoutProbe(int credits)
        => credits > 0 ? Math.Min(credits, MaxSceneCredits) : SceneAckTimeoutProbeCredits;

    internal static int SpendCredit(int credits, bool frameTaken)
        => frameTaken
            ? Math.Max(Math.Min(credits, MaxSceneCredits) - 1, 0)
            : Math.Clamp(credits, 0, MaxSceneCredits);

    internal static int GrantCreditAfterAck(int credits)
        => credits >= MaxSceneCredits ? MaxSceneCredits : Math.Max(credits, 0) + 1;

    internal static int RestoreUnsentCredit(int credits)
        => GrantCreditAfterAck(credits);
}
