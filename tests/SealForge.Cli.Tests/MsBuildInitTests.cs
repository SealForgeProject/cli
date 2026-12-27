using System.Security.Cryptography;
using System.Text;

namespace SealForge.Cli.Tests;

public class MsBuildInitTests
{
    private static CliTestContext CreateContext()
    {
        return new CliTestContext(_ => throw new Xunit.Sdk.XunitException("msbuild must not use HTTP"));
    }

    private static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [Fact]
    public async Task Init_CreatesTemplate_PrintsSnippet_IsIdempotent_AndCheckReportsState()
    {
        using var ctx = CreateContext();
        var path = Path.Combine(ctx.TempRoot, "repo", "build", "SealForge.targets");
        var displayPath = path.Replace('\\', '/');

        Assert.Equal(2, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", path, "--check" }));
        Assert.Contains("missing", ctx.Console.OutWriter.ToString());
        Assert.False(File.Exists(path));

        ctx.Console.OutWriter.GetStringBuilder().Clear();
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", path }));
        var created = await File.ReadAllTextAsync(path);
        Assert.Contains("sealforge-msbuild: template v2 sha256=", created);
        Assert.Contains("SealForgeSign", created);
        Assert.Contains($"<Import Project=\"{displayPath}\" />", ctx.Console.OutWriter.ToString());
        Assert.Contains("DependsOnTargets=\"SealForgeSign;SealForgeVerifySignedOutput\"", ctx.Console.OutWriter.ToString());

        var firstBytes = await File.ReadAllBytesAsync(path);
        ctx.Console.OutWriter.GetStringBuilder().Clear();
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", path }));
        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(path));
        Assert.Contains("already up to date", ctx.Console.OutWriter.ToString());

        Assert.Equal(0, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", path, "--check" }));
    }

    [Fact]
    public async Task Init_HashesNormalizedText_AndSupportsEolAndEncodingOptions()
    {
        using var ctx = CreateContext();
        var crlf = Path.Combine(ctx.TempRoot, "crlf", "SealForge.targets");
        Assert.Equal(0, await ctx.App.RunAsync(
            new[] { "msbuild", "init", "--output", crlf, "--eol", "crlf", "--encoding", "utf8-bom" }));

        var bytes = await File.ReadAllBytesAsync(crlf);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("\r\n", text);

        // The stored hash covers the normalized (LF, no BOM) content, so EOL and BOM do not look like edits.
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", crlf, "--check" }));

        var lf = Path.Combine(ctx.TempRoot, "lf", "SealForge.targets");
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", lf, "--dry-run" }));
        Assert.False(File.Exists(lf));
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", lf }));
        Assert.DoesNotContain("\r\n", await File.ReadAllTextAsync(lf));

        ctx.Console.ErrorWriter.GetStringBuilder().Clear();
        Assert.Equal(2, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", lf, "--eol", "cr" }));
        Assert.Contains("--eol", ctx.Console.ErrorWriter.ToString());
        Assert.Equal(2, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", lf, "--unknown" }));
        Assert.Equal(2, await ctx.App.RunAsync(new[] { "msbuild", "bogus" }));
    }

    [Fact]
    public async Task Init_UpdatesOutdatedTemplate_AndRefusesForeignModifiedOrNewerFilesUnlessForced()
    {
        using var ctx = CreateContext();
        var dir = Path.Combine(ctx.TempRoot, "state");
        Directory.CreateDirectory(dir);

        // Outdated but intact generated file: upgraded in place.
        var outdated = Path.Combine(dir, "old.targets");
        const string oldBody = "<Project />\n";
        await File.WriteAllTextAsync(outdated, $"<!-- sealforge-msbuild: template v0 sha256={Sha256Hex(oldBody)} -->\n{oldBody}");
        ctx.Console.OutWriter.GetStringBuilder().Clear();
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", outdated }));
        Assert.Contains("Updated", ctx.Console.OutWriter.ToString());
        Assert.Contains("template v2", await File.ReadAllTextAsync(outdated));

        // Foreign file: refused, and --force keeps a .bak copy.
        var foreign = Path.Combine(dir, "foreign.targets");
        await File.WriteAllTextAsync(foreign, "<Project><!-- hand written --></Project>\n");
        ctx.Console.ErrorWriter.GetStringBuilder().Clear();
        Assert.Equal(6, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", foreign }));
        Assert.Contains("not a SealForge generated targets file", ctx.Console.ErrorWriter.ToString());
        Assert.Equal("<Project><!-- hand written --></Project>\n", await File.ReadAllTextAsync(foreign));
        Assert.Equal(6, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", foreign, "--check" }));
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", foreign, "--force" }));
        Assert.Equal("<Project><!-- hand written --></Project>\n", await File.ReadAllTextAsync(foreign + ".bak"));
        Assert.Contains("sealforge-msbuild: template v2", await File.ReadAllTextAsync(foreign));

        // Modified content (hash mismatch): refused without --force.
        var modified = Path.Combine(dir, "modified.targets");
        Assert.Equal(0, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", modified }));
        await File.AppendAllTextAsync(modified, "<!-- custom -->\n");
        var modifiedBytes = await File.ReadAllBytesAsync(modified);
        ctx.Console.ErrorWriter.GetStringBuilder().Clear();
        Assert.Equal(6, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", modified }));
        Assert.Contains("modified", ctx.Console.ErrorWriter.ToString());
        Assert.Equal(modifiedBytes, await File.ReadAllBytesAsync(modified));

        // A file generated by a newer CLI template is not downgraded without --force.
        var newer = Path.Combine(dir, "newer.targets");
        const string newerBody = "<Project />\n";
        await File.WriteAllTextAsync(newer, $"<!-- sealforge-msbuild: template v3 sha256={Sha256Hex(newerBody)} -->\n{newerBody}");
        Assert.Equal(6, await ctx.App.RunAsync(new[] { "msbuild", "init", "--output", newer }));
        Assert.Contains("template v3", await File.ReadAllTextAsync(newer));
    }
}
