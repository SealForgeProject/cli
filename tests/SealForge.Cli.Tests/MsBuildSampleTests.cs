using System.Diagnostics;
using System.Text;

namespace SealForge.Cli.Tests;

public class MsBuildSampleTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SealForge.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root was not found.");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunDotnetAsync(
        IEnumerable<string> arguments,
        string workingDirectory,
        IDictionary<string, string?> environment)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet could not be started.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout, await stderr);
    }

    private static string CreateFakeSigner(string root)
    {
        var toolDir = Path.Combine(root, "tool dir");
        Directory.CreateDirectory(toolDir);
        var script = Path.Combine(toolDir, "fake signer.sh");
        File.WriteAllText(script,
            """
            #!/bin/sh
            set -eu
            [ "$#" -eq 3 ] || exit 90
            [ "$1" = "sign" ] || exit 91
            [ "$3" = "--in-place" ] || exit 92
            target="$2"
            [ -f "$target" ] || exit 93
            if [ "${FAKE_SIGN_FAIL:-0}" = "1" ]; then
              printf 'fake sign failed\n' >&2
              exit 23
            fi
            if [ -n "${FAKE_SIGN_LOG:-}" ]; then printf '%s\n' "$target" >> "$FAKE_SIGN_LOG"; fi
            printf 'SIGNED-MARKER' >> "$target"
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private static IReadOnlyList<string> BuildArgs(
        string repoRoot,
        string root,
        string script,
        bool enabled,
        bool designTime = false,
        bool noRestore = false)
    {
        var project = Path.Combine(repoRoot, "samples", "msbuild", "SampleConsumer", "SampleConsumer.csproj");
        var args = new List<string>
        {
            "build", project, "-c", "Release", "--nologo", "-v", "quiet",
            $"-p:BaseOutputPath={Path.Combine(root, "out")}{Path.DirectorySeparatorChar}",
            $"-p:BaseIntermediateOutputPath={Path.Combine(root, "obj")}{Path.DirectorySeparatorChar}",
            $"-p:SealForgePackageDir={Path.Combine(root, "pkg")}{Path.DirectorySeparatorChar}",
            $"-p:SealForgeExe={script}"
        };
        if (noRestore) args.Add("--no-restore");
        if (enabled) args.Add("-p:SealForgeEnabled=true");
        if (designTime) args.Add("-p:DesignTimeBuild=true");
        return args;
    }

    [Fact]
    public async Task SampleMsBuildTarget_SignsBeforePackage_StopsOnFailure_AndHonorsEnableAndDesignTime()
    {
        if (OperatingSystem.IsWindows())
        {
            // This filesystem-level sample uses a POSIX shell stand-in for the signer;
            // the Windows verification steps are reported as not run from Linux.
            return;
        }

        var repoRoot = FindRepoRoot();
        var root = Path.Combine(Path.GetTempPath(), "sealforge-msbuild-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var script = CreateFakeSigner(root);
            var log = Path.Combine(root, "calls.log");
            var env = new Dictionary<string, string?> { ["FAKE_SIGN_LOG"] = log };

            // Successful signed build: the packaging step sees the signed file.
            var successRoot = Path.Combine(root, "success");
            Directory.CreateDirectory(successRoot);
            var result = await RunDotnetAsync(BuildArgs(repoRoot, successRoot, script, enabled: true), repoRoot, env);
            Assert.True(result.ExitCode == 0, result.StdOut + result.StdErr);
            var targetPath = Path.Combine(successRoot, "out", "Release", "net10.0", "SampleConsumer.dll");
            var packagePath = Path.Combine(successRoot, "pkg", "SampleConsumer.dll");
            Assert.True(File.Exists(packagePath));
            Assert.Contains("SIGNED-MARKER", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(packagePath)));
            Assert.Equal(new[] { targetPath }, await File.ReadAllLinesAsync(log));

            // Repeated incremental build must not submit the same unchanged output again.
            var second = await RunDotnetAsync(BuildArgs(repoRoot, successRoot, script, enabled: true, noRestore: true), repoRoot, env);
            Assert.True(second.ExitCode == 0, second.StdOut + second.StdErr);
            Assert.Equal(new[] { targetPath }, await File.ReadAllLinesAsync(log));

            // Signing failure stops MSBuild and the packaging target never runs.
            var failRoot = Path.Combine(root, "fail");
            Directory.CreateDirectory(failRoot);
            var failLog = Path.Combine(failRoot, "calls.log");
            var failEnv = new Dictionary<string, string?> { ["FAKE_SIGN_LOG"] = failLog, ["FAKE_SIGN_FAIL"] = "1" };
            var failed = await RunDotnetAsync(BuildArgs(repoRoot, failRoot, script, enabled: true), repoRoot, failEnv);
            Assert.NotEqual(0, failed.ExitCode);
            Assert.False(File.Exists(Path.Combine(failRoot, "pkg", "SampleConsumer.dll")));
            Assert.False(File.Exists(failLog));
            Assert.Contains("MSB3073", failed.StdOut + failed.StdErr);

            // Disabled signing skips the target; packaging still copies the unsigned output.
            var disabledRoot = Path.Combine(root, "disabled");
            Directory.CreateDirectory(disabledRoot);
            var disabled = await RunDotnetAsync(BuildArgs(repoRoot, disabledRoot, script, enabled: false), repoRoot, env);
            Assert.True(disabled.ExitCode == 0, disabled.StdOut + disabled.StdErr);
            var disabledPackage = Path.Combine(disabledRoot, "pkg", "SampleConsumer.dll");
            Assert.True(File.Exists(disabledPackage));
            Assert.DoesNotContain("SIGNED-MARKER", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(disabledPackage)));

            // Design-time build skips both signing and packaging.
            var designRoot = Path.Combine(root, "design");
            Directory.CreateDirectory(designRoot);
            var designLog = Path.Combine(designRoot, "calls.log");
            var design = await RunDotnetAsync(
                BuildArgs(repoRoot, designRoot, script, enabled: true, designTime: true),
                repoRoot,
                new Dictionary<string, string?> { ["FAKE_SIGN_LOG"] = designLog });
            Assert.True(design.ExitCode == 0, design.StdOut + design.StdErr);
            Assert.False(File.Exists(designLog));
            Assert.False(File.Exists(Path.Combine(designRoot, "pkg", "SampleConsumer.dll")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
