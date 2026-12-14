using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Flarial.Runtime.Linux;

static class Proc
{
    public static ProcessStartInfo Info(string file, IEnumerable<string> args, IDictionary<string, string?>? env = null, string? cwd = null)
    {
        ProcessStartInfo i = new(file) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cwd ?? "" };
        foreach (var a in args) i.ArgumentList.Add(a);
        if (env is { })
            foreach (var (k, v) in env)
                if (v is null) i.Environment.Remove(k); else i.Environment[k] = v;
        return i;
    }

    /// <summary>Runs to completion appending combined output to a log file; returns exit code (-1 on timeout).</summary>
    public static async Task<int> RunAsync(ProcessStartInfo info, string? logPath, TimeSpan timeout, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (logPath is not null) Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        using var log = logPath is null ? null : new StreamWriter(logPath, true, Encoding.UTF8) { AutoFlush = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var p = Process.Start(info)!;
        p.StandardInput.Close();
        async Task Pump(StreamReader reader)
        {
            try
            {
                while (await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false) is { } line)
                    if (log is not null) lock (log) log.WriteLine(line);
            }
            catch { deadline.Cancel(); throw; }
        }

        using var stop = deadline.Token.Register(() => { try { p.Kill(true); } catch { } });
        try
        {
            await Task.WhenAll(p.WaitForExitAsync(), Pump(p.StandardOutput), Pump(p.StandardError)).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return p.ExitCode;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            return -1;
        }
    }

    public static int Run(string file, IEnumerable<string> args) => RunAsync(Info(file, args), null, TimeSpan.FromMinutes(10)).GetAwaiter().GetResult();

    public static bool OnPath(string name)
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':'))
            if (d.Length > 0 && File.Exists(Path.Combine(d, name))) return true;
        return false;
    }
}
