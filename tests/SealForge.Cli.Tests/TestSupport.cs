using SealForge.Client;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SealForge.Cli.Tests;

public sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly SortedDictionary<(long Ticks, long Seq), ManualTimer> _timers = new();
    private DateTimeOffset _now;
    private long _seq;

    public ManualTimeProvider(DateTimeOffset? start = null)
    {
        _now = start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delta));
        DateTimeOffset target;
        lock (_gate) target = _now + delta;

        while (true)
        {
            ManualTimer? timer = null;
            lock (_gate)
            {
                var first = _timers.FirstOrDefault();
                if (first.Value is null)
                {
                    _now = target;
                    return;
                }
                if (first.Key.Ticks > target.UtcTicks)
                {
                    _now = target;
                    return;
                }
                _timers.Remove(first.Key);
                _now = new DateTimeOffset(first.Key.Ticks, TimeSpan.Zero);
                timer = first.Value;
            }
            timer.Fire();
        }
    }

    public async Task AdvanceAsync(TimeSpan delta, Func<bool>? until = null)
    {
        Advance(delta);
        for (var i = 0; i < 100; i++)
        {
            await Task.Yield();
            if (until is null || until()) return;
        }
    }

    private void Add(ManualTimer timer, DateTimeOffset due, long seq)
    {
        lock (_gate) _timers[(due.UtcTicks, seq)] = timer;
    }

    private void Remove(ManualTimer timer)
    {
        lock (_gate)
        {
            if (timer.Key is { } key)
            {
                _timers.Remove(key);
                timer.Key = null;
            }
        }
    }

    private long NextSeq()
    {
        lock (_gate) return ++_seq;
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private bool _disposed;
        private TimeSpan _period;
        private DateTimeOffset _due;

        public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        public (long Ticks, long Seq)? Key { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._gate)
            {
                if (_disposed) return false;
                if (Key is { } oldKey) _owner._timers.Remove(oldKey);
                Key = null;
                _period = period;
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                if (dueTime < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(dueTime));
                _due = _owner._now + dueTime;
                var seq = ++_owner._seq;
                var key = (_due.UtcTicks, seq);
                Key = key;
                _owner._timers[key] = this;
                return true;
            }
        }

        public void Fire()
        {
            TimerCallback callback;
            object? state;
            lock (_owner._gate)
            {
                if (_disposed) return;
                callback = _callback;
                state = _state;
                if (_period != Timeout.InfiniteTimeSpan && _period > TimeSpan.Zero)
                {
                    _due += _period;
                    var seq = ++_owner._seq;
                    var key = (_due.UtcTicks, seq);
                    Key = key;
                    _owner._timers[key] = this;
                }
                else
                {
                    Key = null;
                }
            }
            callback(state);
        }

        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (Key is { } key)
                {
                    _owner._timers.Remove(key);
                    Key = null;
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

public sealed record RecordedRequest(
    HttpMethod Method,
    Uri Uri,
    IReadOnlyDictionary<string, string[]> Headers,
    byte[]? Body,
    string? ContentType);

public sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> _responder;
    private int _requestCount;

    public ScriptedHandler(Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder;
    }

    public ScriptedHandler(Func<RecordedRequest, HttpResponseMessage> responder)
        : this((request, _) => Task.FromResult(responder(request)))
    {
    }

    public List<RecordedRequest> Requests { get; } = new();
    public int RequestCount => Volatile.Read(ref _requestCount);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[]? body = null;
        if (request.Content is not null)
            body = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
            headers[header.Key] = header.Value.ToArray();
        var recorded = new RecordedRequest(
            request.Method,
            request.RequestUri!,
            headers,
            body,
            request.Content?.Headers.ContentType?.ToString());
        lock (Requests) Requests.Add(recorded);
        Interlocked.Increment(ref _requestCount);
        return await _responder(recorded, cancellationToken).ConfigureAwait(false);
    }
}

