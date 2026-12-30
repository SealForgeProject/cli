using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SealForge.Client;

namespace SealForge.Cli;

public sealed class CliApplication
{
    private readonly CliServices _services;
    private string? _activeSignCorrelationId;

    public CliApplication(CliServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        args ??= Array.Empty<string>();
        var isSign = args.Length > 0 && string.Equals(args[0], "sign", StringComparison.Ordinal);
        var isConfigure = args.Length > 0 && string.Equals(args[0], "configure", StringComparison.Ordinal);
        _activeSignCorrelationId = null;
        try
        {
            return await RunCoreAsync(args, cancellationToken).ConfigureAwait(false);
        }
        catch (CliUsageException ex)
        {
            WriteFailure(ex.Message, isSign, isConfigure);
            return 2;
        }
        catch (CliConfigurationException ex)
        {
            WriteFailure(ex.Message, isSign, isConfigure, ex.ExistingConfigurationPreserved);
            return 2;
        }
        catch (CliLocalFileException ex)
        {
            WriteFailure(ex.Message, isSign, isConfigure);
            return 6;
        }
        catch (CliUserCancelledException ex)
        {
            WriteFailure(ex.Message, isSign, isConfigure);
            return 130;
        }
        catch (SealForgeException ex)
        {
            WriteFailure(ex.Message, isSign, isConfigure);
            return MapExitCode(ex.Kind);
        }
        catch (OperationCanceledException)
        {
            WriteFailure(isConfigure ? "Configuration was cancelled by the user." : "Signing was cancelled by the user.", isSign, isConfigure);
            return 130;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WriteFailure("A local file operation failed; the original file was not changed.", isSign, isConfigure);
            return 6;
        }
        catch (Exception)
        {
            WriteFailure("An unexpected error occurred.", isSign, isConfigure);
            return 6;
        }
        finally
        {
            _activeSignCorrelationId = null;
        }
    }

    private async Task<int> RunCoreAsync(string[] args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (args.Length == 0)
            throw new CliUsageException("No command specified. Run 'sealforge --help' for usage.");

        var command = args[0];
        if (command is "--help" or "-h" or "help")
        {
            WriteHelp();
            return 0;
        }
        if (command == "--version")
        {
            if (args.Length != 1)
                throw new CliUsageException("--version does not take additional arguments.");
            _services.Console.Out.WriteLine(VersionText());
            return 0;
        }
        if (command == "configure")
        {
            if (args.Length == 2 && args[1] is "--help" or "-h")
            {
                WriteHelp();
                return 0;
            }
            return await RunConfigureAsync(args, cancellationToken).ConfigureAwait(false);
        }
        if (command == "sign")
        {
            if (args.Length == 2 && args[1] is "--help" or "-h")
            {
                WriteHelp();
                return 0;
            }
            return await RunSignAsync(args, cancellationToken).ConfigureAwait(false);
        }
        if (command == "msbuild")
        {
            if (args.Length == 2 && args[1] is "--help" or "-h")
            {
                _services.Console.Out.WriteLine(MsBuildInitCommand.HelpText);
                return 0;
            }
            if (args.Length < 2)
                throw new CliUsageException("msbuild requires the 'init' subcommand. Run 'sealforge msbuild --help' for usage.");
            if (args[1] != "init")
                throw new CliUsageException($"Unknown msbuild subcommand '{args[1]}'. Run 'sealforge msbuild --help' for usage.");
            return MsBuildInitCommand.Run(args[2..], _services.Console);
        }
        throw new CliUsageException($"Unknown command or option '{command}'. Run 'sealforge --help' for usage.");
    }

