using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using CouchCoop.Mod.Session;

/// <summary>
/// Regression coverage for the retained-seat port leak: Windows Process.Start inherits every inheritable handle
/// into a child, and Godot's WinSock ENet socket is inheritable. These tests prove a deliberately inheritable
/// handle reaches a normal child and does NOT reach one started by <see cref="WindowsSeatProcessLauncher"/>.
/// </summary>
internal static class WindowsSeatProcessLauncherTests
{
    internal const string Verb = "windows-seat-launch";
    internal const string ChildVerb = "windows-seat-launch-child";
    internal const string SleepChildVerb = "windows-seat-launch-sleep";
    private const string EnvironmentProbe = "COUCHCOOP_WINDOWS_LAUNCH_PROBE";
    private const string EnvironmentValue = "seat-env";
    private static int _checks;

    internal static void Run()
    {
        var block = WindowsSeatProcessLauncher.BuildEnvironmentBlock(
        [
            new KeyValuePair<string, string?>("Seat_B", "2"),
            new KeyValuePair<string, string?>("seat_a", "1"),
            new KeyValuePair<string, string?>("REMOVED", null),
            new KeyValuePair<string, string?>("", "ignored"),
        ]);
        Check(new string(block) == "seat_a=1\0Seat_B=2\0\0",
            "environment block is case-insensitively sorted, NUL-delimited and double-NUL-terminated");

        Check(WindowsSeatProcessLauncher.BuildCommandLine(@"C:\Program Files\Slay the Spire 2\SlayTheSpire2.exe", "--headless")
              == @"""C:\Program Files\Slay the Spire 2\SlayTheSpire2.exe"" --headless",
            "executable path with spaces is quoted and caller arguments remain intact");

        var redirected = new ProcessStartInfo(@"C:\Windows\System32\cmd.exe") { RedirectStandardOutput = true };
        Check(Throws<NotSupportedException>(() => WindowsSeatProcessLauncher.Start(redirected)),
            "the no-inheritance path refuses redirected stdio instead of silently dropping it");

        if (OperatingSystem.IsWindows())
            RunInheritanceProbe();
        else
            Console.WriteLine("Windows no-inheritance live probe: skipped (not Windows)");

        Console.WriteLine($"windows seat launcher: {_checks} passed.");
    }

    /// <summary>Child half: exit 0 when the probe handle is valid/inherited, 2 when it is absent.</summary>
    internal static int RunInheritanceChild(string rawHandle)
    {
        if (!long.TryParse(rawHandle, out var value) || value <= 0 || value > int.MaxValue)
            return 64;
        if (Environment.GetEnvironmentVariable(EnvironmentProbe) != EnvironmentValue)
            return 65;
        return GetHandleInformation(new IntPtr(value), out _) ? 0 : 2;
    }

    private static void RunInheritanceProbe()
    {
        var attributes = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = true,
        };
        var probe = CreateEventW(ref attributes, manualReset: true, initialState: false, name: null);
        if (probe == IntPtr.Zero || probe == new IntPtr(-1))
            throw new InvalidOperationException("Could not create the inheritable probe event: " + Marshal.GetLastPInvokeError());

        try
        {
            var rawHandle = probe.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);

            // Baseline: Process.Start must actually inherit this handle. If that ever stops being true, this
            // assertion tells us the regression probe has gone stale rather than passing by accident.
            using (var inherited = Process.Start(ChildStartInfo(rawHandle))!)
            {
                Check(inherited.WaitForExit(5000) && inherited.ExitCode == 0,
                    "baseline Process.Start passes an inheritable handle to its child");
            }

            using (var isolated = WindowsSeatProcessLauncher.Start(ChildStartInfo(rawHandle)))
            {
                Check(isolated.WaitForExit(5000) && isolated.ExitCode == 2,
                    "no-inheritance launcher withholds the host's inheritable socket-like handle and preserves the seat environment");
            }

            using (var sleeper = WindowsSeatProcessLauncher.Start(StartInfoFor($"{SleepChildVerb} 30000")))
            using (var owned = new WindowsOsHeadlessProcess(sleeper))
            {
                Check(!owned.HasExited, "Windows seat wrapper reports a live seat as running");
                owned.Kill();
                Check(owned.HasExited, "Windows seat wrapper's hard stop terminates the seat");
            }
        }
        finally
        {
            CloseHandle(probe);
        }
    }

    private static ProcessStartInfo ChildStartInfo(string rawHandle)
        => StartInfoFor($"{ChildVerb} {rawHandle}");

    private static ProcessStartInfo StartInfoFor(string command)
    {
        var host = Environment.ProcessPath
            ?? throw new InvalidOperationException("The test process path is unavailable.");
        var assembly = Assembly.GetExecutingAssembly().Location;
        if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
            command = $"\"{assembly}\" {command}";
        var startInfo = new ProcessStartInfo(host)
        {
            Arguments = command,
            UseShellExecute = false,
        };
        startInfo.EnvironmentVariables[EnvironmentProbe] = EnvironmentValue;
        return startInfo;
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("[WindowsSeatProcessLauncherTests] " + message);
        _checks++;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEventW(
        ref SecurityAttributes attributes,
        [MarshalAs(UnmanagedType.Bool)] bool manualReset,
        [MarshalAs(UnmanagedType.Bool)] bool initialState,
        string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(IntPtr handle, out uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
