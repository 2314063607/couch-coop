namespace CouchCoop.Mod.Custom;

internal static class SceneStreamFlowPolicy
{
    internal const int MaxSceneCredits = 2;
    internal const int SceneAckTimeoutProbeCredits = 1;
    internal const long SceneAckTimeoutMs = 1500;

    internal static bool AckTimedOut(int credits, long elapsedMs)
        => credits <= 0 && elapsedMs >= SceneAckTimeoutMs;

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
