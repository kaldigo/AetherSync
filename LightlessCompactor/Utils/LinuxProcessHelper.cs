using System.Diagnostics;

namespace LightlessSync.Utils;

/// <summary>
/// Utility methods for running Linux processes under Wine and translating Wine paths.
/// </summary>
public static class LinuxProcessHelper
{
    /// <summary>
    /// Run a command via /bin/bash shell.
    /// Output is captured via temp files since Wine's pipe redirection
    /// does not work for native Linux binaries.
    /// Pass Timeout.InfiniteTimeSpan to rely solely on the cancellation token.
    /// </summary>
    public static (bool ok, string stdout, string stderr, int exitCode) RunShell(
        string command, string? workingDir = null, TimeSpan? timeout = null,
        CancellationToken token = default)
    {
        var id = Path.GetRandomFileName();
        var stdoutFile = $"/tmp/lightless-out-{id}";
        var stderrFile = $"/tmp/lightless-err-{id}";
        var exitCodeFile = $"/tmp/lightless-code-{id}";

        try
        {
            var psi = new ProcessStartInfo("/bin/bash")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workingDir ?? "/",
            };
            psi.ArgumentList.Add("-c");
            // Write the exit code to a file ourselves. Wine's Process.ExitCode is unreliable
            // for native Linux children, but bash always knows $?.
            psi.ArgumentList.Add(
                $"{command} >{QuoteSingle(stdoutFile)} 2>{QuoteSingle(stderrFile)}; " +
                $"echo $? > {QuoteSingle(exitCodeFile)}");
            EnsureUnixPathEnv(psi);

            using var proc = new Process { StartInfo = psi };
            proc.Start();

            // Kill the process on cancellation. The callback may fire on any thread;
            // Process.Kill is thread-safe, and WaitForExit below will unblock.
            using var cancelReg = token.Register(() =>
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            });

            var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(60);
            var timeoutMs = effectiveTimeout == Timeout.InfiniteTimeSpan ? int.MaxValue
                : (int)Math.Min(effectiveTimeout.TotalMilliseconds, int.MaxValue);

            bool exited;
            try { exited = proc.WaitForExit(timeoutMs); }
            catch { exited = false; /* Wine may throw COMException during wait */ }

