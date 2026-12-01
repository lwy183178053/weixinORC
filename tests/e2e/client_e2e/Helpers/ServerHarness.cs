using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Client.Services.ZhimeiConnector;

namespace ClientE2E.Tests.Helpers;

public sealed class ServerHarness : IAsyncDisposable
{
    private static readonly object BuildLock = new();
    private static string? _cachedServerExe;

    private readonly Process _proc;
    private readonly string _dataDir;
    private readonly HttpClient _http;

    public string RepoRoot { get; }
    public string HttpBaseUrl { get; }
    public string WsUrl { get; }
    public int Port { get; }

    private ServerHarness(string repoRoot, Process proc, string dataDir, int port)
    {
        RepoRoot = repoRoot;
        _proc = proc;
        _dataDir = dataDir;
        Port = port;
        HttpBaseUrl = $"http://127.0.0.1:{port}";
        WsUrl = $"ws://127.0.0.1:{port}/platform/ws";
        _http = new HttpClient { BaseAddress = new Uri(HttpBaseUrl), Timeout = TimeSpan.FromSeconds(15) };
    }

    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Client", "Client.csproj")) &&
                File.Exists(Path.Combine(dir.FullName, "Server", "go.mod")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Unable to locate weixinORC repo root from " + AppContext.BaseDirectory);
    }

    public static string EnsureServerBinaryBuilt(string repoRoot)
    {
        lock (BuildLock)
        {
            if (!string.IsNullOrWhiteSpace(_cachedServerExe) && File.Exists(_cachedServerExe))
            {
                return _cachedServerExe;
            }

            string buildDir = Path.Combine(repoRoot, "tests", "e2e", ".build", "server_bin");
            Directory.CreateDirectory(buildDir);
            string exePath = Path.Combine(buildDir, "zhimei-server-e2e.exe");

            var psi = new ProcessStartInfo
            {
                FileName = "go",
                Arguments = $"build -o \"{exePath}\" ./cmd/server",
                WorkingDirectory = Path.Combine(repoRoot, "Server"),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start go build");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(120_000) || proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"go build ./cmd/server failed (exit={proc.ExitCode}): {stdout}\n{stderr}");
            }

            _cachedServerExe = exePath;
            return exePath;
        }
    }

