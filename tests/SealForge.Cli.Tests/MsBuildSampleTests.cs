using System.Diagnostics;
using System.Text;

namespace SealForge.Cli.Tests;

public class MsBuildSampleTests
{
    private const string DummyApiKey = "FAKE-API-KEY-DO-NOT-STORE";
    private const string FakeJobId = "44444444-4444-4444-4444-444444444444";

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
        foreach (var name in new[] { "SEALFORGE_URL", "SEALFORGE_ASSIGNMENT_ID", "SEALFORGE_API_KEY_FILE", "FAKE_SIGN_LOG", "FAKE_SIGN_FAIL" })
            start.Environment.Remove(name);
        // Keep MSBuild worker nodes and the shared compiler server from outliving the build
        // and holding the redirected stdout open (Windows defaults to node reuse).
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["UseSharedCompilation"] = "false";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false";
        foreach (var pair in environment)
        {
            if (pair.Value is null) start.Environment.Remove(pair.Key);
            else start.Environment[pair.Key] = pair.Value;
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet could not be started.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout, await stderr);
    }

    private static string CreateFakeSigner(string root)
    {
        var toolDir = Path.Combine(root, "tool");
        Directory.CreateDirectory(toolDir);
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(toolDir, "fake-signer.cmd");
            File.WriteAllText(script,
                """
                @echo off
                setlocal EnableExtensions
                if "%~1"=="sign" goto args_ok
                exit /b 91
                :args_ok
                if "%~3"=="--in-place" goto inplace_ok
                exit /b 92
                :inplace_ok
                if exist "%~2" goto target_ok
                exit /b 93
                :target_ok
                if "%FAKE_SIGN_FAIL%"=="1" (
                  echo Job 44444444-4444-4444-4444-444444444444: Processing
                  echo fake sign failed 1>&2
                  exit /b 23
                )
                if "%FAKE_SIGN_FAIL%"=="2" (
                  echo fake pre-submit failure 1>&2
                  exit /b 2
                )
                if defined FAKE_SIGN_LOG (
                  >>"%FAKE_SIGN_LOG%" echo %~2
                )
                >>"%~2" echo SIGNED-MARKER
                exit /b 0
                """);
            return script;
        }
        else
        {
            var script = Path.Combine(toolDir, "fake-signer.sh");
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
                  printf 'Job %s: Processing\n' '44444444-4444-4444-4444-444444444444'
                  printf 'fake sign failed\n' >&2
                  exit 23
                fi
                if [ "${FAKE_SIGN_FAIL:-0}" = "2" ]; then
                  printf 'fake pre-submit failure\n' >&2
                  exit 2
                fi
                if [ -n "${FAKE_SIGN_LOG:-}" ]; then printf '%s\n' "$target" >> "$FAKE_SIGN_LOG"; fi
                printf 'SIGNED-MARKER' >> "$target"
                """);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return script;
        }
    }

    private static IReadOnlyList<string> BuildArgs(
        string repoRoot,
        string root,
        string script,
        bool enabled,
        bool designTime = false,
        bool noRestore = false,
        string? version = null,
        string? beforeTargets = null,
        string? packageDir = null,
        IEnumerable<string>? extraArguments = null)
    {
        var project = Path.Combine(repoRoot, "samples", "msbuild", "SampleConsumer", "SampleConsumer.csproj");
        var effectivePackageDir = packageDir ?? Path.Combine(root, "pkg");
        var args = new List<string>
        {
            "build", project, "-c", "Release", "--nologo", "-v", "quiet", "-nodeReuse:false",
            $"-p:BaseOutputPath={Path.Combine(root, "out")}{Path.DirectorySeparatorChar}",
            $"-p:BaseIntermediateOutputPath={Path.Combine(root, "obj")}{Path.DirectorySeparatorChar}",
            $"-p:SealForgePackageDir={effectivePackageDir}{Path.DirectorySeparatorChar}",
            $"-p:SealForgeBinary={script}"
        };
        if (noRestore) args.Add("--no-restore");
        if (enabled) args.Add("-p:SealForgeEnabled=true");
        if (designTime) args.Add("-p:DesignTimeBuild=true");
        if (version is not null) args.Add($"-p:Version={version}");
        if (beforeTargets is not null) args.Add($"-p:SealForgeBeforeTargets={beforeTargets}");
        if (extraArguments is not null) args.AddRange(extraArguments);
        return args;
    }

    private static Dictionary<string, string?> SigningEnvironment(
        string keyFile,
        string? log,
        string? url = "https://sealforge.test",
        string? assignment = "11111111-1111-1111-1111-111111111111",
        bool fail = false,
        bool preSubmitFailure = false)
    {
        var env = new Dictionary<string, string?>
        {
            ["SEALFORGE_URL"] = url,
            ["SEALFORGE_ASSIGNMENT_ID"] = assignment,
            ["SEALFORGE_API_KEY_FILE"] = keyFile,
            ["FAKE_SIGN_LOG"] = log,
            ["FAKE_SIGN_FAIL"] = preSubmitFailure ? "2" : fail ? "1" : null
        };
        return env;
    }

    private static string FindSingleStateFile(string root)
    {
        var files = Directory.GetFiles(Path.Combine(root, "obj"), "sealforge-sign.state", SearchOption.AllDirectories);
        return Assert.Single(files);
    }

    private static void AssertNoSecretStored(string root)
    {
        foreach (var file in Directory.GetFiles(Path.Combine(root, "obj"), "*", SearchOption.AllDirectories))
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain(DummyApiKey, text);
        }
    }

    [Fact]
    public async Task SampleMsBuildTarget_ValidatesHashesAndContext_PreventsBlindResign_AndStopsOnFailure()
    {
        var repoRoot = FindRepoRoot();
        var root = Path.Combine(Path.GetTempPath(), "sealforge-msbuild-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var script = CreateFakeSigner(root);
            var keyFile = Path.Combine(root, "api-key");
            File.WriteAllText(keyFile, DummyApiKey);
            var log = Path.Combine(root, "calls.log");

            // Successful signed build: the packaging step sees the signed file.
            var successRoot = Path.Combine(root, "success");
            Directory.CreateDirectory(successRoot);
            var env = SigningEnvironment(keyFile, log);
            var result = await RunDotnetAsync(BuildArgs(repoRoot, successRoot, script, enabled: true), repoRoot, env);
            Assert.True(result.ExitCode == 0, result.StdOut + result.StdErr);
            var targetPath = Path.Combine(successRoot, "out", "Release", "net10.0", "SampleConsumer.dll");
            var packagePath = Path.Combine(successRoot, "pkg", "SampleConsumer.dll");
            Assert.True(File.Exists(packagePath));
            Assert.Contains("SIGNED-MARKER", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(packagePath)));
            Assert.Equal(new[] { targetPath }, await File.ReadAllLinesAsync(log));
            var statePath = FindSingleStateFile(successRoot);
            var firstState = await File.ReadAllTextAsync(statePath);
            Assert.StartsWith("ok|v1|", firstState);
            AssertNoSecretStored(successRoot);

            // Repeated incremental build restores the recorded signed output without another job.
            var second = await RunDotnetAsync(BuildArgs(repoRoot, successRoot, script, enabled: true, noRestore: true), repoRoot, env);
            Assert.True(second.ExitCode == 0, second.StdOut + second.StdErr);
            Assert.Single(await File.ReadAllLinesAsync(log));
            Assert.Contains("SIGNED-MARKER", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(packagePath)));
            Assert.Equal(firstState, await File.ReadAllTextAsync(statePath));

            // A signed output cannot be reused or blindly re-signed when the signing context changes.
            var directArgs = new List<string>
            {
                "msbuild", Path.Combine(repoRoot, "samples", "msbuild", "SampleConsumer", "SampleConsumer.csproj"),
                "-t:SealForgeSignArtifact", "-p:BuildingProject=true", "-p:Configuration=Release",
                "-p:SealForgeEnabled=true", $"-p:SealForgeBinary={script}",
                $"-p:BaseOutputPath={Path.Combine(successRoot, "out")}{Path.DirectorySeparatorChar}",
                $"-p:BaseIntermediateOutputPath={Path.Combine(successRoot, "obj")}{Path.DirectorySeparatorChar}", "-v:quiet", "-nodeReuse:false"
            };
            var signedCopyPath = Path.Combine(Path.GetDirectoryName(statePath)!, "sealforge-signed.bin");
            var validSignedCopy = await File.ReadAllBytesAsync(signedCopyPath);
            await File.WriteAllTextAsync(signedCopyPath, "corrupted signed copy");
            var corruptCopy = await RunDotnetAsync(directArgs, repoRoot, env);
            Assert.NotEqual(0, corruptCopy.ExitCode);
            Assert.Equal(firstState, await File.ReadAllTextAsync(statePath));
            Assert.Single(await File.ReadAllLinesAsync(log));
            await File.WriteAllBytesAsync(signedCopyPath, validSignedCopy);

            var signedBytes = await File.ReadAllBytesAsync(targetPath);
            var contextChanged = await RunDotnetAsync(
                directArgs, repoRoot,
                SigningEnvironment(keyFile, log, assignment: "22222222-2222-2222-2222-222222222222"));
            Assert.NotEqual(0, contextChanged.ExitCode);
            Assert.Equal(signedBytes, await File.ReadAllBytesAsync(targetPath));
            Assert.Equal(firstState, await File.ReadAllTextAsync(statePath));
            Assert.Single(await File.ReadAllLinesAsync(log));

            // A normal rebuild refreshes the unsigned input; changed context signs from that clean input.
            var newContextEnv = SigningEnvironment(keyFile, log, assignment: "22222222-2222-2222-2222-222222222222");
            var contextRebuild = await RunDotnetAsync(BuildArgs(repoRoot, successRoot, script, enabled: true, noRestore: true), repoRoot, newContextEnv);
            Assert.True(contextRebuild.ExitCode == 0, contextRebuild.StdOut + contextRebuild.StdErr);
            Assert.Equal(2, (await File.ReadAllLinesAsync(log)).Length);
            var contextState = await File.ReadAllTextAsync(statePath);
            Assert.StartsWith("ok|v1|", contextState);
            Assert.NotEqual(firstState, contextState);

            // Changed output content invalidates the previous record and signs again.
            var versionChanged = await RunDotnetAsync(
                BuildArgs(repoRoot, successRoot, script, enabled: true, noRestore: true, version: "9.9.9-test"),
                repoRoot, newContextEnv);
            Assert.True(versionChanged.ExitCode == 0, versionChanged.StdOut + versionChanged.StdErr);
            Assert.Equal(3, (await File.ReadAllLinesAsync(log)).Length);
            Assert.NotEqual(contextState, await File.ReadAllTextAsync(statePath));

            // Missing signing context stops before signing, packaging, or reusing the old record.
            // Manually supplied SealForgeContext* values do not prove the Windows profile's effective permission.
            File.Delete(packagePath);
            var missingContext = await RunDotnetAsync(
                BuildArgs(repoRoot, successRoot, script, enabled: true, noRestore: true, extraArguments: new[]
                {
                    "-p:SealForgeContextUrl=https://sealforge.test",
                    "-p:SealForgeContextAssignmentId=22222222-2222-2222-2222-222222222222"
                }),
                repoRoot,
                SigningEnvironment(keyFile, log, url: null, assignment: null));
            Assert.NotEqual(0, missingContext.ExitCode);
            Assert.False(File.Exists(packagePath));
            Assert.Equal(3, (await File.ReadAllLinesAsync(log)).Length);
            Assert.Contains("signing context", missingContext.StdOut + missingContext.StdErr, StringComparison.OrdinalIgnoreCase);

            // Signing failure stops MSBuild, records a pending attempt with its jobId, and never packages.
            var failRoot = Path.Combine(root, "fail");
            Directory.CreateDirectory(failRoot);
            var failLog = Path.Combine(failRoot, "calls.log");
            var failEnv = SigningEnvironment(keyFile, failLog, fail: true);
            var failed = await RunDotnetAsync(BuildArgs(repoRoot, failRoot, script, enabled: true), repoRoot, failEnv);
            Assert.NotEqual(0, failed.ExitCode);
            Assert.False(File.Exists(Path.Combine(failRoot, "pkg", "SampleConsumer.dll")));
            Assert.False(File.Exists(failLog));
            var failedState = FindSingleStateFile(failRoot);
            var pendingState = await File.ReadAllTextAsync(failedState);
            Assert.StartsWith("pending|v1|", pendingState);
            Assert.Contains(FakeJobId, pendingState);
            Assert.Contains(FakeJobId, failed.StdOut + failed.StdErr);
            Assert.Contains("Check that job", failed.StdOut + failed.StdErr, StringComparison.OrdinalIgnoreCase);

            // An unchanged retry of a pending attempt that may have reached the server must not resend it.
            var retryEnv = SigningEnvironment(keyFile, failLog);
            var retried = await RunDotnetAsync(BuildArgs(repoRoot, failRoot, script, enabled: true, noRestore: true), repoRoot, retryEnv);
            Assert.NotEqual(0, retried.ExitCode);
            Assert.False(File.Exists(Path.Combine(failRoot, "pkg", "SampleConsumer.dll")));
            Assert.False(File.Exists(failLog));
            Assert.Equal(pendingState, await File.ReadAllTextAsync(failedState));
            Assert.Contains(FakeJobId, retried.StdOut + retried.StdErr);
            Assert.Contains("do not resend", retried.StdOut + retried.StdErr, StringComparison.OrdinalIgnoreCase);

            // After resolving the reported job, clearing the pending state allows a fresh job.
            File.Delete(failedState);
            var recovered = await RunDotnetAsync(BuildArgs(repoRoot, failRoot, script, enabled: true, noRestore: true), repoRoot, retryEnv);
            Assert.True(recovered.ExitCode == 0, recovered.StdOut + recovered.StdErr);
            Assert.StartsWith("ok|v1|", await File.ReadAllTextAsync(failedState));
            var recoveredPackage = Path.Combine(failRoot, "pkg", "SampleConsumer.dll");
            Assert.Contains("SIGNED-MARKER", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(recoveredPackage)));
            Assert.Single(await File.ReadAllLinesAsync(failLog));

            // A definite pre-submission failure leaves no pending marker, so a fixed retry can proceed.
            var preSubmitRoot = Path.Combine(root, "presubmit");
            Directory.CreateDirectory(preSubmitRoot);
            var preSubmitLog = Path.Combine(preSubmitRoot, "calls.log");
            var preSubmitFailed = await RunDotnetAsync(
                BuildArgs(repoRoot, preSubmitRoot, script, enabled: true),
                repoRoot,
                SigningEnvironment(keyFile, preSubmitLog, preSubmitFailure: true));
            Assert.NotEqual(0, preSubmitFailed.ExitCode);
            Assert.False(File.Exists(Path.Combine(preSubmitRoot, "pkg", "SampleConsumer.dll")));
            Assert.Empty(Directory.GetFiles(Path.Combine(preSubmitRoot, "obj"), "sealforge-sign.state", SearchOption.AllDirectories));
            var preSubmitRetry = await RunDotnetAsync(
                BuildArgs(repoRoot, preSubmitRoot, script, enabled: true, noRestore: true),
                repoRoot,
                SigningEnvironment(keyFile, preSubmitLog));
            Assert.True(preSubmitRetry.ExitCode == 0, preSubmitRetry.StdOut + preSubmitRetry.StdErr);
            Assert.Single(await File.ReadAllLinesAsync(preSubmitLog));
            Assert.Contains("SIGNED-MARKER", Encoding.Latin1.GetString(
                await File.ReadAllBytesAsync(Path.Combine(preSubmitRoot, "pkg", "SampleConsumer.dll"))));

            // A wrong SealForgeBeforeTargets value cannot let an unsigned package through.
            var typoRoot = Path.Combine(root, "typo");
            Directory.CreateDirectory(typoRoot);
            var typoLog = Path.Combine(typoRoot, "calls.log");
            var typo = await RunDotnetAsync(
                BuildArgs(repoRoot, typoRoot, script, enabled: true, beforeTargets: "Typo"),
                repoRoot,
                SigningEnvironment(keyFile, typoLog));
            Assert.True(typo.ExitCode == 0, typo.StdOut + typo.StdErr);
            var typoPackage = Path.Combine(typoRoot, "pkg", "SampleConsumer.dll");
            Assert.True(File.Exists(typoPackage));
            Assert.Contains("SIGNED-MARKER", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(typoPackage)));
            Assert.Single(await File.ReadAllLinesAsync(typoLog));

            // An early signing hook can finish before the build writes a new artifact;
            // packaging must reject that changed file instead of copying or re-signing it.
            var earlyRoot = Path.Combine(root, "early");
            Directory.CreateDirectory(earlyRoot);
            var earlyLog = Path.Combine(earlyRoot, "calls.log");
            var earlyEnv = SigningEnvironment(keyFile, earlyLog);
            var earlyFirst = await RunDotnetAsync(BuildArgs(repoRoot, earlyRoot, script, enabled: true), repoRoot, earlyEnv);
            Assert.True(earlyFirst.ExitCode == 0, earlyFirst.StdOut + earlyFirst.StdErr);
            Assert.Single(await File.ReadAllLinesAsync(earlyLog));
            var earlyStatePath = FindSingleStateFile(earlyRoot);
            var earlyFirstState = await File.ReadAllTextAsync(earlyStatePath);

            var earlyPackageDir = Path.Combine(earlyRoot, "empty-pkg");
            Directory.CreateDirectory(earlyPackageDir);
            var earlySecond = await RunDotnetAsync(
                BuildArgs(repoRoot, earlyRoot, script, enabled: true, noRestore: true, version: "8.8.8-early",
                    beforeTargets: "CopyFilesToOutputDirectory", packageDir: earlyPackageDir),
                repoRoot,
                earlyEnv);
            Assert.NotEqual(0, earlySecond.ExitCode);
            Assert.Contains("does not match the verified signed output SHA-256", earlySecond.StdOut + earlySecond.StdErr, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFiles(earlyPackageDir));
            Assert.Equal(earlyFirstState, await File.ReadAllTextAsync(earlyStatePath));
            Assert.Single(await File.ReadAllLinesAsync(earlyLog));

            // Disabled signing skips the target; packaging still copies the unsigned output.
            var disabledRoot = Path.Combine(root, "disabled");
            Directory.CreateDirectory(disabledRoot);
            var disabledEnv = SigningEnvironment(keyFile, log);
            var disabled = await RunDotnetAsync(BuildArgs(repoRoot, disabledRoot, script, enabled: false), repoRoot, disabledEnv);
            Assert.True(disabled.ExitCode == 0, disabled.StdOut + disabled.StdErr);
            var disabledPackage = Path.Combine(disabledRoot, "pkg", "SampleConsumer.dll");
            Assert.True(File.Exists(disabledPackage));
            Assert.DoesNotContain("SIGNED-MARKER", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(disabledPackage)));

            // Design-time build skips both signing and packaging.
            var designRoot = Path.Combine(root, "design");
            Directory.CreateDirectory(designRoot);
            var designLog = Path.Combine(designRoot, "calls.log");
            var designEnv = SigningEnvironment(keyFile, designLog);
            var design = await RunDotnetAsync(BuildArgs(repoRoot, designRoot, script, enabled: true, designTime: true), repoRoot, designEnv);
            Assert.True(design.ExitCode == 0, design.StdOut + design.StdErr);
            Assert.False(File.Exists(designLog));
            Assert.False(File.Exists(Path.Combine(designRoot, "pkg", "SampleConsumer.dll")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MinimalTargets_SignBeforePackaging_GuardRejectsChangedOutput_AndBothTemplatesConflict()
    {
        var repoRoot = FindRepoRoot();
        var root = Path.Combine(Path.GetTempPath(), "sealforge-msbuild-minimal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var script = CreateFakeSigner(root);
            var keyFile = Path.Combine(root, "api-key");
            await File.WriteAllTextAsync(keyFile, DummyApiKey);
            var targets = Path.Combine(repoRoot, "src", "SealForge.Cli", "Templates", "SealForge.Sign.targets");
            var incremental = Path.Combine(repoRoot, "samples", "msbuild", "SealForge.Incremental.targets");

            var projectDir = Path.Combine(root, "proj");
            Directory.CreateDirectory(projectDir);
            var project = Path.Combine(projectDir, "Minimal.csproj");
            await File.WriteAllTextAsync(project, $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Library</OutputType>
                    <SealForgeBeforeTargets>PackageIt</SealForgeBeforeTargets>
                  </PropertyGroup>
                  <Import Project="{{targets}}" />
                  <Target Name="PackageIt" AfterTargets="Build" DependsOnTargets="SealForgeSign;SealForgeVerifySignedOutput">
                    <MakeDir Directories="$(PackageDir)" />
                    <Copy SourceFiles="$(TargetPath)" DestinationFolder="$(PackageDir)" />
                  </Target>
                </Project>
                """);

            List<string> Args(string scenario, string packageDir, bool enabled, bool noRestore = false, string? version = null, string? beforeTargets = null)
            {
                var args = new List<string>
                {
                    "build", project, "-c", "Release", "--nologo", "-v", "quiet", "-nodeReuse:false",
                    $"-p:BaseOutputPath={Path.Combine(root, scenario, "out")}{Path.DirectorySeparatorChar}",
                    $"-p:BaseIntermediateOutputPath={Path.Combine(root, scenario, "obj")}{Path.DirectorySeparatorChar}",
                    $"-p:PackageDir={packageDir}{Path.DirectorySeparatorChar}",
                    $"-p:SealForgeBinary={script}"
                };
                if (noRestore) args.Add("--no-restore");
                if (enabled) args.Add("-p:SealForgeEnabled=true");
                if (version is not null) args.Add($"-p:Version={version}");
                if (beforeTargets is not null) args.Add($"-p:SealForgeBeforeTargets={beforeTargets}");
                return args;
            }

            static string PackagedDll(string packageDir) => Directory.GetFiles(packageDir, "*.dll").Single();

            // Disabled: no signing, package still copies the unsigned output.
            var disabledLog = Path.Combine(root, "disabled.log");
            var disabledPkg = Path.Combine(root, "disabled-pkg");
            var disabled = await RunDotnetAsync(
                Args("disabled", disabledPkg, enabled: false), projectDir,
                SigningEnvironment(keyFile, disabledLog));
            Assert.True(disabled.ExitCode == 0, disabled.StdOut + disabled.StdErr);
            Assert.False(File.Exists(disabledLog));
            Assert.DoesNotContain("SIGNED-MARKER", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(PackagedDll(disabledPkg))));

            // Enabled: signs before packaging and copies the signed artifact.
            var log = Path.Combine(root, "calls.log");
            var env = SigningEnvironment(keyFile, log);
            var okPkg = Path.Combine(root, "ok-pkg");
            var ok = await RunDotnetAsync(Args("ok", okPkg, enabled: true), projectDir, env);
            Assert.True(ok.ExitCode == 0, ok.StdOut + ok.StdErr);
            Assert.Contains("SIGNED-MARKER", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(PackagedDll(okPkg))));
            Assert.Single(await File.ReadAllLinesAsync(log));

            // Signing failure stops the build and nothing is packaged.
            var failPkg = Path.Combine(root, "fail-pkg");
            var failed = await RunDotnetAsync(
                Args("fail", failPkg, enabled: true), projectDir,
                SigningEnvironment(keyFile, log, fail: true));
            Assert.NotEqual(0, failed.ExitCode);
            Assert.False(Directory.Exists(failPkg) && Directory.GetFiles(failPkg, "*.dll").Length > 0);

            // An early signing hook lets Build overwrite the output; the guard refuses to package it.
            var earlyPkg = Path.Combine(root, "early-pkg");
            Directory.CreateDirectory(earlyPkg);
            var early = await RunDotnetAsync(
                Args("ok", earlyPkg, enabled: true, noRestore: true, version: "8.8.8-early",
                    beforeTargets: "CopyFilesToOutputDirectory"),
                projectDir, env);
            Assert.NotEqual(0, early.ExitCode);
            Assert.Contains("does not match the verified signed output SHA-256", early.StdOut + early.StdErr, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFiles(earlyPkg));

            // Importing both template files fails the build instead of signing twice.
            var bothDir = Path.Combine(root, "both");
            Directory.CreateDirectory(bothDir);
            var bothProject = Path.Combine(bothDir, "Both.csproj");
            await File.WriteAllTextAsync(bothProject, $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Library</OutputType>
                    <SealForgeEnabled>true</SealForgeEnabled>
                    <SealForgeBeforeTargets>PackageIt</SealForgeBeforeTargets>
                  </PropertyGroup>
                  <Import Project="{{targets}}" />
                  <Import Project="{{incremental}}" />
                  <Target Name="PackageIt" AfterTargets="Build" DependsOnTargets="SealForgeVerifySignedOutput">
                    <MakeDir Directories="$(PackageDir)" />
                  </Target>
                </Project>
                """);
            var both = await RunDotnetAsync(
                new[]
                {
                    "build", bothProject, "-c", "Release", "--nologo", "-v", "quiet", "-nodeReuse:false",
                    $"-p:BaseOutputPath={Path.Combine(bothDir, "out")}{Path.DirectorySeparatorChar}",
                    $"-p:BaseIntermediateOutputPath={Path.Combine(bothDir, "obj")}{Path.DirectorySeparatorChar}",
                    $"-p:SealForgeBinary={script}"
                },
                bothDir, env);
            Assert.NotEqual(0, both.ExitCode);
            Assert.Contains("keep only one of them", both.StdOut + both.StdErr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
