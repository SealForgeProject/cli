using System.Text;
using System.Text.Json;
using SealForge.Client;

namespace SealForge.Cli.Tests;

public class CliConfigureTests
{
    private static void EnqueueConfigure(FakeConsole console, string url = "https://sealforge.test", string key = CliTestContext.ApiKey, string choice = "2")
    {
        console.LineInputs.Enqueue(url);
        console.SecretInputs.Enqueue(key);
        console.LineInputs.Enqueue(choice);
    }

    [Fact]
    public async Task Configure_StoresNormalizedUrlAssignmentAndCredentialWithoutWritingKeyToProfile()
    {
        using var ctx = new CliTestContext(request =>
        {
            Assert.Equal("/api/v1/signing-permissions", request.Uri.AbsolutePath);
            Assert.Equal($"Bearer {CliTestContext.ApiKey}", request.Headers["Authorization"].Single());
            return CliTestContext.PermissionsResponse();
        });
        EnqueueConfigure(ctx.Console, url: " https://sealforge.test/ ", choice: "2");

        var exit = await ctx.App.RunAsync(new[] { "configure" });
        Assert.Equal(0, exit);
        var output = ctx.Console.OutWriter.ToString();
        Assert.Contains("release-signing", output);
        Assert.Contains("approval-signing", output);
        Assert.Contains("EV Code Signing Token", output);
        Assert.Contains("Approval Token", output);
        Assert.Contains("ABCDEF0123456789", output);
        Assert.Contains("1122334455667788", output);
        Assert.Contains("VSTO signing: yes", output);
        Assert.Contains("VSTO signing: no", output);
        Assert.DoesNotContain(CliTestContext.ApiKey, output);
        Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.ErrorWriter.ToString());

