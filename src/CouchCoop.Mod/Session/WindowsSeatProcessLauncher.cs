using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Starts a Windows headless seat without inheriting the host's handles.
/// <para>
/// <see cref="Process.Start(ProcessStartInfo)"/> passes <c>bInheritHandles=true</c> to
/// <c>CreateProcessW</c> on Windows. Godot creates its ENet UDP socket with the Win32 <c>socket</c> API and
/// never clears <c>HANDLE_FLAG_INHERIT</c>, so every seat launched while the host is listening inherits a
/// duplicate of the host's socket. A seat that intentionally remains alive between games then keeps UDP 33771
/// bound after the host calls <c>StopHost</c>, and the next host start fails with <c>CantCreate</c>.
/// </para>
/// <para>
/// The seat needs environment variables and a command line, never an inherited kernel handle. Calling
/// <c>CreateProcessW</c> with <c>bInheritHandles=false</c> and a sorted Unicode environment block closes that
/// leak at the launch boundary, including sockets created by Godot or any other native library.
/// </para>
/// </summary>
internal static class WindowsSeatProcessLauncher
{
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    /// <summary>
    /// Start the seat described by <paramref name="startInfo"/> with no inherited handles.
    /// Only the shape used by the seat launcher is supported: direct execution, no shell, no redirected stdio.
    /// </summary>
    internal static WindowsStartedProcess Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The no-inheritance process launcher is Windows-only.");
        if (startInfo.UseShellExecute)
            throw new NotSupportedException("UseShellExecute must be false for a headless seat.");
        if (startInfo.RedirectStandardInput || startInfo.RedirectStandardOutput || startInfo.RedirectStandardError)
            throw new NotSupportedException("Redirected stdio requires an explicit inheritable-handle allow-list.");
        if (!string.IsNullOrEmpty(startInfo.UserName) || startInfo.Password is not null)
            throw new NotSupportedException("Alternate-credential launches are not supported for headless seats.");

        var commandLineText = BuildCommandLine(startInfo.FileName, startInfo.Arguments);
        var commandLine = new StringBuilder(commandLineText, commandLineText.Length + 1);
        var environment = BuildEnvironmentBlock(startInfo.Environment);
        var environmentHandle = GCHandle.Alloc(environment, GCHandleType.Pinned);
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        ProcessInformation processInfo = default;
        try
        {
            var flags = CreateUnicodeEnvironment | (startInfo.CreateNoWindow ? CreateNoWindow : 0u);
            var workingDirectory = string.IsNullOrEmpty(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory;
            if (!CreateProcessW(
                    startInfo.FileName,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    inheritHandles: false,
                    flags,
                    environmentHandle.AddrOfPinnedObject(),
                    workingDirectory,
                    ref startup,
                    out processInfo))
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    $"Could not start headless seat '{startInfo.FileName}' without handle inheritance.");
            }
        }
        finally
        {
            environmentHandle.Free();
        }

        CloseHandle(processInfo.Thread);
        if (processInfo.Process == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateProcessW succeeded without returning a process handle.");
        }

        return new WindowsStartedProcess(
            new SafeProcessHandle(processInfo.Process, ownsHandle: true),
            processInfo.ProcessId);
    }

    /// <summary>
    /// Build the mutable command line required by <c>CreateProcessW</c>. The application name is passed
    /// separately, so only argv[0] needs quoting; <paramref name="arguments"/> is already the caller's raw
    /// Windows argument string.
    /// </summary>
    internal static string BuildCommandLine(string executable, string? arguments)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        var quoted = QuoteArgument(executable);
        return string.IsNullOrEmpty(arguments) ? quoted : quoted + " " + arguments;
    }

    /// <summary>
    /// Build a CREATE_UNICODE_ENVIRONMENT block: sorted case-insensitively by name, each entry terminated by
    /// NUL, followed by a second NUL for the end of the block. Empty and null-valued entries are omitted.
    /// </summary>
    internal static char[] BuildEnvironmentBlock(IEnumerable<KeyValuePair<string, string?>> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var entries = environment
            .Where(pair => !string.IsNullOrEmpty(pair.Key) && pair.Value is not null)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var block = new List<char>();
        foreach (var pair in entries)
        {
            block.AddRange(pair.Key);
            block.Add('=');
            block.AddRange(pair.Value!);
            block.Add('\0');
        }
        block.Add('\0');
        return block.ToArray();
    }

    private static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && argument.All(character => character is not (' ' or '\t' or '"')))
            return argument;

        var quoted = new StringBuilder(argument.Length + 2);
        quoted.Append('"');
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                quoted.Append('\\', backslashes * 2 + 1);
                quoted.Append('"');
                backslashes = 0;
                continue;
            }

            if (backslashes > 0)
            {
                quoted.Append('\\', backslashes);
                backslashes = 0;
            }
            quoted.Append(character);
        }

        if (backslashes > 0)
            quoted.Append('\\', backslashes * 2);
        quoted.Append('"');
        return quoted.ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? applicationName,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfo startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>
/// A process started by <see cref="WindowsSeatProcessLauncher"/>. It deliberately does not use
/// <see cref="System.Diagnostics.Process.GetProcessById"/> for liveness or exit code: a Process obtained that way
/// was not started by the Process object and throws from <c>ExitCode</c>. The native handle returned by
/// CreateProcessW is the authoritative source for all three facts.
/// </summary>
internal sealed class WindowsStartedProcess : IDisposable
{
    private readonly SafeProcessHandle _handle;

    internal WindowsStartedProcess(SafeProcessHandle handle, int id)
    {
        _handle = handle;
        Id = id;
    }

    internal int Id { get; }

    internal bool HasExited
    {
        get
        {
            var wait = WaitForSingleObject(_handle, 0);
            return wait switch
            {
                0 => true, // WAIT_OBJECT_0
                0x102 => false, // WAIT_TIMEOUT
                _ => throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not inspect the headless seat process."),
            };
        }
    }

    internal int ExitCode
    {
        get
        {
            if (!HasExited)
                throw new InvalidOperationException("The headless seat process has not exited.");
            if (!GetExitCodeProcess(_handle, out var exitCode))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the headless seat exit code.");
            return unchecked((int)exitCode);
        }
    }

    internal IntPtr DangerousHandle => _handle.DangerousGetHandle();

    internal bool WaitForExit(int milliseconds)
        => WaitForSingleObject(_handle, unchecked((uint)milliseconds)) == 0;

    internal async Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        while (!HasExited)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint exitCode);
}
