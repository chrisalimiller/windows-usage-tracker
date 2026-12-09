using System.Diagnostics;
using System.Text;
using UsageTracker.Core;

namespace UsageTracker;

/// <summary>
/// Invokes the official unmodified Antigravity CLI (<c>agy -p /usage --output-format json</c>)
/// to read Google AI Pro / Ultra / Starter quota without ever touching OAuth tokens directly.
/// </summary>
internal static class GoogleCliRunner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);
    private const int MaxOutputChars = 1024 * 1024;

    public static async Task<AntigravityCliResult> RunAgyUsageAsync(CancellationToken cancellationToken)
    {
        var exe = CredentialLocator.FindAntigravityCli();
        if (exe is null)
        {
            return new AntigravityCliResult(AntigravityCliOutcome.NotInstalled);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(Timeout);

        var startInfo = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetTempPath(),
        };
        startInfo.ArgumentList.Add("-p");
        startInfo.ArgumentList.Add("/usage");
        startInfo.ArgumentList.Add("--output-format");
        startInfo.ArgumentList.Add("json");

        // Prevent passive quota checks from triggering self-updates or popping browser sign-in tabs.
        startInfo.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        startInfo.Environment["BROWSER"] = "false";

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return new AntigravityCliResult(AntigravityCliOutcome.Failed, Error: "Couldn't start Antigravity CLI (`agy`).");
            }

            // Close stdin immediately so the CLI can never block waiting for interactive input.
            try { process.StandardInput.Close(); } catch (IOException) { }

            var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxOutputChars, linked.Token);
            var stderrTask = ReadBoundedAsync(process.StandardError, 32 * 1024, linked.Token);

            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            var json = ExtractJsonObject(stdout);
            if (process.ExitCode == 0 && json is not null)
            {
                return new AntigravityCliResult(AntigravityCliOutcome.Ok, Output: json);
            }

            var combined = (stderr + "\n" + stdout).ToLowerInvariant();
            if (combined.Contains("sign in") || combined.Contains("not logged in") || combined.Contains("authenticate")
                || combined.Contains("login") || combined.Contains("unauthorized") || combined.Contains("unauthenticated"))
            {
                return new AntigravityCliResult(AntigravityCliOutcome.NotSignedIn);
            }

            // Some versions return exit code 0 with JSON even if warnings appear on stderr, or non-zero with structured JSON.
            if (json is not null)
            {
                return new AntigravityCliResult(AntigravityCliOutcome.Ok, Output: json);
            }

            Log.Verbose($"Google: `agy -p /usage --output-format json` exited with code {process.ExitCode}");
            return new AntigravityCliResult(AntigravityCliOutcome.Failed, Error: $"Antigravity CLI (`agy`) exited with code {process.ExitCode}.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillTree(process);
            return new AntigravityCliResult(AntigravityCliOutcome.Timeout);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(process);
            throw;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            TryKillTree(process);
            Log.Verbose($"Google: failed to run `agy`: {ex.Message}");
            return new AntigravityCliResult(AntigravityCliOutcome.Failed, Error: "Couldn't run Antigravity CLI (`agy`).");
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        while (sb.Length < maxChars)
        {
            var n = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxChars - sb.Length)), ct).ConfigureAwait(false);
            if (n <= 0) break;
            sb.Append(buffer, 0, n);
        }

        return sb.ToString();
    }

    private static string? ExtractJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        return text[start..(end + 1)];
    }

    private static void TryKillTree(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }
    }
}