            if (!exited)
            {
                // Timeout, cancellation, or a Wine wait glitch where we don't know the state.
                // Kill so we don't leak a runaway process and so the follow-up
                // WaitForExit() cannot block forever.
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(); } catch { }
            }

            token.ThrowIfCancellationRequested();

            // Read output files. Poll for stdout since Wine's filesystem layer
            // may not have flushed yet even though the process is done.
            string stdout = "", stderr = "";
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    stdout = File.ReadAllText(stdoutFile);
                    break;
                }
                catch (FileNotFoundException) when (attempt < 19)
                {
                    if (token.WaitHandle.WaitOne(50)) break;
                }
            }

            token.ThrowIfCancellationRequested();

            try { stderr = File.ReadAllText(stderrFile); }
            catch (FileNotFoundException) { stderr = ""; }

            // Prefer bash's own $? via the exit-code file, since .NET Process.ExitCode is
            // unreliable under Wine for native Linux children.
            int code = -1;
            try
            {
                var codeText = File.ReadAllText(exitCodeFile).Trim();
                if (!int.TryParse(codeText, out code))
                    code = -1;
            }
            catch (FileNotFoundException)
            {
                try { code = proc.ExitCode; } catch { }
            }

            bool ok = code == 0;
            return (ok, stdout, stderr, code);
        }
        finally
        {
            try { File.Delete(stdoutFile); } catch { }
            try { File.Delete(stderrFile); } catch { }
            try { File.Delete(exitCodeFile); } catch { }
        }
    }

    /// <summary>
    /// Convert a Wine/Windows path to a Linux path via string manipulation.
    /// This is a fallback for when winepath is unavailable. For Z:\ paths it is
    /// always correct. For other drive letters it uses $WINEPREFIX conventions.
    /// </summary>
    public static string WineToLinuxPath(string path)
    {
        var normalized = path.Replace('/', '\\');

        // Z:\ maps directly to the Linux root filesystem
        if (normalized.StartsWith("Z:\\", StringComparison.OrdinalIgnoreCase))
            return ("/" + normalized[3..].Replace('\\', '/')).Replace("//", "/", StringComparison.Ordinal);

        // Extract drive letter if present (e.g. "C:\..." -> 'c')
        if (normalized.Length >= 3 && normalized[1] == ':' && normalized[2] == '\\')
        {
            char driveLetter = char.ToLowerInvariant(normalized[0]);
            var rest = normalized[3..].Replace('\\', '/');
            var winePrefix = GetWinePrefix();

            if (driveLetter == 'c')
            {
                // C:\ maps to $WINEPREFIX/drive_c/
                return $"{winePrefix}/drive_c/{rest}".Replace("//", "/", StringComparison.Ordinal);
            }

            // Other drive letters use dosdevices symlinks
            return $"{winePrefix}/dosdevices/{driveLetter}:/{rest}".Replace("//", "/", StringComparison.Ordinal);
        }

        // No recognized drive letter prefix. This will probably be wrong, but we tried our best.
        return normalized.Replace('\\', '/').Replace("//", "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Get the Wine prefix path, defaulting to $HOME/.wine. Even though that is probably wrong.
    /// </summary>
    private static string GetWinePrefix()
    {
        var prefix = Environment.GetEnvironmentVariable("WINEPREFIX");
        if (!string.IsNullOrEmpty(prefix))
            return prefix.TrimEnd('/');

        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home))
        {
            var user = Environment.GetEnvironmentVariable("USER") ?? Environment.UserName;
            home = "/home/" + user;
        }

        return home.TrimEnd('/') + "/.wine";
    }

    /// <summary>
    /// Resolve a Windows path to a Linux path using winepath, falling back to
    /// $WINEPREFIX-based string conversion when winepath is unavailable.
    /// </summary>
    public static string ResolveLinuxPath(string windowsPath, CancellationToken token = default)
    {
        // Z:\ maps directly to /, no need to shell out
        if (windowsPath.StartsWith("Z:\\", StringComparison.OrdinalIgnoreCase))
            return WineToLinuxPath(windowsPath);

        // For other drive letters (C:\, etc.), try winepath
        try
        {
            var (ok, stdout, _, _) = RunShell($"winepath -u {QuoteSingle(windowsPath)}",
                workingDir: "/", timeout: TimeSpan.FromSeconds(5), token: token);

            if (ok && !string.IsNullOrWhiteSpace(stdout))
            {
                var result = stdout.Trim();
                if (result.StartsWith('/'))
                    return result.Replace("//", "/", StringComparison.Ordinal);
            }
        }
        catch
        {
            // Fall through to string-based conversion
        }

        return WineToLinuxPath(windowsPath);
    }

    /// <summary>
    /// Resolve a path to its Linux equivalent. Under Wine, translates drive letter
    /// paths (Z:\, C:\, etc.) to native Linux paths. Outside Wine, returns as-is.
    /// </summary>
    public static (string windowsPath, string linuxPath) ResolvePaths(string path, CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows())
            return (path, path);

        return (path, ResolveLinuxPath(path, token));
    }

    /// <summary>
    /// Single-quote a string for safe use in shell commands.
    /// </summary>
    public static string QuoteSingle(string s)
        => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private const string _standardUnixPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>
    /// Ensure standard Unix paths are in the PATH environment variable for a process.
    /// </summary>
    public static void EnsureUnixPathEnv(ProcessStartInfo psi)
    {
        if (!psi.Environment.TryGetValue("PATH", out var p) || string.IsNullOrWhiteSpace(p))
            psi.Environment["PATH"] = _standardUnixPath;
        else if (!p.Contains("/usr/sbin", StringComparison.Ordinal))
            psi.Environment["PATH"] = _standardUnixPath + ":" + p;
    }

    /// <summary>
    /// Filter out known noise lines from stderr (like Steam LD_PRELOAD warnings)
    /// that can appear on any native process launched under Steam/Wine.
    /// </summary>
    public static string FilterStderr(string stderr)
    {
        if (string.IsNullOrEmpty(stderr))
            return stderr;

        var filtered = string.Join('\n', stderr.Split('\n')
            .Where(line => !line.Contains("LD_PRELOAD", StringComparison.Ordinal)));

        return filtered.Trim();
    }

    /// <summary>
    /// Check if a RunShell failure indicates the command binary was not found.
    /// </summary>
    public static bool IsCommandNotFound(string stderr, int exitCode)
        => stderr.Contains("command not found", StringComparison.OrdinalIgnoreCase)
        || exitCode == 127;

    /// <summary>
    /// Check if a RunShell failure indicates a permission error.
    /// </summary>
    public static bool IsPermissionDenied(string stderr)
        => stderr.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
        || stderr.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase);
}
