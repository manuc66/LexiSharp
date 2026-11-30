using System.Diagnostics;

namespace LexiSharp.Tests;

/// <summary>Shared process, console and temporary-directory helpers for front-end regression tests.</summary>
internal static class RegressionTestSupport
{
    public static (int ExitCode, string Output) Capture(Func<int> run)
    {
        TextWriter previousOut = Console.Out;
        TextWriter previousError = Console.Error;
        var output = new StringWriter();

        try
        {
            Console.SetOut(output);
            Console.SetError(output);
            return (run(), output.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    public static async Task<(int ExitCode, string Output)> CaptureAsync(Func<Task<int>> run)
    {
        TextWriter previousOut = Console.Out;
        TextWriter previousError = Console.Error;
        var output = new StringWriter();

        try
        {
            Console.SetOut(output);
            Console.SetError(output);
            return (await run(), output.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LexiSharp.slnx")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root from " + AppContext.BaseDirectory);
    }

    public static string? FindPython()
    {
        foreach (string candidate in new[] { "python3", "python" })
        {
            try
            {
                var start = new ProcessStartInfo(candidate, "--version")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = Process.Start(start);

                if (process is not null && process.WaitForExit(10_000) && process.ExitCode == 0)
                    return candidate;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Try the next platform spelling.
            }
        }

        return null;
    }

    public sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory() => Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "lexisharp-harness-regression-" + Guid.NewGuid().ToString("N"));

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
