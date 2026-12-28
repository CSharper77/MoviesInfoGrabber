using System.Runtime.InteropServices;

namespace MovieInfo.Infrastructure.External;

public static class ToolPathResolver
{
    public static string Resolve(string configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
            return configuredPath;

        var trimmed = configuredPath.Trim().Trim('"');

        // 1. Direct path exists
        if (File.Exists(trimmed))
            return trimmed;

        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var exeName = isWindows && !trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed + ".exe"
            : trimmed;

        if (Path.IsPathRooted(trimmed))
            return File.Exists(exeName) ? exeName : trimmed;

        // 2. Search current process PATH + fresh User/Machine PATH on Windows
        var searchDirs = new List<string>();
        AddPathEntries(searchDirs, Environment.GetEnvironmentVariable("PATH"));

        if (isWindows)
        {
            try
            {
                AddPathEntries(searchDirs, Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
                AddPathEntries(searchDirs, Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
            }
            catch
            {
                // Registry/env target access may be restricted in sandboxed contexts
            }

            // Common Windows install locations (WinGet, Chocolatey, MKVToolNix, FFmpeg, Python scripts)
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            searchDirs.AddRange([
                Path.Combine(localAppData, "Microsoft", "WinGet", "Links"),
                @"C:\ProgramData\chocolatey\bin",
                Path.Combine(programFiles, "MKVToolNix"),
                Path.Combine(programFilesX86, "MKVToolNix"),
                @"C:\ffmpeg\bin",
                Path.Combine(programFiles, "ffmpeg", "bin"),
                Path.Combine(AppContext.BaseDirectory, "tools")
            ]);
        }

        foreach (var dir in searchDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;

            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
                return candidate;
        }

        // 3. Scan WinGet Packages folder one level deep for Gyan.FFmpeg / MKVToolNix / alass if Links shim wasn't created
        if (isWindows)
        {
            var wingetPackages = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WinGet", "Packages");

            if (Directory.Exists(wingetPackages))
            {
                try
                {
                    var match = Directory.EnumerateFiles(wingetPackages, exeName, SearchOption.AllDirectories)
                        .FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(match))
                        return match;
                }
                catch
                {
                    // ignore inaccessible directories
                }
            }
        }

        return trimmed;
    }

    private static void AddPathEntries(List<string> target, string? pathVar)
    {
        if (string.IsNullOrWhiteSpace(pathVar))
            return;

        foreach (var entry in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            target.Add(entry.Trim('"'));
        }
    }
}