    public static int ReserveFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static async Task<ServerHarness> StartAsync(CancellationToken ct = default)
    {
        string repoRoot = FindRepoRoot();
        string exePath = EnsureServerBinaryBuilt(repoRoot);
        int port = ReserveFreePort();

        string dataDir = Path.Combine(repoRoot, "tests", "e2e", ".build", "e2e_data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"-addr 127.0.0.1:{port} -data \"{dataDir}\"",
            WorkingDirectory = dataDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch zhimei-server-e2e.exe");
        var stdoutBuf = new StringBuilder();
        var stderrBuf = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (stdoutBuf) stdoutBuf.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderrBuf) stderrBuf.AppendLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        var harness = new ServerHarness(repoRoot, proc, dataDir, port);

        using var probeClient = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited)
            {
                await harness.DisposeAsync();
                throw new InvalidOperationException($"Server exited early ({proc.ExitCode}): {stdoutBuf}\n{stderrBuf}");
            }
            try
            {
                using var resp = await probeClient.GetAsync($"{harness.HttpBaseUrl}/health", ct);
                if (resp.IsSuccessStatusCode)
                {
                    return harness;
                }
            }
            catch
            {
                // Keep polling until server binds
            }
            await Task.Delay(60, ct);
        }

        await harness.DisposeAsync();
        throw new TimeoutException($"Server failed to become healthy on {harness.HttpBaseUrl}/health: {stdoutBuf}\n{stderrBuf}");
    }

    public async Task<(HttpStatusCode Status, string Body, HttpResponseHeaders Headers, HttpContentHeaders ContentHeaders)> GetAsync(
        string path, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(path, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return (resp.StatusCode, body, resp.Headers, resp.Content.Headers);
    }

    public async Task<(HttpStatusCode Status, JsonDocument Json)> PostJsonAsync(
        string path, object payload, CancellationToken ct = default)
    {
        string raw = JsonSerializer.Serialize(payload);
        using var content = new StringContent(raw, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(path, content, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return (resp.StatusCode, JsonDocument.Parse(body));
    }

    public async Task<(HttpStatusCode Status, string Body)> PostRawJsonAsync(
        string path, string rawJson, CancellationToken ct = default)
    {
        using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(path, content, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return (resp.StatusCode, body);
    }

    public async Task<ImUploadFileResult> UploadFileAsync(
        byte[] data, string fileName, string mimeType, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(data);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType);
        form.Add(fileContent, "file", fileName);
        using var resp = await _http.PostAsync("/files/upload", form, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return ZhimeiImProtocol.ParseUploadResponse(body, (int)resp.StatusCode);
    }

    public async Task<(HttpStatusCode Status, string Body)> UploadFileRawAsync(
        byte[] data, string fileName, string mimeType, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(data);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType);
        form.Add(fileContent, "file", fileName);
        using var resp = await _http.PostAsync("/files/upload", form, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        return (resp.StatusCode, body);
    }

    public async Task<JsonDocument> GetSummaryAsync(CancellationToken ct = default)
    {
        var (status, body, _, _) = await GetAsync("/admin/api/summary", ct);
        if (status != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"GET /admin/api/summary failed: {status} {body}");
        }
        return JsonDocument.Parse(body);
    }

    public async Task<JsonDocument> WaitForMessageStatusAsync(
        string messageId,
        string expectedStatus,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        string lastSeen = "not_found";
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            using var summary = await GetSummaryAsync(ct);
            if (summary.RootElement.TryGetProperty("messages", out var msgsEl) && msgsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var msg in msgsEl.EnumerateArray())
                {
                    if (msg.TryGetProperty("id", out var idEl) &&
                        string.Equals(idEl.GetString(), messageId, StringComparison.Ordinal))
                    {
                        lastSeen = msg.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "") : "";
                        if (string.Equals(lastSeen, expectedStatus, StringComparison.Ordinal))
                        {
                            return JsonDocument.Parse(msg.GetRawText());
                        }
                        break;
                    }
                }
            }
            await Task.Delay(40, ct);
        }
        throw new TimeoutException($"Timed out waiting for message '{messageId}' status '{expectedStatus}' (last seen: '{lastSeen}')");
    }

    public async Task<(HttpStatusCode Status, string Body)> GetRawOverTcpAsync(
        string rawRequestTarget,
        CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeoutCts.Token;

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, Port, token);
        using var stream = tcp.GetStream();

        string req = $"GET {rawRequestTarget} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nConnection: close\r\n\r\n";
        byte[] reqBytes = Encoding.ASCII.GetBytes(req);
        await stream.WriteAsync(reqBytes, token);
        await stream.FlushAsync(token);

        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buf, token)) > 0)
        {
            ms.Write(buf, 0, read);
        }

        string rawResp = Encoding.UTF8.GetString(ms.ToArray());
        int headerEnd = rawResp.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string headerBlock = headerEnd >= 0 ? rawResp[..headerEnd] : rawResp;
        string body = headerEnd >= 0 ? rawResp[(headerEnd + 4)..] : string.Empty;

        string statusLine = headerBlock.Split("\r\n", StringSplitOptions.None)[0];
        string[] parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int code = parts.Length >= 2 && int.TryParse(parts[1], out int parsed) ? parsed : 0;
        return ((HttpStatusCode)code, body);
    }

    public async Task<JsonDocument> GetOverviewAsync(CancellationToken ct = default)
    {
        var (status, body, _, _) = await GetAsync("/admin/api/overview", ct);
        if (status != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"GET /admin/api/overview failed: {status} {body}");
        }
        return JsonDocument.Parse(body);
    }

    public async Task<JsonDocument> GetAgentConfigAsync(CancellationToken ct = default)
    {
        var (status, body, _, _) = await GetAsync("/admin/api/agent/config", ct);
        if (status != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"GET /admin/api/agent/config failed: {status} {body}");
        }
        return JsonDocument.Parse(body);
    }

    public Task<(HttpStatusCode Status, JsonDocument Json)> SaveAgentConfigAsync(object config, CancellationToken ct = default) =>
        PostJsonAsync("/admin/api/agent/config", config, ct);

    public Task<(HttpStatusCode Status, JsonDocument Json)> TestSttAsync(string audioUrl, object? config = null, CancellationToken ct = default) =>
        PostJsonAsync("/admin/api/agent/test-stt", new { audio_url = audioUrl, config }, ct);

    public Task<(HttpStatusCode Status, JsonDocument Json)> AdminSendAsync(
        string personalLicense,
        string externalId,
        string targetType,
        string contentType,
        string content,
        IReadOnlyList<string>? atList = null,
        CancellationToken ct = default) =>
        PostJsonAsync("/admin/api/send", new
        {
            personal_license = personalLicense,
            external_id = externalId,
            target_type = targetType,
            content_type = contentType,
            content,
            at_list = atList
        }, ct);

    public Task<(HttpStatusCode Status, JsonDocument Json)> AdminResendAsync(string messageId, CancellationToken ct = default) =>
        PostJsonAsync("/admin/api/resend", new { message_id = messageId }, ct);

    public Task<(HttpStatusCode Status, JsonDocument Json)> CreateOrgAsync(string orgLicense, string orgName, CancellationToken ct = default) =>
        PostJsonAsync("/admin/api/orgs", new { org_license = orgLicense, org_name = orgName }, ct);

    public Task<(HttpStatusCode Status, JsonDocument Json)> CreateLicenseAsync(
        string orgLicense, string personalLicense, int thirdAccountId, string label, CancellationToken ct = default) =>
        PostJsonAsync("/admin/api/licenses", new
        {
            org_license = orgLicense,
            personal_license = personalLicense,
            third_account_id = thirdAccountId,
            label
        }, ct);

    public Task<(HttpStatusCode Status, JsonDocument Json)> LicenseActionAsync(
        string personalLicense, string action, CancellationToken ct = default) =>
        PostJsonAsync("/admin/api/licenses/action", new { personal_license = personalLicense, action }, ct);

    public async Task<WsClientSession> ConnectWsAsync(
        int thirdAccountId,
        string connectorKey,
        string thirdPartyUserId,
        string platform,
        string connectorInstanceId,
        string orgLicense = "ORG_ZHIMEI_TEST_2026",
        string version = "1.3.0",
        CancellationToken ct = default)
    {
        string url = ZhimeiImProtocol.BuildAuthWebSocketUrl(
            WsUrl,
            thirdAccountId,
            connectorKey,
            thirdPartyUserId,
            platform,
            version,
            connectorInstanceId,
            orgLicense);

        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(url), ct);
        return new WsClientSession(ws);
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        try
        {
            if (!_proc.HasExited)
            {
                _proc.Kill(entireProcessTree: true);
                await _proc.WaitForExitAsync(CancellationToken.None);
            }
        }
        catch
        {
            // ignore shutdown race
        }
        finally
        {
            _proc.Dispose();
        }

        try
        {
            if (Directory.Exists(_dataDir))
            {
                Directory.Delete(_dataDir, recursive: true);
            }
        }
        catch
        {
            // ignore transient file lock
        }
    }
}

