using System;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretFK.Cli.Core;

public readonly record struct CmdResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
}

public static class ProcessHelper
{
    public static bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool RestartAsAdmin(string[] args)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return false;

            string argLine = string.Join(" ", Array.ConvertAll(args, a =>
                a.Contains(' ') ? $"\"{a.Replace("\"", "\\\"")}\"" : a));

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = argLine,
                UseShellExecute = true,
                Verb = "runas"
            };

            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static Task<CmdResult> RunHiddenAsync(
        string fileName,
        string arguments,
        int timeoutMs = 8000,
        CancellationToken ct = default) =>
        RunHiddenAsync(fileName, arguments, timeoutMs, null, ct);

    public static async Task<CmdResult> RunHiddenAsync(
        string fileName,
        string arguments,
        int timeoutMs,
        Encoding? outputEncoding,
        CancellationToken ct = default)
    {
        Encoding enc = outputEncoding ?? Encoding.UTF8;
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = enc,
            StandardErrorEncoding = enc
        };

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);

            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            string stdout = await outTask.ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);
            return new CmdResult(proc.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            return new CmdResult(-1, string.Empty, ex.Message);
        }
    }

    public static async Task<bool> RunElevatedAsync(string fileName, string arguments, int timeoutMs = 15000)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using Process? proc = Process.Start(psi);
            if (proc == null) return false;

            using var cts = new CancellationTokenSource(timeoutMs);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