    private static int MapExitCode(SealForgeFailureKind kind) => kind switch
    {
        SealForgeFailureKind.InvalidRequest => 2,
        SealForgeFailureKind.Authentication or SealForgeFailureKind.Permission => 3,
        SealForgeFailureKind.Api or SealForgeFailureKind.Transport or SealForgeFailureKind.AmbiguousSubmission => 4,
        SealForgeFailureKind.JobFailed or SealForgeFailureKind.JobRejected or SealForgeFailureKind.JobCancelled or SealForgeFailureKind.JobExpired => 5,
        SealForgeFailureKind.Integrity or SealForgeFailureKind.MissingOutputDigest or SealForgeFailureKind.IncompleteDownload or SealForgeFailureKind.SourceChanged => 6,
        SealForgeFailureKind.Timeout => 7,
        SealForgeFailureKind.UserCancelled => 130,
        _ => 4
    };

    private void WriteFailure(string message, bool isSign, bool isConfigure, bool appendConfigurationPreserved = true)
    {
        var summary = (message ?? string.Empty).ReplaceLineEndings(" ").Trim();
        if (isSign)
        {
            var correlation = ConsoleCorrelationSegment(_activeSignCorrelationId);
            if (correlation.Length > 0 && !summary.Contains(correlation, StringComparison.OrdinalIgnoreCase))
                summary += $" ({correlation}).";
            if (!summary.Contains("original file", StringComparison.OrdinalIgnoreCase))
                summary += " The original file was not changed.";
        }
        if (isConfigure && appendConfigurationPreserved && !summary.Contains("preserved", StringComparison.OrdinalIgnoreCase))
            summary += " Existing configuration was preserved.";
        if (summary.Length == 0) summary = "Command failed.";
        _services.Console.Error.WriteLine("Error: " + summary);
    }

    private string VersionText()
    {
        var assembly = typeof(CliApplication).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = informational?.Split('+')[0];
        if (string.IsNullOrWhiteSpace(version))
        {
            var v = assembly.GetName().Version;
            version = v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";
        }
        return $"sealforge {version}";
    }

    private void WriteHelp()
    {
        _services.Console.Out.WriteLine(
"""
SealForge CLI

Usage:
  sealforge configure
  sealforge sign <artifact> --in-place [options]
  sealforge sign <artifact> --output <path> [options]
  sealforge msbuild init [options]
  sealforge --help
  sealforge --version

Commands:
  configure   Store an HTTPS server URL and an explicitly selected signing permission
              in the Windows user profile. The API key is kept in Windows Credential
              Manager, never in config.json.
  sign        Verify the selected signing permission, upload one artifact, wait for
              its job, download the signed output, verify outputSha256, and write it
              to the chosen destination. Use --in-place to replace the input file or
              --output to write a separate file. Supports .exe, .dll, .msi, .nupkg,
              and .vsto.zip VSTO/ClickOnce bundles.
  msbuild     Write or refresh the MSBuild targets file for a consumer repository.
              Run 'sealforge msbuild --help' for options.

Sign options:
  --in-place                    Replace the input file with the verified signed
                                output. Use exactly one of --in-place or --output.
  --output <path>               Write the verified signed output to a separate path
                                and leave the input file unchanged. Use exactly one
                                of --in-place or --output. An existing output file
                                is replaced only after verification.
  --timeout <hh:mm:ss>          Total timeout from before permission listing through
                                upload, polling, download, and local verification.
                                Default 00:15:00. Must be a positive duration.
  --correlation-id <value>      Optional clientCorrelationId, at most 255 characters.
                                Echoed in the job-accepted, success, and error lines.
  --inner-extensions <list>     For .nupkg only: comma-separated .exe/.dll extensions
                                to sign inside the package. Values are normalized,
                                deduplicated, and sent as separate innerExtensions
                                fields. Cannot be combined with --inner-entry.
  --inner-entry <zip-path>      For .nupkg only: exact, case-sensitive ZIP entry path
                                with forward slashes, at most 512 characters. Repeat
                                the option for multiple entries (the CLI accepts up to 256 locally).

Examples:
  sealforge sign "MyApp.exe" --in-place
  sealforge sign "MyApp.exe" --output "signed/MyApp.exe" --correlation-id build-42
  sealforge sign "MySetup.msi" --in-place --timeout 00:15:00 --correlation-id build-42
  sealforge sign "AddIn.vsto.zip" --in-place
  sealforge sign "Package.nupkg" --in-place
  sealforge sign "Package.nupkg" --in-place --inner-extensions .dll,.exe
  sealforge sign "Package.nupkg" --in-place --inner-entry "lib/net10.0/A.dll" --inner-entry "tools/B.exe"

Configuration:
  Environment variables are checked first and are required together:
    SEALFORGE_URL             HTTPS server root, for example https://sealforge.example.com
    SEALFORGE_ASSIGNMENT_ID   Non-zero UUID of the assigned signing permission
    SEALFORGE_API_KEY_FILE    Readable file containing only the Bearer API key
  If any of these three names is defined (even empty), only environment configuration
  is used and the profile is not read. If none is defined on Windows, the profile from
  'sealforge configure' is used. There is no automatic fallback between sources.

Verification:
  The client requires outputSha256 in the ReadyForDownload status response and verifies
  the downloaded bytes before writing the destination. A server that does not
  provide outputSha256 is rejected with the known jobId and without opening a new job.
  Idempotency support (SealForge-Job-Idempotency: v1) is detected independently; without
  it an ambiguous submission is never retried automatically.
  For a .vsto.zip bundle, the selected permission's certificate must be RSA; the
  server rejects non-RSA permissions with HTTP 400 before creating a job.
  The bundle is uploaded unchanged; the server signs and verifies the manifests, and
  the CLI verifies the returned outputSha256 like any other artifact.
""");
    }

