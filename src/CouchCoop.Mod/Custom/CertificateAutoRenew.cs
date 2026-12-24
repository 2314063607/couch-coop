using System.Diagnostics;
using System.Reflection;
using System.Text;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Custom;

/// <summary>
/// Runs the bundled HTTPS certificate renewal check silently once per windowed host process.
/// Scripts embedded in CouchCoop.Mod.dll are extracted to %LOCALAPPDATA%/CouchCoop/https and executed
/// under hidden PowerShell (-ExecutionPolicy Bypass -NoProfile -WindowStyle Hidden) with no console or UAC prompt.
/// The domain and Direct-IP leaves use a 30-day renewal window; an expired local-ip.co cache refreshes immediately.
/// Set COUCHCOOP_CERT_AUTO_RENEW=0 to disable this startup check.
/// </summary>
internal static class CertificateAutoRenew
{
    private const string PsResourceName = "CouchCoop.Mod.HttpsTools.renew.ps1";
    private const string PyResourceName = "CouchCoop.Mod.HttpsTools.renew.py";
    private static int _scheduled;
    private static Process? _child;

    internal static void ScheduleOnceForHost()
    {
        if (CouchCoopMod.IsHeadlessClient)
            return;
        var toggle = Environment.GetEnvironmentVariable("COUCHCOOP_CERT_AUTO_RENEW");
        if (toggle is not null && (toggle == "0" || toggle.Equals("false", StringComparison.OrdinalIgnoreCase)
            || toggle.Equals("off", StringComparison.OrdinalIgnoreCase)))
            return;
        if (Interlocked.CompareExchange(ref _scheduled, 1, 0) != 0)
            return;

        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryKillChild();
        _ = Task.Run(RunSilentlyAsync);
    }

    private static void TryKillChild()
    {
        try
        {
            var child = _child;
            if (child is { HasExited: false })
                child.Kill(entireProcessTree: true);
        }
        catch
        {
            // Shutdown best effort: never throw from ProcessExit.
        }
    }

    private static async Task RunSilentlyAsync()
    {
        try
        {
            // One-shot startup delay: let game init settle before touching disk or network. No polling loop.
            await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);

            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                return;
            var folder = Path.Combine(local, "CouchCoop", "https");
            Directory.CreateDirectory(folder);

            var psPath = Path.Combine(folder, "renew.ps1");
            var pyPath = Path.Combine(folder, "renew.py");
            if (!TryWriteResource(PsResourceName, psPath, utf8Bom: true) ||
                !TryWriteResource(PyResourceName, pyPath, utf8Bom: false))
                return;

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{psPath}\"",
                WorkingDirectory = folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            startInfo.Environment["PYTHONIOENCODING"] = "utf-8";

            using var process = Process.Start(startInfo);
            if (process is null)
                return;
            _child = process;
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            var exitTask = process.WaitForExitAsync();
            var completed = await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromMinutes(5))).ConfigureAwait(false);

            string logPath = Path.Combine(folder, "renew-last.log");
            if (!ReferenceEquals(completed, exitTask))
            {
                TryKillChild();
                var timeoutText = $"Timed out after 5 minutes at {DateTimeOffset.Now:O}{Environment.NewLine}";
                TryWriteLog(logPath, timeoutText);
                CouchCoopLog.Warn("[cert-renew] background renewal timed out; killed child process tree");
                return;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            TryWriteLog(logPath, $"exit={process.ExitCode} at {DateTimeOffset.Now:O}{Environment.NewLine}{stdout}{Environment.NewLine}{stderr}");
            if (process.ExitCode == 0)
                CouchCoopLog.Info($"[cert-renew] background renewal check finished cleanly (log: {logPath})");
            else
                CouchCoopLog.Warn($"[cert-renew] background renewal reported exit={process.ExitCode} (see {logPath})");
        }
        catch (Exception exception)
        {
            CouchCoopLog.Warn($"[cert-renew] background renewal skipped ({exception.GetType().Name})");
        }
        finally
        {
            _child = null;
        }
    }

    private static bool TryWriteResource(string resourceName, string targetPath, bool utf8Bom)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
            return false;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var text = Encoding.UTF8.GetString(memory.ToArray());
        // Scripts are committed as UTF-8 text; emit canonical bytes with explicit BOM policy below.
        byte[] bytes = new UTF8Encoding(utf8Bom).GetBytes(text.TrimStart('\uFEFF'));
        if (File.Exists(targetPath))
        {
            var existing = File.ReadAllBytes(targetPath);
            if (existing.AsSpan().SequenceEqual(bytes))
                return true;
        }
        var temp = targetPath + ".tmp-" + Environment.ProcessId;
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, targetPath, overwrite: true);
        return true;
    }

    private static void TryWriteLog(string path, string content)
    {
        try { File.WriteAllText(path, content, new UTF8Encoding(false)); }
        catch { /* Best-effort diagnostic log only. */ }
    }
}