public static class TestHttp
{
    public static HttpResponseMessage Json(
        int status,
        string json,
        string? location = null,
        string? replay = null,
        string? retryAfter = null,
        string? idempotencyCapability = null,
        string? contentType = "application/json")
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(json, Encoding.UTF8, contentType ?? "application/json")
        };
        if (location is not null) response.Headers.TryAddWithoutValidation("Location", location);
        if (replay is not null) response.Headers.TryAddWithoutValidation("Idempotency-Replayed", replay);
        if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        if (idempotencyCapability is not null) response.Headers.TryAddWithoutValidation("SealForge-Job-Idempotency", idempotencyCapability);
        return response;
    }

    public static HttpResponseMessage Binary(
        int status,
        byte[] bytes,
        string? contentType = "application/octet-stream",
        long? contentLength = null,
        string? retryAfter = null)
    {
        var content = new ByteArrayContent(bytes);
        if (contentType is not null) content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        if (contentLength is not null) content.Headers.ContentLength = contentLength;
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return response;
    }

    public static string PermissionsJson(Guid assignmentId, string jsonArray = "", bool includeField = true)
    {
        var list = JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(jsonArray) ?? new();
        return JsonSerializer.Serialize(list);
    }

    public static string PermissionArray(params (Guid Id, string Name, bool RequiresApproval, string Label, string Thumbprint)[] permissions)
    {
        var list = permissions.Select(p => new
        {
            assignmentId = p.Id.ToString("D"),
            name = p.Name,
            requiresAdminApproval = p.RequiresApproval,
            certificateLabel = p.Label,
            certificateThumbprint = p.Thumbprint
        });
        return JsonSerializer.Serialize(list);
    }

    public static string StatusJson(
        Guid jobId,
        string status,
        string? errorCode = null,
        string? failureReason = null,
        string? outputSha256 = null)
    {
        var dict = new Dictionary<string, object?>
        {
            ["jobId"] = jobId.ToString("D"),
            ["status"] = status,
            ["fileName"] = "MyApp.exe",
            ["artifactType"] = "Exe",
            ["createdAt"] = "2026-01-01T00:00:00Z"
        };
        if (errorCode is not null) dict["errorCode"] = errorCode;
        if (failureReason is not null) dict["failureReason"] = failureReason;
        if (outputSha256 is not null) dict["outputSha256"] = outputSha256;
        return JsonSerializer.Serialize(dict);
    }

    public static byte[] Sha(byte[] data) => System.Security.Cryptography.SHA256.HashData(data);
    public static string ShaHex(byte[] data) => Convert.ToHexString(Sha(data)).ToLowerInvariant();
}

public sealed class CapturingProgress
{
    public List<SignEvent> Events { get; } = new();
}

public sealed record MultipartPart(string Name, string? FileName, string ContentType, byte[] Data);

public sealed class ParsedMultipart
{
    public List<MultipartPart> Parts { get; } = new();
    public IEnumerable<MultipartPart> Named(string name) => Parts.Where(p => p.Name == name);
    public MultipartPart SingleField(string name) => Parts.Single(p => p.Name == name);
    public string[] FieldValues(string name) => Named(name).Select(p => Encoding.UTF8.GetString(p.Data)).ToArray();
}

public static class MultipartInspector
{
    public static ParsedMultipart Parse(RecordedRequest request)
    {
        if (request.Body is null || request.ContentType is null)
            throw new InvalidOperationException("Request has no multipart body.");
        var boundaryPart = request.ContentType.Split(';')
            .Select(p => p.Trim())
            .FirstOrDefault(p => p.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase));
        var boundary = boundaryPart?[9..].Trim('"');
        if (string.IsNullOrEmpty(boundary)) throw new InvalidOperationException("No boundary.");
        var body = request.Body;
        var delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        var positions = new List<int>();
        for (var i = 0; i <= body.Length - delimiter.Length; i++)
        {
            if (body.AsSpan(i, delimiter.Length).SequenceEqual(delimiter)) positions.Add(i);
        }
        var result = new ParsedMultipart();
        for (var p = 0; p < positions.Count - 1; p++)
        {
            var start = positions[p] + delimiter.Length;
            if (start + 2 <= body.Length && body[start] == '\r' && body[start + 1] == '\n') start += 2;
            if (start + 2 <= body.Length && body[start] == '-' && body[start + 1] == '-') break;
            var headerEnd = Find(body, start, Encoding.ASCII.GetBytes("\r\n\r\n"));
            if (headerEnd < 0) throw new InvalidOperationException("No part headers.");
            var headers = Encoding.UTF8.GetString(body, start, headerEnd - start);
            var contentStart = headerEnd + 4;
            var next = positions[p + 1];
            var contentEnd = next;
            if (contentEnd >= 2 && body[contentEnd - 2] == '\r' && body[contentEnd - 1] == '\n') contentEnd -= 2;
            var data = body.AsSpan(contentStart, contentEnd - contentStart).ToArray();
            var disposition = headers.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Disposition:", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
            var name = ExtractQuoted(disposition, "name=") ?? string.Empty;
            var fileName = ExtractQuoted(disposition, "filename*=");
            if (fileName is not null)
            {
                var sep = fileName.IndexOf("''", StringComparison.Ordinal);
                if (sep >= 0) fileName = Uri.UnescapeDataString(fileName[(sep + 2)..]);
            }
            else
            {
                fileName = ExtractQuoted(disposition, "filename=");
            }
            var contentType = headers.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase))?.Split(':', 2)[1].Trim() ?? string.Empty;
            result.Parts.Add(new MultipartPart(name, fileName, contentType, data));
        }
        return result;
    }

    private static int Find(byte[] haystack, int start, byte[] needle)
    {
        for (var i = start; i <= haystack.Length - needle.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    private static string? ExtractQuoted(string header, string key)
    {
        var index = header.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var rest = header[(index + key.Length)..];
        if (rest.StartsWith('"'))
        {
            var end = rest.IndexOf('"', 1);
            return end < 0 ? null : rest[1..end];
        }
        var semicolon = rest.IndexOf(';');
        return (semicolon < 0 ? rest : rest[..semicolon]).Trim();
    }
}

public static class AsyncWait
{
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition was not reached in time.");
            await Task.Delay(2);
        }
    }
}
