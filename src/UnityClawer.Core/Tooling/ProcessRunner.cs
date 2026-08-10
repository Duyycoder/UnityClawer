using System.Diagnostics;
using System.Text;

namespace UnityClawer.Core.Tooling;

public sealed class ProcessRunner
{
    public async Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(spec.LogPath)!);
        ProcessStartInfo startInfo = CreateStartInfo(spec);
        using Process process = new() { StartInfo = startInfo };
        Stopwatch stopwatch = Stopwatch.StartNew();

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Could not start process: {spec.FileName}");
            }
        }
        catch (Exception exception)
        {
            await File.WriteAllTextAsync(spec.LogPath, exception.ToString(), cancellationToken);
            throw;
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        bool timedOut = false;

        using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(spec.Timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            TryKillProcessTree(process);
            await process.WaitForExitAsync(CancellationToken.None);
        }
        catch
        {
            TryKillProcessTree(process);
            throw;
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        stopwatch.Stop();
        StringBuilder log = new();
        log.AppendLine($"Command: {FormatCommandForLog(spec)}");
        log.AppendLine($"Working directory: {spec.WorkingDirectory ?? Environment.CurrentDirectory}");
        log.AppendLine($"Timed out: {timedOut}");
        log.AppendLine($"Exit code: {(process.HasExited ? process.ExitCode : null)}");
        log.AppendLine("--- stdout ---");
        log.AppendLine(stdout);
        log.AppendLine("--- stderr ---");
        log.AppendLine(stderr);
        await File.WriteAllTextAsync(spec.LogPath, log.ToString(), CancellationToken.None);

        return new ProcessResult
        {
            ExitCode = process.HasExited ? process.ExitCode : null,
            TimedOut = timedOut,
            Duration = stopwatch.Elapsed,
            StandardOutput = stdout,
            StandardError = stderr,
        };
    }

    private static ProcessStartInfo CreateStartInfo(ProcessSpec spec)
    {
        bool isBatch = OperatingSystem.IsWindows()
            && Path.GetExtension(spec.FileName) is ".bat" or ".cmd";
        ProcessStartInfo startInfo = new()
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = spec.WorkingDirectory ?? Environment.CurrentDirectory,
        };

        foreach ((string name, string value) in spec.Environment)
        {
            startInfo.Environment[name] = value;
        }

        if (isBatch)
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            startInfo.Arguments = $"/d /v:off /s /c \"{BuildBatchCommand(spec.FileName, spec.Arguments)}\"";
        }
        else
        {
            startInfo.FileName = spec.FileName;
            foreach (string argument in spec.Arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
        }

        return startInfo;
    }

    private static string BuildBatchCommand(string fileName, IEnumerable<string> arguments)
    {
        static string Quote(string value)
        {
            if (value.Contains('"') || value.Contains('\r') || value.Contains('\n'))
            {
                throw new ArgumentException("Batch arguments cannot contain quotes or newlines.");
            }

            return $"\"{value.Replace("%", "%%", StringComparison.Ordinal)}\"";
        }

        return $"{Quote(fileName)} {string.Join(' ', arguments.Select(Quote))}";
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static string FormatCommandForLog(ProcessSpec spec) =>
        $"{spec.FileName} {string.Join(' ', spec.Arguments.Select(argument => $"\"{argument.Replace("\"", "\\\"", StringComparison.Ordinal)}\""))}";
}
