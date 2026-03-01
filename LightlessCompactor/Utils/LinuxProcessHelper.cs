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

        try
        {
            var psi = new ProcessStartInfo("/bin/bash")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workingDir ?? "/",
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"{command} >{QuoteSingle(stdoutFile)} 2>{QuoteSingle(stderrFile)}");
            EnsureUnixPathEnv(psi);

            using var proc = new Process { StartInfo = psi };
            proc.Start();

            var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(60);
            var timeoutMs = effectiveTimeout == Timeout.InfiniteTimeSpan ? int.MaxValue
                : (int)Math.Min(effectiveTimeout.TotalMilliseconds, int.MaxValue);
            try { proc.WaitForExit(timeoutMs); }
            catch { /* Wine may throw COMException if handle is already cleaned up */ }

            int code = -1;
            try { if (proc.HasExited) code = proc.ExitCode; } catch { /* ignore */ }

            // Wine's WaitForExit can throw (COMException) before the process has
            // actually finished writing output. The process IS done (the handle was
            // cleaned up), but Wine's filesystem layer hasn't made the files visible
            // yet. Poll briefly for the stdout file to appear.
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
                    Thread.Sleep(50);
                }
            }

            try { stderr = File.ReadAllText(stderrFile); }
            catch (FileNotFoundException) { stderr = ""; }

            // Under Wine, exit code is unreliable (-1 is common for success).
            // Callers should parse stdout directly rather than relying on ok/exitCode.
            bool ok = code == 0 || code == -1;
            return (ok, stdout, stderr, code);
        }
        finally
        {
            try { File.Delete(stdoutFile); } catch { }
            try { File.Delete(stderrFile); } catch { }
        }
    }

    /// <summary>
    /// Convert a Wine/Windows path to a Linux path via string manipulation.
    /// Handles Z:\ and C:\Users\ prefix conventions.
    /// </summary>
    public static string WineToLinuxPath(string path)
    {
        if (path.StartsWith("Z:\\", StringComparison.OrdinalIgnoreCase))
            return ("/" + path[3..].Replace('\\', '/')).Replace("//", "/", StringComparison.Ordinal);

        if (path.StartsWith("C:\\", StringComparison.OrdinalIgnoreCase))
        {
            const string usersPrefix = "C:\\Users\\";
            var p = path.Replace('/', '\\');

            if (p.StartsWith(usersPrefix, StringComparison.OrdinalIgnoreCase))
            {
                int afterUsers = usersPrefix.Length;
                int slash = p.IndexOf('\\', afterUsers);
                if (slash > 0 && slash + 1 < p.Length)
                {
                    var rel = p[(slash + 1)..].Replace('\\', '/');
                    var home = Environment.GetEnvironmentVariable("HOME");
                    if (string.IsNullOrEmpty(home))
                    {
                        var linuxUser = Environment.GetEnvironmentVariable("USER") ?? Environment.UserName;
                        home = "/home/" + linuxUser;
                    }
                    return (home!.TrimEnd('/') + "/" + rel).Replace("//", "/", StringComparison.Ordinal);
                }
            }
        }

        return path.Replace('\\', '/').Replace("//", "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Resolve a Windows path to a Linux path using winepath, falling back to string conversion.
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
}
