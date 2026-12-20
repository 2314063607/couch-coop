using CouchCoop.Mod.Runtime;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Keeps a spawned seat process alive across the normal end of a multiplayer run and lets the host bring that
/// same process back for the next lobby. The host owns the process lifetime; the seat only enters standby after
/// the game's normal end-of-run disconnect and leaves standby when the host requests the next join.
/// </summary>
internal static class HeadlessGameContinuity
{
    private static int _standby;
    private static int _allowAutoJoin = 1;
    private static int _rejoinRequested;
    private static int _returnScheduled;
    private static long _lastRejoinGeneration;

    /// <summary>Whether status reports should describe this seat as intentionally waiting between games.</summary>
    internal static bool Standby => Volatile.Read(ref _standby) != 0;

    /// <summary>Whether the game's normal command-line auto-join path may run when the main menu appears.</summary>
    internal static bool AllowAutoJoin => Volatile.Read(ref _allowAutoJoin) != 0;

    /// <summary>True once the host has asked this seat to reconnect, until the new client starts connecting.</summary>
    internal static bool RejoinRequested => Volatile.Read(ref _rejoinRequested) != 0 && Standby;

    internal static bool ShouldEnterStandby(NetError reason, bool selfInitiated)
        => reason is NetError.QuitGameOver or NetError.HostAbandoned
            || (reason == NetError.Quit && !selfInitiated);

    internal static bool TryScheduleReturn() => Interlocked.Exchange(ref _returnScheduled, 1) == 0;

    internal static void ExecuteStandbyMenuTransition(bool hasMainMenu, Action returnToMainMenuAfterRun, Action reloadMainMenu)
    {
        if (!hasMainMenu)
            returnToMainMenuAfterRun();
        else if (RejoinRequested)
            reloadMainMenu();
    }

    internal static void EnterStandby()
    {
        // A host request can arrive before the end-of-run disconnect callback. Carry that request through
        // standby instead of wiping it, so the menu that follows reconnects automatically.
        Volatile.Write(ref _allowAutoJoin, Volatile.Read(ref _rejoinRequested) != 0 ? 1 : 0);
        if (Interlocked.Exchange(ref _standby, 1) == 0)
            CouchCoopLog.Stderr("headless seat entering standby after the host ended the game");
    }

    internal static void ScheduleReturnToMainMenu()
    {
        if (!TryScheduleReturn()) return;
        GameMainThread.Invoke(() =>
        {
            GameDeferred.Post(() =>
            {
                if (NGame.Instance is { } game)
                {
                    ExecuteStandbyMenuTransition(
                        hasMainMenu: game.MainMenu is not null,
                        returnToMainMenuAfterRun: () => _ = game.ReturnToMainMenuAfterRun(),
                        reloadMainMenu: () => game.ReloadMainMenu());
                }
            });
            return true;
        });
    }

    internal static void RequestRejoin(long generation)
    {
        if (generation <= 0 || generation <= Interlocked.Read(ref _lastRejoinGeneration)) return;
        Interlocked.Exchange(ref _lastRejoinGeneration, generation);
        Volatile.Write(ref _rejoinRequested, 1);
        Volatile.Write(ref _allowAutoJoin, 1);
        CouchCoopLog.Stderr($"headless seat requested to join the next game generation={generation}");

        if (!Standby) return;
        GameMainThread.Invoke(() =>
        {
            GameDeferred.Post(() =>
            {
                if (NGame.Instance is { MainMenu: not null } game)
                    game.ReloadMainMenu();
            });
            return true;
        });
    }

    internal static void NoteRejoinStarted()
    {
        if (Interlocked.Exchange(ref _standby, 0) != 0)
            CouchCoopLog.Stderr("headless seat reconnecting for the next game");
        Interlocked.Exchange(ref _rejoinRequested, 0);
        Interlocked.Exchange(ref _returnScheduled, 0);
    }

    internal static void ResetForTests()
    {
        Volatile.Write(ref _standby, 0);
        Volatile.Write(ref _allowAutoJoin, 1);
        Volatile.Write(ref _rejoinRequested, 0);
        Interlocked.Exchange(ref _returnScheduled, 0);
        Interlocked.Exchange(ref _lastRejoinGeneration, 0);
    }
}