public sealed class WsClientSession : IAsyncDisposable
{
    public ClientWebSocket Socket { get; }

    public WsClientSession(ClientWebSocket socket)
    {
        Socket = socket;
    }

    public Task SendBytesAsync(byte[] utf8Json, CancellationToken ct = default) =>
        Socket.SendAsync(new ArraySegment<byte>(utf8Json), WebSocketMessageType.Text, endOfMessage: true, ct);

    public async Task<JsonDocument?> ReceiveJsonAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        byte[] buffer = new byte[32 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (true)
            {
                var res = await Socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeoutCts.Token);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }
                if (res.Count > 0)
                {
                    ms.Write(buffer, 0, res.Count);
                }
                if (res.EndOfMessage)
                {
                    break;
                }
            }
            return JsonDocument.Parse(ms.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<ImAuthResult> ExpectAuthAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var doc = await ReceiveJsonAsync(timeout ?? TimeSpan.FromSeconds(5), ct)
            ?? throw new InvalidOperationException("Did not receive auth frame before timeout/close");
        return ZhimeiImProtocol.TryParseAuthFrame(doc.RootElement)
            ?? throw new InvalidOperationException("Unexpected non-auth frame: " + doc.RootElement.GetRawText());
    }

    public async Task<JsonDocument> ExpectFrameTypeAsync(string expectedType, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTimeOffset.UtcNow < deadline)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            var doc = await ReceiveJsonAsync(remaining, ct);
            if (doc is null) break;
            string t = ZhimeiImProtocol.GetStr(doc.RootElement, "type");
            if (string.Equals(t, expectedType, StringComparison.OrdinalIgnoreCase))
            {
                return doc;
            }
            doc.Dispose();
        }
        throw new TimeoutException($"Timed out waiting for WS frame type '{expectedType}'");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "test_done", cts.Token);
            }
        }
        catch
        {
            // ignore
        }
        finally
        {
            Socket.Dispose();
        }
    }
}
