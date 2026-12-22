using System.Text;
using System.Text.RegularExpressions;
using SealForge.Client;

namespace SealForge.Cli.Tests;

public class CliArgumentAndConfigTests
{
    private static readonly byte[] Original = Encoding.UTF8.GetBytes("original-binary");
    private static readonly byte[] Signed = Encoding.UTF8.GetBytes("signed-binary-output");

    private static HttpResponseMessage SuccessFlow(RecordedRequest request)
    {
        if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == "/api/v1/signing-permissions")
            return CliTestContext.PermissionsResponse();
        if (request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/v1/jobs")
            return CliTestContext.CreatedResponse();
        if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}")
            return CliTestContext.ReadyResponse(Signed);
        if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath == $"/api/v1/jobs/{CliTestContext.JobId:D}/download")
            return TestHttp.Binary(200, Signed);
        throw new Xunit.Sdk.XunitException($"Unexpected {request.Method} {request.Uri}");
    }

    [Fact]
    public async Task HelpAndVersion_DoNotUseNetwork()
    {
        using var ctx = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP for help/version"));
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "--help" }));
        var help = ctx.Console.OutWriter.ToString();
        Assert.Contains("configure", help);
        Assert.Contains("sign <artifact> --in-place", help);
        Assert.Contains("--timeout", help);
        Assert.Contains("00:15:00", help);
        Assert.Contains("sealforge sign \"MyApp.exe\" --in-place", help);
        Assert.Contains("sealforge sign \"MySetup.msi\" --in-place --timeout 00:15:00 --correlation-id build-42", help);
        Assert.Contains("sealforge sign \"Package.nupkg\" --in-place --inner-extensions .dll,.exe", help);
        Assert.Contains("sealforge sign \"Package.nupkg\" --in-place --inner-entry \"lib/net10.0/A.dll\" --inner-entry \"tools/B.exe\"", help);
        Assert.Empty(ctx.Console.ErrorWriter.ToString());

        var versionCtx = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        using (versionCtx)
        {
            Assert.Equal(0, await versionCtx.App.RunAsync(new[] { "--version" }));
            Assert.Matches(new Regex("^sealforge 0\\.1\\.0\\r?\\n?$"), versionCtx.Console.OutWriter.ToString());
        }

        using var signHelp = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        Assert.Equal(0, await signHelp.App.RunAsync(new[] { "sign", "--help" }));
        Assert.Contains("--in-place", signHelp.Console.OutWriter.ToString());
        Assert.Contains("00:15:00", signHelp.Console.OutWriter.ToString());
    }

    [Fact]
    public async Task MissingOrUnknownCommand_IsUsageError()
    {
        using var ctx = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        Assert.Equal(2, await ctx.App.RunAsync(Array.Empty<string>()));
        Assert.Contains("Error:", ctx.Console.ErrorWriter.ToString());
        Assert.Single(ctx.Console.ErrorWriter.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));

        using var unknown = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        Assert.Equal(2, await unknown.App.RunAsync(new[] { "frobnicate" }));
        Assert.Contains("frobnicate", unknown.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task SignValidation_FailsBeforeAnyHttpAndLeavesFileUntouched()
    {
        var cases = new List<string[]>
        {
            Array.Empty<string>(),
            new[] { "file.exe" }, // missing --in-place
            new[] { "missing.exe", "--in-place" },
            new[] { "empty.exe", "--in-place" },
            new[] { "dir", "--in-place" },
            new[] { "file.txt", "--in-place" },
            new[] { "file.exe", "--in-place", "--timeout", "00:00:00" },
            new[] { "file.exe", "--in-place", "--timeout", "bad" },
            new[] { "file.exe", "--in-place", "--timeout", "-00:00:01" },
            new[] { "file.exe", "--in-place", "--timeout", "100.00:00:00" },
            new[] { "file.exe", "--in-place", "--correlation-id", new string('x', 256) },
            new[] { "file.exe", "--in-place", "--unknown" },
            new[] { "file.exe", "other.exe", "--in-place" },
            new[] { "package.nupkg", "--in-place", "--inner-extensions", ".dll", "--inner-entry", "a.dll" },
            new[] { "file.exe", "--in-place", "--inner-extensions", ".dll" },
            new[] { "file.exe", "--in-place", "--inner-entry", "a.dll" },
            new[] { "package.nupkg", "--in-place", "--inner-entry", "bad\\path.dll" },
            new[] { "package.nupkg", "--in-place", "--inner-entry", "a.dll", "--inner-entry", "a.dll" },
            new[] { "package.nupkg", "--in-place", "--inner-entries-257" }
        };

        foreach (var args in cases)
        {
            using var ctx = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP allowed during validation"));
            ctx.ConfigureEnvironment();
            var file = ctx.CreateFile("file.exe", Original);
            ctx.CreateFile("empty.exe", Array.Empty<byte>());
            ctx.CreateFile("file.txt", Original);
            ctx.CreateFile("package.nupkg", Original);
            Directory.CreateDirectory(Path.Combine(ctx.TempRoot, "dir"));

            string[] actualArgs;
            if (args.Length > 0 && args[0] == "package.nupkg" && args.Contains("--inner-entries-257"))
            {
                var list = new List<string> { "package.nupkg", "--in-place" };
                for (var i = 0; i < 257; i++)
                {
                    list.Add("--inner-entry");
                    list.Add($"lib/File{i}.dll");
                }
                actualArgs = list.ToArray();
            }
            else if (args.Length > 0 && args[0] == "file.exe")
            {
                actualArgs = new[] { "sign" }.Concat(args).ToArray();
            }
            else if (args.Length > 0 && args[0] == "package.nupkg")
            {
                actualArgs = new[] { "sign" }.Concat(args).ToArray();
            }
            else
            {
                actualArgs = new[] { "sign" }.Concat(args).ToArray();
            }

            if (args.Length == 0)
            {
                // Empty sign argument list is a usage error.
                actualArgs = new[] { "sign" };
            }

            var exit = await ctx.App.RunAsync(actualArgs);
            Assert.Equal(2, exit);
            Assert.Empty(ctx.Handler.Requests);
            Assert.Equal(Original, File.ReadAllBytes(file));
            Assert.Contains("Error:", ctx.Console.ErrorWriter.ToString());
        }
    }

    [Fact]
    public async Task MissingInPlace_IsReportedBeforeFileIsSent()
    {
        using var ctx = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        ctx.ConfigureEnvironment();
        var path = ctx.CreateFile("My App.exe", Original);
        var exit = await ctx.App.RunAsync(new[] { "sign", path });
        Assert.Equal(2, exit);
        Assert.Empty(ctx.Handler.Requests);
        Assert.Contains("--in-place", ctx.Console.ErrorWriter.ToString());
        Assert.Equal(Original, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task CompleteEnvironment_WinsOverProfile_AndDoesNotReadProfile()
    {
        using var ctx = new CliTestContext((request, _) => SuccessFlow(request));
        ctx.ConfigureEnvironment();
        ctx.CountingProfile.ThrowOnLoad = true;
        ctx.SaveProfile(url: new Uri("https://profile-server.test/"), key: "profile-key-MUST-NOT-BE-USED");
        var file = ctx.CreateFile("MyApp.exe", Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
        Assert.Equal(0, exit);
        Assert.Equal(0, ctx.CountingProfile.LoadCalls);
        Assert.Equal(Signed, File.ReadAllBytes(file));
        Assert.All(ctx.Handler.Requests, r => Assert.Equal("sealforge.test", r.Uri.Host));
        Assert.All(ctx.Handler.Requests, r =>
            Assert.Equal($"Bearer {CliTestContext.ApiKey}", r.Headers["Authorization"].Single()));
    }

    [Fact]
    public async Task ProfileOnly_WorksOnWindowsWhenEnvironmentAbsent()
    {
        using var ctx = new CliTestContext((request, _) => SuccessFlow(request));
        ctx.ClearEnvironment();
        ctx.Env.IsWindows = true;
        ctx.SaveProfile();
        var file = ctx.CreateFile("MyApp.exe", Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
        Assert.Equal(0, exit);
        Assert.True(ctx.CountingProfile.LoadCalls >= 1);
        Assert.Equal(Signed, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task NoConfiguration_AndNonWindowsProfile_AreConfigurationErrors()
    {
        using var noConfig = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"), isWindows: true);
        var file = noConfig.CreateFile("MyApp.exe", Original);
        Assert.Equal(2, await noConfig.App.RunAsync(new[] { "sign", file, "--in-place" }));
        Assert.Empty(noConfig.Handler.Requests);
        var message = noConfig.Console.ErrorWriter.ToString();
        Assert.Contains("SEALFORGE_URL", message);
        Assert.Contains("configure", message);
        Assert.Equal(Original, File.ReadAllBytes(file));

        using var nonWindows = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"), isWindows: false);
        nonWindows.SaveProfile();
        nonWindows.CountingProfile.ThrowOnLoad = true;
        var file2 = nonWindows.CreateFile("MyApp.exe", Original);
        Assert.Equal(2, await nonWindows.App.RunAsync(new[] { "sign", file2, "--in-place" }));
        Assert.Equal(0, nonWindows.CountingProfile.LoadCalls);
        Assert.Empty(nonWindows.Handler.Requests);
        Assert.Equal(Original, File.ReadAllBytes(file2));
    }

    [Fact]
    public async Task PartialEnvironmentCombinations_NeverReadProfileOrCallHttp()
    {
        var variables = new[] { ConfigurationResolver.UrlVariable, ConfigurationResolver.AssignmentVariable, ConfigurationResolver.ApiKeyFileVariable };
        var validValues = new Dictionary<string, string>();
        using var keyHolder = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        validValues[ConfigurationResolver.UrlVariable] = "https://sealforge.test";
        validValues[ConfigurationResolver.AssignmentVariable] = CliTestContext.AssignmentId.ToString("D");
        validValues[ConfigurationResolver.ApiKeyFileVariable] = keyHolder.CreateKeyFile();

        for (var mask = 1; mask < 7; mask++)
        {
            using var ctx = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
            ctx.ClearEnvironment();
            ctx.CountingProfile.ThrowOnLoad = true;
            ctx.SaveProfile();
            var file = ctx.CreateFile("MyApp.exe", Original);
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
            Assert.Equal(Original, File.ReadAllBytes(file));
            Assert.Contains(missing, name => ctx.Console.ErrorWriter.ToString().Contains(name, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task DefinedEmptyOrInvalidEnvironmentValues_NameTheVariableAndNeverFallBackToProfile()
    {
        var cases = new List<(string Name, string? Value, string ExpectedName)>
        {
            (ConfigurationResolver.UrlVariable, "", ConfigurationResolver.UrlVariable),
            (ConfigurationResolver.AssignmentVariable, "", ConfigurationResolver.AssignmentVariable),
            (ConfigurationResolver.ApiKeyFileVariable, "", ConfigurationResolver.ApiKeyFileVariable),
            (ConfigurationResolver.UrlVariable, "http://sealforge.test", ConfigurationResolver.UrlVariable),
            (ConfigurationResolver.UrlVariable, "not-a-url", ConfigurationResolver.UrlVariable),
            (ConfigurationResolver.UrlVariable, "https://user:pass@sealforge.test", ConfigurationResolver.UrlVariable),
            (ConfigurationResolver.UrlVariable, "https://sealforge.test/?x=1", ConfigurationResolver.UrlVariable),
            (ConfigurationResolver.UrlVariable, "https://sealforge.test/#fragment", ConfigurationResolver.UrlVariable),
            (ConfigurationResolver.UrlVariable, "https://sealforge.test/api/v1", ConfigurationResolver.UrlVariable),
            (ConfigurationResolver.AssignmentVariable, "not-a-guid", ConfigurationResolver.AssignmentVariable),
            (ConfigurationResolver.AssignmentVariable, Guid.Empty.ToString("D"), ConfigurationResolver.AssignmentVariable)
        };

        using var validKeyHolder = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        var validKeyFile = validKeyHolder.CreateKeyFile();
        foreach (var (name, value, expectedName) in cases)
        {
            using var ctx = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
            ctx.ConfigureEnvironment(keyFile: validKeyFile);
            ctx.Env.Variables[name] = value;
            ctx.CountingProfile.ThrowOnLoad = true;
            ctx.SaveProfile();
            var file = ctx.CreateFile("MyApp.exe", Original);

            var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
            Assert.Equal(2, exit);
            Assert.Empty(ctx.Handler.Requests);
            Assert.Equal(0, ctx.CountingProfile.LoadCalls);
            Assert.Contains(expectedName, ctx.Console.ErrorWriter.ToString());
            if (!string.IsNullOrEmpty(value) && value != "http://sealforge.test" && value != "https://sealforge.test/api/v1")
                Assert.DoesNotContain(value, ctx.Console.ErrorWriter.ToString());
            Assert.Equal(Original, File.ReadAllBytes(file));
        }
    }

    [Fact]
    public async Task ApiKeyFileErrors_AreNamedWithoutLeakingKeyOrPath()
    {
        const string secret = "SUPER-SECRET-KEY-VALUE";
        var contents = new[]
        {
            "",
            "   \n",
            secret + "\nSECOND-LINE",
            secret + "\n\n",
            secret + " with-space\n",
            secret + "\t\n"
        };
        foreach (var content in contents)
        {
            using var ctx = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
            var keyFile = ctx.CreateKeyFile(content);
            ctx.ConfigureEnvironment(keyFile: keyFile);
            ctx.CountingProfile.ThrowOnLoad = true;
            var file = ctx.CreateFile("MyApp.exe", Original);
            var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
            Assert.Equal(2, exit);
            Assert.Empty(ctx.Handler.Requests);
            Assert.Equal(0, ctx.CountingProfile.LoadCalls);
            var err = ctx.Console.ErrorWriter.ToString();
            Assert.Contains(ConfigurationResolver.ApiKeyFileVariable, err);
            Assert.DoesNotContain(secret, err);
            Assert.DoesNotContain(keyFile, err);
        }

        using var missing = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        missing.ConfigureEnvironment(keyFile: Path.Combine(missing.TempRoot, "does-not-exist"));
        var missingFile = missing.CreateFile("MyApp.exe", Original);
        Assert.Equal(2, await missing.App.RunAsync(new[] { "sign", missingFile, "--in-place" }));
        Assert.Empty(missing.Handler.Requests);
        Assert.Contains(ConfigurationResolver.ApiKeyFileVariable, missing.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task TrailingCrLfInKeyFile_IsAccepted()
    {
        using var ctx = new CliTestContext((request, _) => SuccessFlow(request));
        ctx.ConfigureEnvironment(keyFile: ctx.CreateKeyFile(CliTestContext.ApiKey + "\r\n"));
        var file = ctx.CreateFile("MyApp.exe", Original);
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "sign", file, "--in-place" }));
        Assert.Equal(Signed, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task EnvironmentAuthFailure_DoesNotFallBackToWorkingProfile()
    {
        using var ctx = new CliTestContext((_, _) => TestHttp.Json(401, "{\"error\":\"invalid key\"}"));
        ctx.ConfigureEnvironment();
        ctx.SaveProfile(url: new Uri("https://profile-server.test/"), key: "profile-key-MUST-NOT-BE-USED");
        ctx.CountingProfile.ThrowOnLoad = true;
        var file = ctx.CreateFile("MyApp.exe", Original);

        var exit = await ctx.App.RunAsync(new[] { "sign", file, "--in-place" });
        Assert.Equal(3, exit);
        Assert.Single(ctx.Handler.Requests);
        Assert.Equal("sealforge.test", ctx.Handler.Requests[0].Uri.Host);
        Assert.Equal($"Bearer {CliTestContext.ApiKey}", ctx.Handler.Requests[0].Headers["Authorization"].Single());
        Assert.Equal(Original, File.ReadAllBytes(file));
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.ErrorWriter.ToString());
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.OutWriter.ToString());
    }

    [Fact]
    public async Task ProfileInvalidOrMissingCredential_BindsKeyToVerifiedAddress()
    {
        using var missingCredential = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        missingCredential.ClearEnvironment();
        missingCredential.Env.IsWindows = true;
        missingCredential.SaveProfile(withCredential: false);
        var file = missingCredential.CreateFile("MyApp.exe", Original);
        Assert.Equal(2, await missingCredential.App.RunAsync(new[] { "sign", file, "--in-place" }));
        Assert.Empty(missingCredential.Handler.Requests);
        Assert.Contains("configure", missingCredential.Console.ErrorWriter.ToString());

        using var invalidProfile = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        invalidProfile.ClearEnvironment();
        invalidProfile.Env.IsWindows = true;
        Directory.CreateDirectory(Path.GetDirectoryName(invalidProfile.ProfilePath)!);
        File.WriteAllText(invalidProfile.ProfilePath, "{not json");
        var file2 = invalidProfile.CreateFile("MyApp.exe", Original);
        Assert.Equal(2, await invalidProfile.App.RunAsync(new[] { "sign", file2, "--in-place" }));
        Assert.Empty(invalidProfile.Handler.Requests);

        // The credential is stored under the old URL only. A profile pointing elsewhere must not send it.
        using var changedServer = new CliTestContext((_, _) => throw new Xunit.Sdk.XunitException("No HTTP"));
        changedServer.ClearEnvironment();
        changedServer.Env.IsWindows = true;
        changedServer.Profile.Save(new StoredProfile("https://server-a.test/", CliTestContext.AssignmentId));
        changedServer.Credentials.Write(new Uri("https://server-a.test/"), "key-for-a");
        changedServer.Profile.Save(new StoredProfile("https://server-b.test/", CliTestContext.AssignmentId));
        var file3 = changedServer.CreateFile("MyApp.exe", Original);
        Assert.Equal(2, await changedServer.App.RunAsync(new[] { "sign", file3, "--in-place" }));
        Assert.Empty(changedServer.Handler.Requests);
        Assert.False(changedServer.Credentials.Keys.ContainsKey("https://server-b.test/"));
    }
}
