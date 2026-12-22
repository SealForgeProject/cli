using System.Text;
using System.Text.Json;
using SealForge.Client;

namespace SealForge.Cli;

public sealed record StoredProfile(string ServerUrl, Guid AssignmentId);

public interface IProfileStore
{
    StoredProfile? Load();
    void Save(StoredProfile profile);
}

public sealed class JsonProfileStore : IProfileStore
{
    private readonly string _path;

    public JsonProfileStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Profile path is required.", nameof(path));
        _path = path;
    }

    public string Path => _path;

    public static string DefaultPath(ICliEnvironment environment)
    {
        var localAppData = environment.LocalApplicationDataPath;
        if (string.IsNullOrWhiteSpace(localAppData))
            throw new CliConfigurationException("The Windows LocalApplicationData directory is not available.");
        return System.IO.Path.Combine(localAppData, "SealForge", "config.json");
    }

    public StoredProfile? Load()
    {
        if (!File.Exists(_path))
            return null;
        try
        {
            var bytes = File.ReadAllBytes(_path);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new ProfileFormatException("Profile is not a JSON object.");
            if (!doc.RootElement.TryGetProperty("serverUrl", out var urlElement) || urlElement.ValueKind != JsonValueKind.String)
                throw new ProfileFormatException("Profile is missing serverUrl.");
            if (!doc.RootElement.TryGetProperty("assignmentId", out var idElement) || idElement.ValueKind != JsonValueKind.String)
                throw new ProfileFormatException("Profile is missing assignmentId.");

            var rawUrl = urlElement.GetString() ?? string.Empty;
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsedUrl))
                throw new ProfileFormatException("Profile serverUrl is invalid.");
            var normalized = ServerEndpoint.Normalize(parsedUrl);
            if (!Guid.TryParse(idElement.GetString(), out var assignmentId) || assignmentId == Guid.Empty)
                throw new ProfileFormatException("Profile assignmentId is invalid.");

            return new StoredProfile(normalized.AbsoluteUri, assignmentId);
        }
        catch (ProfileFormatException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw new ProfileFormatException("Profile could not be read.", ex);
        }
    }

    public void Save(StoredProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!Uri.TryCreate(profile.ServerUrl, UriKind.Absolute, out var parsedUrl))
            throw new ArgumentException("Profile serverUrl is invalid.", nameof(profile));
        var normalized = ServerEndpoint.Normalize(parsedUrl);
        if (profile.AssignmentId == Guid.Empty)
            throw new ArgumentException("Profile assignmentId is invalid.", nameof(profile));

        var directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["serverUrl"] = normalized.AbsoluteUri,
            ["assignmentId"] = profile.AssignmentId.ToString("D")
        }, new JsonSerializerOptions { WriteIndented = true });

        var tempPath = System.IO.Path.Combine(
            directory ?? ".",
            $".{System.IO.Path.GetFileName(_path)}.sealforge-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliConfigurationException("Profile could not be saved; existing settings were preserved.", ex);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Best effort cleanup of our own temporary file.
            }
        }
    }
}
