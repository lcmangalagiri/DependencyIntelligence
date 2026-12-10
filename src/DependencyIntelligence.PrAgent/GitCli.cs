using System.Diagnostics;

namespace DependencyIntelligence.PrAgent;

/// <summary>
/// Minimal wrapper around the git CLI. Arguments are passed as a list so paths with spaces are safe.
/// </summary>
public static class GitCli
{
    /// <summary>
    /// Runs git and returns stdout, or null if git is missing or exits non-zero.
    /// </summary>
    public static async Task<string?> RunAsync(params string[] arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);

            using var process = Process.Start(psi);
            if (process is null) return null;

            // Drain both streams concurrently so a full stderr buffer cannot stall the process
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await stderr;

            return process.ExitCode == 0 ? await stdout : null;
        }
        catch
        {
            return null;
        }
    }
}