    private async Task<int> RunConfigureAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length != 1)
            throw new CliUsageException("configure does not take arguments. Run 'sealforge configure'.");
        cancellationToken.ThrowIfCancellationRequested();

        if (!_services.Environment.IsWindows || !_services.CredentialStore.IsSupported)
        {
            throw new CliConfigurationException(
                "configure requires Windows secure credential storage. On non-Windows hosts use SEALFORGE_URL, SEALFORGE_ASSIGNMENT_ID, and SEALFORGE_API_KEY_FILE.");
        }

        var rawUrl = _services.Console.ReadLine("SealForge server URL (https://host): ");
        if (rawUrl is null)
            throw new CliUserCancelledException("Configuration was cancelled by the user; existing configuration was preserved.");
        rawUrl = rawUrl.Trim();
        if (rawUrl.Length == 0 || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsedUrl))
            throw new CliConfigurationException("A valid absolute HTTPS server URL is required; existing configuration was preserved.");
        Uri baseUri;
        try
        {
            baseUri = ServerEndpoint.Normalize(parsedUrl);
        }
        catch (ArgumentException)
        {
            throw new CliConfigurationException("The server URL must be an absolute HTTPS root without credentials, query, or fragment; existing configuration was preserved.");
        }

        var apiKey = _services.Console.ReadSecret("API key: ");
        if (apiKey is null)
            throw new CliUserCancelledException("Configuration was cancelled by the user; existing configuration was preserved.");
        SealForgeConnection connection;
        try
        {
            connection = new SealForgeConnection(baseUri, apiKey);
        }
        catch (ArgumentException)
        {
            throw new CliConfigurationException("The API key is invalid; existing configuration was preserved.");
        }

        var client = new SealForgeClient(_services.HttpClient, _services.TimeProvider, _services.ClientOptions);
        var permissions = await client.GetSigningPermissionsAsync(connection, timeout: _services.ClientOptions.DefaultTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (permissions.Permissions.Count == 0)
            throw new CliConfigurationException("The API key returned no signing permissions; existing configuration was preserved.");

        _services.Console.Out.WriteLine("Available signing permissions:");
        for (var i = 0; i < permissions.Permissions.Count; i++)
        {
            var p = permissions.Permissions[i];
            var name = string.IsNullOrWhiteSpace(p.Name) ? "(unnamed permission)" : p.Name;
            var label = string.IsNullOrWhiteSpace(p.CertificateLabel) ? "(no certificate label)" : p.CertificateLabel;
            var thumbprint = string.IsNullOrWhiteSpace(p.CertificateThumbprint) ? "(no thumbprint)" : p.CertificateThumbprint;
            _services.Console.Out.WriteLine(
                $"  {i + 1}. {name} | Certificate: {label} | Thumbprint: {thumbprint} | Admin approval required: {(p.RequiresAdminApproval ? "yes" : "no")} | Assignment: {p.AssignmentId:D}");
        }

        var rawChoice = _services.Console.ReadLine($"Select permission [1-{permissions.Permissions.Count}]: ");
        if (rawChoice is null)
            throw new CliUserCancelledException("Configuration was cancelled by the user; existing configuration was preserved.");
        if (!int.TryParse(rawChoice.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var choice)
            || choice < 1 || choice > permissions.Permissions.Count)
        {
            throw new CliConfigurationException("A valid permission number must be selected; existing configuration was preserved.");
        }
        var selected = permissions.Permissions[choice - 1];
        var profile = new StoredProfile(connection.BaseUri.AbsoluteUri, selected.AssignmentId);

        string? previousKey;
        try
        {
            previousKey = _services.CredentialStore.Read(connection.BaseUri);
        }
        catch (CliConfigurationException)
        {
            throw new CliConfigurationException("Windows Credential Manager could not be read; existing configuration was preserved.");
        }

        _services.CredentialStore.Write(connection.BaseUri, connection.ApiKey);
        try
        {
            _services.ProfileStore.Save(profile);
        }
        catch (Exception saveException)
        {
            var rollbackSucceeded = false;
            try
            {
                if (previousKey is not null)
                    _services.CredentialStore.Write(connection.BaseUri, previousKey);
                else
                    _services.CredentialStore.Delete(connection.BaseUri);
                rollbackSucceeded = true;
            }
            catch
            {
                rollbackSucceeded = false;
            }

            if (!rollbackSucceeded)
            {
                throw new CliConfigurationException(
                    "The profile could not be saved and the previous credential could not be restored. Verify the stored configuration before retrying.",
                    saveException,
                    existingConfigurationPreserved: false);
            }
            throw new CliConfigurationException("The profile could not be saved; existing configuration was preserved.", saveException);
        }

        var selectedName = string.IsNullOrWhiteSpace(selected.Name) ? selected.AssignmentId.ToString("D") : selected.Name;
        try
        {
            _services.Console.Out.WriteLine($"Configuration saved for {connection.BaseUri.AbsoluteUri} ({selectedName}, assignment {selected.AssignmentId:D}).");
        }
        catch (Exception ex)
        {
            throw new CliConfigurationException(
                "Configuration was saved, but writing the confirmation failed.",
                ex,
                existingConfigurationPreserved: false);
        }
        return 0;
    }

    private async Task<int> RunSignAsync(string[] args, CancellationToken cancellationToken)
    {
        var options = ParseSignArguments(args.Skip(1).ToArray());
        _activeSignCorrelationId = options.CorrelationId;
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = ValidateInputFile(options);
        var inPlace = options.OutputPath is null;
        var targetPath = inPlace ? fullPath : ValidateOutputPath(fullPath, options.OutputPath!);
        var unchangedTargetMessage = inPlace
            ? "the original file was not changed"
            : "the output file was not written";

        var configuration = ConfigurationResolver.Resolve(_services);

        TargetOperationLock? operationLock = null;
        FileStream? guardStream = null;
        string? tempPath = null;
        var committed = false;
        try
        {
            try
            {
                operationLock = TargetOperationLock.Acquire(targetPath);
            }
            catch (TargetLockBusyException ex)
            {
                throw new CliLocalFileException(
                    $"Another signing operation is already using this {(inPlace ? "file" : "output file")}; {unchangedTargetMessage}.", ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CliLocalFileException($"The signing lock could not be acquired; {unchangedTargetMessage}.", ex);
            }

            try
            {
                guardStream = new FileStream(
                    fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    bufferSize: 1, FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CliLocalFileException(
                    $"The input file could not be locked for signing; {unchangedTargetMessage}.", ex);
            }
            if (guardStream.Length == 0)
                throw new CliUsageException("Input file is empty.");

            var client = new SealForgeClient(_services.HttpClient, _services.TimeProvider, _services.ClientOptions);
            var request = new SignRequest
            {
                Connection = configuration.Connection,
                AssignmentId = configuration.AssignmentId,
                FileName = Path.GetFileName(fullPath),
                OpenArtifactStream = _ => ValueTask.FromResult<Stream>(OpenSourceStream(fullPath)),
                OpenDownloadStream = OpenDownloadStreamAsync,
                ClientCorrelationId = options.CorrelationId,
                InnerSelection = options.InnerSelection,
                Timeout = options.Timeout,
                OnVerifiedAsync = async (result, token) =>
                {
                    var current = await HashFileAsync(fullPath, token, unchangedTargetMessage).ConfigureAwait(false);
                    if (current.Length != result.InputLength
                        || !string.Equals(current.Sha256, result.InputSha256, StringComparison.Ordinal))
                    {
                        throw new CliLocalFileException($"The input file changed while signing; {unchangedTargetMessage}.");
                    }
                    if (tempPath is null || !File.Exists(tempPath) || new FileInfo(tempPath).Length != result.OutputLength)
                        throw new CliLocalFileException(
                            $"The verified temporary download file is missing or incomplete; {unchangedTargetMessage}.");
                    token.ThrowIfCancellationRequested();
                    // Windows MoveFileEx cannot replace a file that still has an open handle; release
                    // the read guard after the final checks and immediately before the atomic move.
                    guardStream?.Dispose();
                    guardStream = null;
                    try
                    {
                        File.Move(tempPath, targetPath, overwrite: true);
                        committed = true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        var detail = inPlace
                            ? "The verified signed output could not atomically replace the original file; the original file was not changed."
                            : "The verified signed output could not be atomically written to the output path; the output file was not written.";
                        throw new CliLocalFileException(detail, ex);
                    }
                }
            };

            var result = await client.SignAsync(
                request,
                signEvent => WriteSignEvent(signEvent, options.CorrelationId),
                cancellationToken).ConfigureAwait(false);

            try
            {
                var correlation = ConsoleCorrelationSegment(options.CorrelationId);
                var correlationSuffix = correlation.Length == 0 ? string.Empty : $", {correlation}";
                _services.Console.Out.WriteLine($"Signed \"{targetPath}\" (job {result.JobId:D}{correlationSuffix}).");
            }
            catch (Exception ex)
            {
                var detail = inPlace
                    ? "The signed output replaced the original file, but writing the success message failed."
                    : "The signed output was written to the output path, but writing the success message failed; the original file was not changed.";
                throw new CliLocalFileException(detail, ex);
            }
            return 0;

            async ValueTask<Stream> OpenDownloadStreamAsync(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var directory = Path.GetDirectoryName(targetPath) ?? ".";
                var fileName = Path.GetFileName(targetPath);
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    var candidate = Path.Combine(directory, $".{fileName}.sealforge-{Guid.NewGuid():N}.tmp");
                    try
                    {
                        var stream = new FileStream(
                            candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                            bufferSize: 81920, FileOptions.Asynchronous);
                        tempPath = candidate;
                        return stream;
                    }
                    catch (IOException) when (File.Exists(candidate) && attempt < 4)
                    {
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new CliLocalFileException(
                            $"A temporary download file could not be created in the target directory; {unchangedTargetMessage}.", ex);
                    }
                }
                throw new CliLocalFileException(
                    $"A unique temporary download file could not be created; {unchangedTargetMessage}.");
            }
        }
        finally
        {
            guardStream?.Dispose();
            operationLock?.Dispose();
            if (!committed && tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // Best effort cleanup of our own temporary file only.
                }
            }
        }
    }

    private static Stream OpenSourceStream(string fullPath)
    {
        return new FileStream(
            fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static async Task<(string Sha256, long Length)> HashFileAsync(
        string fullPath, CancellationToken token, string unchangedTargetMessage)
    {
        try
        {
            await using var stream = new FileStream(
                fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long length = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
                length += read;
            }
            return (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), length);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliLocalFileException(
                $"The input file changed or became unreadable while signing; {unchangedTargetMessage}.", ex);
        }
    }

    private void WriteSignEvent(SignEvent signEvent, string? correlationId)
    {
        switch (signEvent)
        {
            case JobAcceptedEvent accepted:
                var correlation = ConsoleCorrelationSegment(correlationId);
                var correlationPrefix = correlation.Length == 0 ? string.Empty : $" ({correlation})";
                _services.Console.Out.WriteLine(
                    $"Job {accepted.JobId:D}{correlationPrefix}: {accepted.Status}{(accepted.Replayed ? " (idempotent replay)" : string.Empty)}{StatusHint(accepted.Status)}");
                break;
            case JobStatusEvent status:
                _services.Console.Out.WriteLine($"Job {status.JobId:D}: {status.Status}{StatusHint(status.Status)}");
                break;
        }
    }

    private static string ConsoleCorrelationSegment(string? correlationId)
    {
        if (string.IsNullOrEmpty(correlationId))
            return string.Empty;
        var builder = new StringBuilder(correlationId.Length);
        foreach (var ch in correlationId)
            builder.Append(char.IsControl(ch) ? ' ' : ch);
        return "correlation: " + builder;
    }

    private static string StatusHint(string status) => status switch
    {
        "PendingApproval" => " - waiting for administrator approval",
        "AwaitingPin" => " - administrator intervention required (PIN)",
        "BlockedByTokenState" => " - administrator intervention required; waiting on the same job",
        "ReadyForDownload" => " - download ready",
        _ => string.Empty
    };

    private static SignOptions ParseSignArguments(string[] args)
    {
        if (args.Length == 0)
            throw new CliUsageException("sign requires an input file and --in-place or --output.");

        var inPlace = false;
        string? outputPath = null;
        var outputSeen = false;
        var timeout = TimeSpan.FromMinutes(15);
        string? correlationId = null;
        var correlationSeen = false;
        var extensionValues = new List<string>();
        var entryValues = new List<string>();
        var positionals = new List<string>();
        var endOfOptions = false;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (endOfOptions)
            {
                positionals.Add(token);
                continue;
            }
            if (token == "--")
            {
                endOfOptions = true;
                continue;
            }
            if (!token.StartsWith('-') || token == "-")
            {
                positionals.Add(token);
                continue;
            }

            string name;
            string? inlineValue = null;
            var equals = token.IndexOf('=');
            if (equals >= 0)
            {
                name = token[..equals];
                inlineValue = token[(equals + 1)..];
            }
            else
            {
                name = token;
            }

            switch (name)
            {
                case "--in-place":
                    if (inlineValue is not null)
                        throw new CliUsageException("--in-place does not take a value.");
                    inPlace = true;
                    break;
                case "--output":
                    if (outputSeen)
                        throw new CliUsageException("--output may be specified only once.");
                    outputSeen = true;
                    outputPath = inlineValue ?? NextValue(args, ref i, "--output");
                    if (string.IsNullOrWhiteSpace(outputPath))
                        throw new CliUsageException("--output requires a non-empty path.");
                    break;
                case "--timeout":
                    var timeoutValue = inlineValue ?? NextValue(args, ref i, "--timeout");
                    if (!TimeSpan.TryParse(timeoutValue, CultureInfo.InvariantCulture, out timeout) || timeout <= TimeSpan.Zero)
                        throw new CliUsageException("--timeout must be a positive duration such as 00:15:00.");
                    if (timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
                        throw new CliUsageException("--timeout is too large.");
                    break;
                case "--correlation-id":
                    if (correlationSeen)
                        throw new CliUsageException("--correlation-id may be specified only once.");
                    correlationSeen = true;
                    correlationId = inlineValue ?? NextValue(args, ref i, "--correlation-id");
                    if (correlationId.Length > 255)
                        throw new CliUsageException("--correlation-id must not exceed 255 characters.");
                    break;
                case "--inner-extensions":
                    extensionValues.Add(inlineValue ?? NextValue(args, ref i, "--inner-extensions"));
                    break;
                case "--inner-entry":
                    entryValues.Add(inlineValue ?? NextValue(args, ref i, "--inner-entry"));
                    break;
                default:
                    throw new CliUsageException($"Unknown sign option '{name}'. Run 'sealforge --help' for usage.");
            }
        }

        if (positionals.Count != 1)
            throw new CliUsageException("A single input file path is required.");
        if (inPlace && outputPath is not null)
            throw new CliUsageException("Use either --in-place or --output, not both.");
        if (!inPlace && outputPath is null)
            throw new CliUsageException("The --in-place or --output option is required; the input file was not sent.");

        NupkgSelection selection;
        if (extensionValues.Count > 0 && entryValues.Count > 0)
            throw new CliUsageException("Use either --inner-extensions or --inner-entry, not both.");
        try
        {
            selection = extensionValues.Count > 0
                ? NupkgSelection.FromExtensions(extensionValues)
                : entryValues.Count > 0
                    ? NupkgSelection.FromEntries(entryValues)
                    : NupkgSelection.PackageOnly;
        }
        catch (ArgumentException ex)
        {
            throw new CliUsageException(ex.Message);
        }

        return new SignOptions(positionals[0], outputPath, timeout, correlationId, selection);
    }

    private static string NextValue(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
            throw new CliUsageException($"{optionName} requires a value.");
        return args[++index];
    }

    private static string ValidateOutputPath(string inputFullPath, string outputPath)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(outputPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new CliUsageException("The output path is invalid.");
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(fullPath, inputFullPath, comparison))
            throw new CliUsageException("The output path must be different from the input path; use --in-place to replace the input.");
        if (Directory.Exists(fullPath))
            throw new CliUsageException("The output path is a directory, not a file.");
        if (string.IsNullOrEmpty(Path.GetFileName(fullPath)))
            throw new CliUsageException("The output path must name a file.");
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            throw new CliUsageException("The output directory does not exist.");
        return fullPath;
    }

    private static string ValidateInputFile(SignOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.InputPath))
            throw new CliUsageException("A non-empty input file path is required.");
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(options.InputPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new CliUsageException("The input file path is invalid.");
        }
        if (Directory.Exists(fullPath))
            throw new CliUsageException("The input path is a directory, not a file.");
        if (!File.Exists(fullPath))
            throw new CliUsageException("The input file was not found.");
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new CliUsageException("The input file could not be inspected.");
        }
        if (info.Length == 0)
            throw new CliUsageException("The input file is empty.");
        if (!ServerEndpoint.IsSupportedArtifactExtension(Path.GetFileName(fullPath)))
            throw new CliUsageException("Unsupported artifact extension; supported extensions are .exe, .dll, .msi, .nupkg, and .vsto.zip.");
        if (!options.InnerSelection.IsPackageOnly
            && !Path.GetExtension(fullPath).Equals(".nupkg", StringComparison.OrdinalIgnoreCase))
        {
            throw new CliUsageException("Inner-signing options are only valid for .nupkg artifacts.");
        }
        try
        {
            using var probe = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliLocalFileException("The input file is not readable; the original file was not changed.", ex);
        }
        return fullPath;
    }

    private sealed record SignOptions(
        string InputPath,
        string? OutputPath,
        TimeSpan Timeout,
        string? CorrelationId,
        NupkgSelection InnerSelection);
}
