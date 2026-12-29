using System.Text;
using System.Text.RegularExpressions;
using SealForge.Client;

namespace SealForge.Cli.Tests;

public class CliArgumentAndConfigTests
{
    [Fact]
    public async Task HelpAndVersion_DoNotUseNetworkAndPrintValidVersion()
    {
        using var ctx = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP for help/version"));
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "--help" }));
        Assert.NotEmpty(ctx.Console.OutWriter.ToString());
        Assert.Empty(ctx.Console.ErrorWriter.ToString());

        using var versionCtx = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        Assert.Equal(0, await versionCtx.App.RunAsync(new[] { "--version" }));
        Assert.Matches(new Regex(@"^sealforge \d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?\r?\n?$"), versionCtx.Console.OutWriter.ToString());
        Assert.Empty(versionCtx.Console.ErrorWriter.ToString());

        using var signHelp = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        Assert.Equal(0, await signHelp.App.RunAsync(new[] { "sign", "--help" }));
        Assert.NotEmpty(signHelp.Console.OutWriter.ToString());
    }

    [Fact]
    public async Task MissingOrUnknownCommand_IsUsageError()
    {
        using var ctx = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        Assert.Equal(2, await ctx.App.RunAsync(Array.Empty<string>()));
        Assert.NotEmpty(ctx.Console.ErrorWriter.ToString());

        using var unknown = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        Assert.Equal(2, await unknown.App.RunAsync(new[] { "frobnicate" }));
        Assert.NotEmpty(unknown.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task SignValidation_FailsBeforeAnyHttpAndLeavesTargetUntouched()
    {
        var cases = new (string Name, Func<CliTestContext, (string[] Args, Action AssertTarget)> Create)[]
        {
            ("sign without arguments", _ => (new[] { "sign" }, () => { })),
            ("missing --in-place", ctx =>
            {
                var file = ctx.CreateFile("My App.exe", CliTestData.Original);
                return (new[] { "sign", file }, () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("missing file", ctx =>
            {
                var file = Path.Combine(ctx.TempRoot, "missing.exe");
                return (new[] { "sign", file, "--in-place" }, () => Assert.False(File.Exists(file)));
            }),
            ("empty file", ctx =>
            {
                var file = ctx.CreateFile("empty.exe", Array.Empty<byte>());
                return (new[] { "sign", file, "--in-place" }, () => Assert.Empty(File.ReadAllBytes(file)));
            }),
            ("directory target", ctx =>
            {
                var dir = Path.Combine(ctx.TempRoot, "folder");
                Directory.CreateDirectory(dir);
                return (new[] { "sign", dir, "--in-place" }, () => Assert.True(Directory.Exists(dir)));
            }),
            ("unsupported extension", ctx =>
            {
                var file = ctx.CreateFile("file.txt", CliTestData.Original);
                return (new[] { "sign", file, "--in-place" }, () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("plain zip extension", ctx =>
            {
                var file = ctx.CreateFile("Archive.zip", CliTestData.Original);
                return (new[] { "sign", file, "--in-place" }, () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("non-positive timeout", ctx =>
            {
                var file = ctx.CreateFile("timeout.exe", CliTestData.Original);
                return (new[] { "sign", file, "--in-place", "--timeout", "00:00:00" }, () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("correlation id too long", ctx =>
            {
                var file = ctx.CreateFile("correlation.exe", CliTestData.Original);
                return (new[] { "sign", file, "--in-place", "--correlation-id", new string('x', 256) },
                    () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("unknown option", ctx =>
            {
                var file = ctx.CreateFile("unknown.exe", CliTestData.Original);
                return (new[] { "sign", file, "--in-place", "--unknown" }, () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("multiple input paths", ctx =>
            {
                var file = ctx.CreateFile("first.exe", CliTestData.Original);
                var other = ctx.CreateFile("second.exe", CliTestData.Original);
                return (new[] { "sign", file, other, "--in-place" }, () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("conflicting inner selectors", ctx =>
            {
                var file = ctx.CreateFile("Package.nupkg", CliTestData.Original);
                return (new[] { "sign", file, "--in-place", "--inner-extensions", ".dll", "--inner-entry", "lib/A.dll" },
                    () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("inner selection on non-nupkg", ctx =>
            {
                var file = ctx.CreateFile("MyApp.exe", CliTestData.Original);
                return (new[] { "sign", file, "--in-place", "--inner-entry", "lib/A.dll" },
                    () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("inner selection on vsto bundle", ctx =>
            {
                var file = ctx.CreateFile("AddIn.vsto.zip", CliTestData.Original);
                return (new[] { "sign", file, "--in-place", "--inner-entry", "lib/A.dll" },
                    () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("both --in-place and --output", ctx =>
            {
                var file = ctx.CreateFile("both.exe", CliTestData.Original);
                var output = Path.Combine(ctx.TempRoot, "out", "both.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                return (new[] { "sign", file, "--in-place", "--output", output },
                    () =>
                    {
                        Assert.Equal(CliTestData.Original, File.ReadAllBytes(file));
                        Assert.False(File.Exists(output));
                    });
            }),
            ("output path equals input", ctx =>
            {
                var file = ctx.CreateFile("same.exe", CliTestData.Original);
                return (new[] { "sign", file, "--output", file },
                    () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("output path is a directory", ctx =>
            {
                var file = ctx.CreateFile("dirout.exe", CliTestData.Original);
                var dir = Path.Combine(ctx.TempRoot, "existing-dir");
                Directory.CreateDirectory(dir);
                return (new[] { "sign", file, "--output", dir },
                    () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("output directory missing", ctx =>
            {
                var file = ctx.CreateFile("missingdir.exe", CliTestData.Original);
                var output = Path.Combine(ctx.TempRoot, "missing", "out.exe");
                return (new[] { "sign", file, "--output", output },
                    () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            }),
            ("duplicate --output", ctx =>
            {
                var file = ctx.CreateFile("dup.exe", CliTestData.Original);
                var first = Path.Combine(ctx.TempRoot, "first.exe");
                var second = Path.Combine(ctx.TempRoot, "second.exe");
                return (new[] { "sign", file, "--output", first, "--output", second },
                    () =>
                    {
                        Assert.Equal(CliTestData.Original, File.ReadAllBytes(file));
                        Assert.False(File.Exists(first));
                        Assert.False(File.Exists(second));
                    });
            }),
            ("empty --output", ctx =>
            {
                var file = ctx.CreateFile("emptyout.exe", CliTestData.Original);
                return (new[] { "sign", file, "--output=" },
                    () => Assert.Equal(CliTestData.Original, File.ReadAllBytes(file)));
            })
        };

        foreach (var (name, create) in cases)
        {
            using var ctx = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP during validation"));
            ctx.ConfigureEnvironment();
            var (args, assertTarget) = create(ctx);
            var exit = await ctx.App.RunAsync(args);
            Assert.True(exit == 2, $"{name}: expected exit 2, got {exit}");
            Assert.Empty(ctx.Handler.Requests);
            Assert.NotEmpty(ctx.Console.ErrorWriter.ToString());
            assertTarget();
        }
    }

    [Fact]
    public async Task CompleteEnvironment_WinsOverProfile_AndDoesNotReadProfile()
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        ctx.ConfigureEnvironment();
        ctx.CountingProfile.ThrowOnLoad = true;
        ctx.SaveProfile(url: new Uri("https://profile-server.test/"), key: "profile-key-MUST-NOT-BE-USED");
        var file = ctx.CreateFile("MyApp.exe", CliTestData.Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
        Assert.True(exit == 0, $"exit {exit}: {ctx.Console.ErrorWriter}");
        Assert.Equal(0, ctx.CountingProfile.LoadCalls);
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(file));
        Assert.All(ctx.Handler.Requests, r => Assert.Equal("sealforge.test", r.Uri.Host));
        Assert.All(ctx.Handler.Requests, r =>
            Assert.Equal($"Bearer {CliTestContext.ApiKey}", r.Headers["Authorization"].Single()));
    }

    [Fact]
    public async Task ProfileOnly_WorksOnWindowsWhenEnvironmentAbsent()
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        ctx.ClearEnvironment();
        ctx.Env.IsWindows = true;
        ctx.SaveProfile();
        var file = ctx.CreateFile("MyApp.exe", CliTestData.Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
        Assert.True(exit == 0, $"exit {exit}: {ctx.Console.ErrorWriter}");
        Assert.True(ctx.CountingProfile.LoadCalls >= 1);
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task NoConfiguration_AndNonWindowsProfile_AreConfigurationErrors()
    {
        using var noConfig = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"), isWindows: true);
        var file = noConfig.CreateFile("MyApp.exe", CliTestData.Original);
        Assert.Equal(2, await noConfig.App.RunAsync(new[] { "sign", file, "--in-place" }));
        Assert.Empty(noConfig.Handler.Requests);
        Assert.Contains(ConfigurationResolver.UrlVariable, noConfig.Console.ErrorWriter.ToString());
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(file));

        using var nonWindows = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"), isWindows: false);
        nonWindows.SaveProfile();
        nonWindows.CountingProfile.ThrowOnLoad = true;
        var file2 = nonWindows.CreateFile("MyApp.exe", CliTestData.Original);
        Assert.Equal(2, await nonWindows.App.RunAsync(new[] { "sign", file2, "--in-place" }));
        Assert.Equal(0, nonWindows.CountingProfile.LoadCalls);
        Assert.Empty(nonWindows.Handler.Requests);
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(file2));
    }

    [Fact]
    public async Task PartialEnvironmentCombinations_NeverReadProfileOrCallHttp()
    {
        var variables = new[] { ConfigurationResolver.UrlVariable, ConfigurationResolver.AssignmentVariable, ConfigurationResolver.ApiKeyFileVariable };
        var validValues = new Dictionary<string, string>();
        using var keyHolder = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        validValues[ConfigurationResolver.UrlVariable] = "https://sealforge.test";
        validValues[ConfigurationResolver.AssignmentVariable] = CliTestContext.AssignmentId.ToString("D");
        validValues[ConfigurationResolver.ApiKeyFileVariable] = keyHolder.CreateKeyFile();

        for (var mask = 1; mask < 7; mask++)
        {
            using var ctx = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
            ctx.ClearEnvironment();
            ctx.CountingProfile.ThrowOnLoad = true;
            ctx.SaveProfile();
            var file = ctx.CreateFile("MyApp.exe", CliTestData.Original);
            var missing = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                if ((mask & (1 << i)) != 0)
                    ctx.Env.Variables[variables[i]] = validValues[variables[i]];
                else
                    missing.Add(variables[i]);
            }

            var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
            Assert.Equal(2, exit);
            Assert.Empty(ctx.Handler.Requests);
            Assert.Equal(0, ctx.CountingProfile.LoadCalls);
            Assert.Equal(CliTestData.Original, File.ReadAllBytes(file));
            Assert.Contains(missing, name => ctx.Console.ErrorWriter.ToString().Contains(name, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task DefinedEmptyOrInvalidEnvironmentValues_NameTheVariableAndNeverFallBackToProfile()
    {
        var cases = new List<(string Name, string? Value)>
        {
            (ConfigurationResolver.UrlVariable, ""),
            (ConfigurationResolver.AssignmentVariable, ""),
            (ConfigurationResolver.ApiKeyFileVariable, ""),
            (ConfigurationResolver.UrlVariable, "http://sealforge.test"),
            (ConfigurationResolver.UrlVariable, "not-a-url"),
            (ConfigurationResolver.UrlVariable, "https://user:pass@sealforge.test"),
            (ConfigurationResolver.UrlVariable, "https://sealforge.test/?x=1"),
            (ConfigurationResolver.UrlVariable, "https://sealforge.test/#fragment"),
            (ConfigurationResolver.UrlVariable, "https://sealforge.test/api/v1"),
            (ConfigurationResolver.AssignmentVariable, "not-a-guid"),
            (ConfigurationResolver.AssignmentVariable, Guid.Empty.ToString("D"))
        };

        using var validKeyHolder = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        var validKeyFile = validKeyHolder.CreateKeyFile();
        foreach (var (name, value) in cases)
        {
            using var ctx = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
            ctx.ConfigureEnvironment(keyFile: validKeyFile);
            ctx.Env.Variables[name] = value;
            ctx.CountingProfile.ThrowOnLoad = true;
            ctx.SaveProfile();
            var file = ctx.CreateFile("MyApp.exe", CliTestData.Original);

            var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
            Assert.Equal(2, exit);
            Assert.Empty(ctx.Handler.Requests);
            Assert.Equal(0, ctx.CountingProfile.LoadCalls);
            var err = ctx.Console.ErrorWriter.ToString();
            Assert.Contains(name, err);
            if (!string.IsNullOrEmpty(value))
                Assert.DoesNotContain(value, err);
            Assert.Equal(CliTestData.Original, File.ReadAllBytes(file));
        }
    }

    [Fact]
    public async Task ApiKeyFileErrors_AreNamedWithoutLeakingKeyOrPath()
    {
        const string secret = "SUPER-SECRET-KEY-VALUE";
        var contents = new[]
        {
            "",
            secret + "\nSECOND-LINE",
            secret + "\n\n",
            secret + " with-space\n"
        };
        foreach (var content in contents)
        {
            using var ctx = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
            var keyFile = ctx.CreateKeyFile(content);
            ctx.ConfigureEnvironment(keyFile: keyFile);
            ctx.CountingProfile.ThrowOnLoad = true;
            var file = ctx.CreateFile("MyApp.exe", CliTestData.Original);
            var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
            Assert.Equal(2, exit);
            Assert.Empty(ctx.Handler.Requests);
            Assert.Equal(0, ctx.CountingProfile.LoadCalls);
            var err = ctx.Console.ErrorWriter.ToString();
            Assert.Contains(ConfigurationResolver.ApiKeyFileVariable, err);
            Assert.DoesNotContain(secret, err);
            Assert.DoesNotContain(keyFile, err);
        }

        using var missing = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        missing.ConfigureEnvironment(keyFile: Path.Combine(missing.TempRoot, "does-not-exist"));
        var missingFile = missing.CreateFile("MyApp.exe", CliTestData.Original);
        Assert.Equal(2, await missing.App.RunAsync(new[] { "sign", missingFile, "--in-place" }));
        Assert.Empty(missing.Handler.Requests);
        Assert.Contains(ConfigurationResolver.ApiKeyFileVariable, missing.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task TrailingCrLfInKeyFile_IsAccepted()
    {
        using var ctx = new CliTestContext(CliTestContext.SuccessFlow);
        ctx.ConfigureEnvironment(keyFile: ctx.CreateKeyFile(CliTestContext.ApiKey + "\r\n"));
        var file = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
        Assert.True(exit == 0, $"exit {exit}: {ctx.Console.ErrorWriter}");
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task EnvironmentAuthFailure_DoesNotFallBackToWorkingProfile()
    {
        using var ctx = new CliTestContext(_ => TestHttp.Json(401, "{\"error\":\"invalid key\"}"));
        ctx.ConfigureEnvironment();
        ctx.SaveProfile(url: new Uri("https://profile-server.test/"), key: "profile-key-MUST-NOT-BE-USED");
        ctx.CountingProfile.ThrowOnLoad = true;
        var file = ctx.CreateFile("MyApp.exe", CliTestData.Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
        Assert.Equal(3, exit);
        Assert.Single(ctx.Handler.Requests);
        Assert.Equal("sealforge.test", ctx.Handler.Requests[0].Uri.Host);
        Assert.Equal($"Bearer {CliTestContext.ApiKey}", ctx.Handler.Requests[0].Headers["Authorization"].Single());
        Assert.Equal(CliTestData.Original, File.ReadAllBytes(file));
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.ErrorWriter.ToString());
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.OutWriter.ToString());
    }

    [Fact]
    public async Task ProfileInvalidOrMissingCredential_BindsKeyToVerifiedAddress()
    {
        using var missingCredential = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        missingCredential.ClearEnvironment();
        missingCredential.Env.IsWindows = true;
        missingCredential.SaveProfile(withCredential: false);
        var file = missingCredential.CreateFile("MyApp.exe", CliTestData.Original);
        Assert.Equal(2, await missingCredential.App.RunAsync(new[] { "sign", file, "--in-place" }));
        Assert.Empty(missingCredential.Handler.Requests);

        using var invalidProfile = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        invalidProfile.ClearEnvironment();
        invalidProfile.Env.IsWindows = true;
        Directory.CreateDirectory(Path.GetDirectoryName(invalidProfile.ProfilePath)!);
        File.WriteAllText(invalidProfile.ProfilePath, "{not json");
        var file2 = invalidProfile.CreateFile("MyApp.exe", CliTestData.Original);
        Assert.Equal(2, await invalidProfile.App.RunAsync(new[] { "sign", file2, "--in-place" }));
        Assert.Empty(invalidProfile.Handler.Requests);

        // The credential is stored under the old URL only. A profile pointing elsewhere must not send it.
        using var changedServer = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"));
        changedServer.ClearEnvironment();
        changedServer.Env.IsWindows = true;
        changedServer.Profile.Save(new StoredProfile("https://server-a.test/", CliTestContext.AssignmentId));
        changedServer.Credentials.Write(new Uri("https://server-a.test/"), "key-for-a");
        changedServer.Profile.Save(new StoredProfile("https://server-b.test/", CliTestContext.AssignmentId));
        var file3 = changedServer.CreateFile("MyApp.exe", CliTestData.Original);
        Assert.Equal(2, await changedServer.App.RunAsync(new[] { "sign", file3, "--in-place" }));
        Assert.Empty(changedServer.Handler.Requests);
        Assert.False(changedServer.Credentials.Keys.ContainsKey("https://server-b.test/"));
    }
}