        var stored = ctx.Profile.Load();
        Assert.NotNull(stored);
        Assert.Equal("https://sealforge.test/", stored!.ServerUrl);
        Assert.Equal(CliTestContext.SecondAssignmentId, stored.AssignmentId);
        Assert.Equal(CliTestContext.ApiKey, ctx.Credentials.Keys["https://sealforge.test/"]);
        var profileJson = File.ReadAllText(ctx.ProfilePath);
        Assert.DoesNotContain(CliTestContext.ApiKey, profileJson);
        Assert.Contains(CliTestContext.SecondAssignmentId.ToString("D"), profileJson);
        Assert.Equal(1, ctx.CountingProfile.SaveCalls);
    }

    [Fact]
    public async Task ConfiguredProfile_IsReadByAnotherApplicationInstanceLikeToolToExe()
    {
        using var ctx = new CliTestContext(request =>
        {
            if (request.Uri.AbsolutePath == "/api/v1/signing-permissions" && request.Method == HttpMethod.Get)
                return CliTestContext.PermissionsResponse();
            return CliTestContext.SuccessFlow(request);
        });
        EnqueueConfigure(ctx.Console);
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "configure" }));

        ctx.ClearEnvironment();
        var secondConsole = new FakeConsole();
        var secondProfile = new JsonProfileStore(ctx.ProfilePath);
        var secondHttp = new HttpClient(ctx.Handler) { Timeout = Timeout.InfiniteTimeSpan };
        var secondApp = new CliApplication(new CliServices
        {
            Console = secondConsole,
            Environment = ctx.Env,
            ProfileStore = secondProfile,
            CredentialStore = ctx.Credentials,
            HttpClient = secondHttp,
            TimeProvider = ctx.Time,
            ClientOptions = new SealForgeClientOptions()
        });
        var file = ctx.CreateFile("MyApp.exe", CliTestData.Original);
        var exit = await secondApp.RunAsync(new[] { "sign", file, "--in-place" });
        Assert.True(exit == 0, $"exit {exit}: {secondConsole.ErrorWriter}");
        Assert.Equal(CliTestData.Signed, File.ReadAllBytes(file));
        Assert.Contains(CliTestContext.ApiKey, ctx.Handler.Requests.Last().Headers["Authorization"].Single());
    }

    [Fact]
    public async Task Configure_EmptyList_InvalidKey_CancelOrBadSelection_PreservesExistingProfileAndCredential()
    {
        var scenarios = new List<(string Name, Func<HttpResponseMessage> Handler, string[] Lines, string?[] Secrets, int ExpectedExit, bool ExpectHttp)>
        {
            ("empty-list", () => TestHttp.Json(200, "[]"), new[] { "https://sealforge.test", "1" }, new[] { CliTestContext.ApiKey }, 2, true),
            ("invalid-key-401", () => TestHttp.Json(401, "{\"error\":\"invalid key\"}"), new[] { "https://sealforge.test", "1" }, new[] { "new-key" }, 3, true),
            ("selection-out-of-range", () => CliTestContext.PermissionsResponse(), new[] { "https://sealforge.test", "9" }, new[] { CliTestContext.ApiKey }, 2, true),
            ("selection-not-number", () => CliTestContext.PermissionsResponse(), new[] { "https://sealforge.test", "abc" }, new[] { CliTestContext.ApiKey }, 2, true),
            ("selection-empty", () => CliTestContext.PermissionsResponse(), new[] { "https://sealforge.test", "" }, new[] { CliTestContext.ApiKey }, 2, true),
            ("url-cancel", () => CliTestContext.PermissionsResponse(), Array.Empty<string>(), Array.Empty<string?>(), 130, false),
            ("secret-cancel", () => CliTestContext.PermissionsResponse(), new[] { "https://sealforge.test" }, new string?[] { null }, 130, false),
            ("invalid-url", () => CliTestContext.PermissionsResponse(), new[] { "http://plain.test" }, new[] { CliTestContext.ApiKey }, 2, false),
            ("empty-url", () => CliTestContext.PermissionsResponse(), new[] { "" }, new[] { CliTestContext.ApiKey }, 2, false),
            ("empty-secret", () => CliTestContext.PermissionsResponse(), new[] { "https://sealforge.test" }, new[] { "" }, 2, false)
        };

        foreach (var scenario in scenarios)
        {
            using var ctx = new CliTestContext(_ => scenario.Handler());
            ctx.Env.IsWindows = true;
            ctx.SaveProfile();
            var oldProfileBytes = File.ReadAllBytes(ctx.ProfilePath);
            var oldKey = ctx.Credentials.Keys["https://sealforge.test/"];
            foreach (var line in scenario.Lines) ctx.Console.LineInputs.Enqueue(line);
            foreach (var secret in scenario.Secrets) ctx.Console.SecretInputs.Enqueue(secret);

            var exit = await ctx.App.RunAsync(new[] { "configure" });
            Assert.True(exit == scenario.ExpectedExit, $"{scenario.Name}: expected {scenario.ExpectedExit}, got {exit}");
            Assert.Equal(oldProfileBytes, File.ReadAllBytes(ctx.ProfilePath));
            Assert.Equal(oldKey, ctx.Credentials.Keys["https://sealforge.test/"]);
            Assert.Equal(0, ctx.CountingProfile.SaveCalls);
            Assert.DoesNotContain(CliTestContext.ApiKey, ctx.Console.ErrorWriter.ToString());
            Assert.DoesNotContain("new-key", ctx.Console.ErrorWriter.ToString());
            if (!scenario.ExpectHttp) Assert.Empty(ctx.Handler.Requests);
        }
    }

    [Fact]
    public async Task Configure_NewServerFailure_PreservesOldProfileAndDoesNotSendOldKeyToNewServer()
    {
        using var ctx = new CliTestContext(request =>
        {
            Assert.NotEqual("old-key-DO-NOT-LEAK", request.Headers["Authorization"].Single().Replace("Bearer ", ""));
            return TestHttp.Json(403, "{\"error\":\"denied\"}");
        });
        ctx.Env.IsWindows = true;
        ctx.SaveProfile(key: "old-key-DO-NOT-LEAK");
        var oldBytes = File.ReadAllBytes(ctx.ProfilePath);
        ctx.Console.LineInputs.Enqueue("https://new-server.test");
        ctx.Console.SecretInputs.Enqueue("new-key");
        ctx.Console.LineInputs.Enqueue("1");

        var exit = await ctx.App.RunAsync(new[] { "configure" });
        Assert.Equal(3, exit);
        Assert.Single(ctx.Handler.Requests);
        Assert.Equal("new-server.test", ctx.Handler.Requests[0].Uri.Host);
        Assert.Equal("Bearer new-key", ctx.Handler.Requests[0].Headers["Authorization"].Single());
        Assert.Equal(oldBytes, File.ReadAllBytes(ctx.ProfilePath));
        Assert.Equal("old-key-DO-NOT-LEAK", ctx.Credentials.Keys["https://sealforge.test/"]);
        Assert.False(ctx.Credentials.Keys.ContainsKey("https://new-server.test/"));
        Assert.DoesNotContain("new-key", ctx.Console.ErrorWriter.ToString());
        Assert.DoesNotContain("old-key-DO-NOT-LEAK", ctx.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task Configure_ProfileSaveFailure_RollsBackCredential()
    {
        // Same server URL: previous key must be restored.
        using (var sameServer = new CliTestContext(_ => CliTestContext.PermissionsResponse()))
        {
            sameServer.Env.IsWindows = true;
            sameServer.SaveProfile(key: "old-key");
            var oldBytes = File.ReadAllBytes(sameServer.ProfilePath);
            sameServer.CountingProfile.SaveFailure = new IOException("disk full");
            EnqueueConfigure(sameServer.Console, key: "replacement-key");
            var exit = await sameServer.App.RunAsync(new[] { "configure" });
            Assert.Equal(2, exit);
            Assert.Equal(oldBytes, File.ReadAllBytes(sameServer.ProfilePath));
            Assert.Equal("old-key", sameServer.Credentials.Keys["https://sealforge.test/"]);
            Assert.DoesNotContain("replacement-key", sameServer.Console.ErrorWriter.ToString());
        }

        // Rollback failure must not claim the old configuration was preserved.
        using (var failedRollback = new CliTestContext(_ => CliTestContext.PermissionsResponse()))
        {
            failedRollback.Env.IsWindows = true;
            failedRollback.SaveProfile(key: "old-key");
            var oldBytes = File.ReadAllBytes(failedRollback.ProfilePath);
            failedRollback.CountingProfile.SaveFailure = new IOException("disk full");
            failedRollback.Credentials.WriteFailure = (_, key) =>
                key == "old-key" ? new IOException("credential store unavailable") : null;
            EnqueueConfigure(failedRollback.Console, key: "replacement-key");
            var exit = await failedRollback.App.RunAsync(new[] { "configure" });
            Assert.Equal(2, exit);
            Assert.Equal(oldBytes, File.ReadAllBytes(failedRollback.ProfilePath));
            Assert.Equal("replacement-key", failedRollback.Credentials.Keys["https://sealforge.test/"]);
            Assert.DoesNotContain("preserved", failedRollback.Console.ErrorWriter.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("replacement-key", failedRollback.Console.ErrorWriter.ToString());
        }

        // New server URL: newly written credential must be removed, old server credential untouched.
        using (var newServer = new CliTestContext(_ => CliTestContext.PermissionsResponse()))
        {
            newServer.Env.IsWindows = true;
            newServer.SaveProfile(key: "old-key");
            var oldBytes = File.ReadAllBytes(newServer.ProfilePath);
            newServer.CountingProfile.SaveFailure = new IOException("disk full");
            newServer.Console.LineInputs.Enqueue("https://new-server.test");
            newServer.Console.SecretInputs.Enqueue("replacement-key");
            newServer.Console.LineInputs.Enqueue("1");
            var exit = await newServer.App.RunAsync(new[] { "configure" });
            Assert.Equal(2, exit);
            Assert.Equal(oldBytes, File.ReadAllBytes(newServer.ProfilePath));
            Assert.Equal("old-key", newServer.Credentials.Keys["https://sealforge.test/"]);
            Assert.False(newServer.Credentials.Keys.ContainsKey("https://new-server.test/"));
        }
    }

    [Fact]
    public async Task Configure_OutputFailureAfterSave_DoesNotClaimOldConfigurationWasPreserved()
    {
        using var ctx = new CliTestContext(_ => CliTestContext.PermissionsResponse());
        ctx.Env.IsWindows = true;
        ctx.SaveProfile();
        ctx.Console.OutOverride = new ThrowOnSavedWriter();
        EnqueueConfigure(ctx.Console, key: "replacement-key");

        var exit = await ctx.App.RunAsync(new[] { "configure" });

        Assert.Equal(2, exit);
        Assert.Equal(CliTestContext.SecondAssignmentId, ctx.Profile.Load()!.AssignmentId);
        Assert.Equal("replacement-key", ctx.Credentials.Keys["https://sealforge.test/"]);
        Assert.DoesNotContain("preserved", ctx.Console.ErrorWriter.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("saved", ctx.Console.ErrorWriter.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("replacement-key", ctx.Console.ErrorWriter.ToString());
    }

    [Fact]
    public async Task Configure_DoesNotCopyEnvironmentValuesIntoProfile()
    {
        using var ctx = new CliTestContext(request =>
        {
            Assert.Equal("configured-server.test", request.Uri.Host);
            Assert.Equal("Bearer prompted-key", request.Headers["Authorization"].Single());
            return CliTestContext.PermissionsResponse();
        });
        ctx.ConfigureEnvironment(url: new Uri("https://environment-server.test/"), keyFile: ctx.CreateKeyFile("environment-key"));
        ctx.Env.IsWindows = true;
        ctx.Console.LineInputs.Enqueue("https://configured-server.test");
        ctx.Console.SecretInputs.Enqueue("prompted-key");
        ctx.Console.LineInputs.Enqueue("1");

        var exit = await ctx.App.RunAsync(new[] { "configure" });
        Assert.Equal(0, exit);
        var stored = ctx.Profile.Load()!;
        Assert.Equal("https://configured-server.test/", stored.ServerUrl);
        Assert.Equal(CliTestContext.AssignmentId, stored.AssignmentId);
        Assert.Equal("prompted-key", ctx.Credentials.Keys["https://configured-server.test/"]);
        Assert.False(ctx.Credentials.Keys.ContainsKey("https://environment-server.test/"));
        var text = File.ReadAllText(ctx.ProfilePath) + ctx.Console.OutWriter + ctx.Console.ErrorWriter;
        Assert.DoesNotContain("environment-key", text);
        Assert.DoesNotContain("prompted-key", text);
    }

    [Fact]
    public async Task Configure_RequiresWindowsSecureCredentialStore()
    {
        using var nonWindows = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"), isWindows: false);
        Assert.Equal(2, await nonWindows.App.RunAsync(new[] { "configure" }));
        Assert.Empty(nonWindows.Handler.Requests);
        Assert.False(File.Exists(nonWindows.ProfilePath));

        using var unsupported = new CliTestContext(_ => throw new Xunit.Sdk.XunitException("No HTTP"), isWindows: true);
        unsupported.Credentials.IsSupported = false;
        Assert.Equal(2, await unsupported.App.RunAsync(new[] { "configure" }));
        Assert.Empty(unsupported.Handler.Requests);
        Assert.False(File.Exists(unsupported.ProfilePath));
    }

    [Fact]
    public async Task Configure_SinglePermissionStillRequiresExplicitSelection()
    {
        using var blankSelection = new CliTestContext(_ =>
            TestHttp.Json(200, TestHttp.PermissionArray((CliTestContext.AssignmentId, "only", false, "Cert", "TT")),
                idempotencyCapability: "v1"));
        blankSelection.Env.IsWindows = true;
        blankSelection.Console.LineInputs.Enqueue("https://sealforge.test");
        blankSelection.Console.SecretInputs.Enqueue(CliTestContext.ApiKey);
        blankSelection.Console.LineInputs.Enqueue("");
        Assert.Equal(2, await blankSelection.App.RunAsync(new[] { "configure" }));
        Assert.False(File.Exists(blankSelection.ProfilePath));

        using var explicitSelection = new CliTestContext(_ =>
            TestHttp.Json(200, TestHttp.PermissionArray((CliTestContext.AssignmentId, "only", false, "Cert", "TT")),
                idempotencyCapability: "v1"));
        explicitSelection.Env.IsWindows = true;
        explicitSelection.Console.LineInputs.Enqueue("https://sealforge.test");
        explicitSelection.Console.SecretInputs.Enqueue(CliTestContext.ApiKey);
        explicitSelection.Console.LineInputs.Enqueue("1");
        Assert.Equal(0, await explicitSelection.App.RunAsync(new[] { "configure" }));
        Assert.Equal(CliTestContext.AssignmentId, explicitSelection.Profile.Load()!.AssignmentId);
    }

    private sealed class ThrowOnSavedWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) { }
        public override void Write(string? value) { }
        public override void WriteLine(string? value)
        {
            if (value is not null && value.StartsWith("Configuration saved", StringComparison.Ordinal))
                throw new IOException("console output unavailable");
        }
    }
}
