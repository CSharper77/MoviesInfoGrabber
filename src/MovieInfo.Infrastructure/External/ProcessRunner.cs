using System.Diagnostics;
using System.Text;

namespace MovieInfo.Infrastructure.External;

public record ProcessExecutionResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool StartedSuccessfully,
    string? StartError = null);

public static class ProcessRunner
{
    public static async Task<ProcessExecutionResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        Action<string>? onStdOutLine = null,
        Action<string>? onStdErrLine = null,
        CancellationToken cancellationToken = default)
    {
        var resolvedFileName = ToolPathResolver.Resolve(fileName);
        var psi = new ProcessStartInfo
        {
            FileName = resolvedFileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };

        try
        {
            if (!process.Start())
            {
                return new ProcessExecutionResult(-1, string.Empty, string.Empty, false, $"Failed to start '{fileName}'.");
            }
        }
        catch (Exception ex)
        {
            return new ProcessExecutionResult(-1, string.Empty, string.Empty, false, $"Could not start '{fileName}': {ex.Message}");
        }

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        var stdoutTask = ReadStreamAsync(process.StandardOutput, stdoutBuilder, onStdOutLine, cancellationToken);
        var stderrTask = ReadStreamAsync(process.StandardError, stderrBuilder, onStdErrLine, cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // ignore kill race
            }
            throw;
        }

        return new ProcessExecutionResult(
            process.ExitCode,
            stdoutBuilder.ToString(),
            stderrBuilder.ToString(),
            true);
    }

    public static async Task<bool> IsExecutableAvailableAsync(string fileName, string versionArg = "--version", CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(fileName, [versionArg], cancellationToken: cancellationToken);
        return result.StartedSuccessfully;
    }

    private static async Task ReadStreamAsync(
        StreamReader reader,
        StringBuilder buffer,
        Action<string>? onLine,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
                break;

            buffer.AppendLine(line);
            onLine?.Invoke(line);
        }
    }
}
