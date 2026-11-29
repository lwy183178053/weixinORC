using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Client.Services.ZhimeiConnector
{
    public sealed class MockImTrafficItem
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
        public DateTimeOffset Time { get; init; } = DateTimeOffset.Now;
        /// <summary>UP / DOWN / ACK / SYS / FILE</summary>
        public string Direction { get; init; } = "SYS";
        public string FrameType { get; init; } = string.Empty;
        public string Summary { get; init; } = string.Empty;
        public string PrettyJson { get; init; } = string.Empty;
        public string RelatedMessageId { get; init; } = string.Empty;
        public bool IsHeartbeat { get; init; }
        public bool IsError { get; init; }

        public string DirectionBadge => Direction switch
        {
            "UP" => "↑ 上行",
            "DOWN" => "↓ 下行",
            "ACK" => "✓ 回执",
            "FILE" => "⬆ 文件",
            _ => "⚙ 系统"
        };

        public string TimeLabel => Time.ToString("HH:mm:ss");
        public string ListLine => $"[{TimeLabel}] [{DirectionBadge}] [{FrameType}] {Summary}";
    }

    public sealed class MockDownlinkReceiptEvent
    {
        public string OriginalMessageId { get; init; } = string.Empty;
        public bool Success { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public long ElapsedMs { get; init; }
    }

    /// <summary>
    /// Built-in zero-dependency loopback Mock Zhimei IM Server for complete end-to-end
    /// upstream &amp; downstream protocol testing without touching production Zhimei IM servers.
    /// Runs on 127.0.0.1:&lt;ephemeral-port&gt; via TcpListener + WebSocket.CreateFromStream
    /// (requires zero admin/URLACL, zero firewall prompts, 100% PublishTrimmed-safe).
    /// Supports:
    ///   - WS   ws://127.0.0.1:{port}/api-im/platform/ws?...  (auth_success, ping/pong, upstream message + message_sent ACK,
    ///                                                         contact_update, platform_event, server commands, downlink message + receipts)
    ///   - HTTP POST http://127.0.0.1:{port}/api-im/files/upload  (multipart/form-data file upload simulator)
    ///   - HTTP GET  http://127.0.0.1:{port}/api-im/files/{id}    (serves uploaded &amp; downlink test media files)
    /// </summary>
    public sealed class LocalMockImServerService : IDisposable
    {
        private sealed record StoredMockFile(string FileId, string FileName, string MimeType, string Category, byte[] Data);

        private readonly object _lifecycleLock = new();
        private readonly object _trafficLock = new();
        private readonly LinkedList<MockImTrafficItem> _traffic = new();
        private readonly SemaphoreSlim _wsSendLock = new(1, 1);

        private readonly ConcurrentDictionary<string, StoredMockFile> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<string> _fileOrder = new();
        private readonly ConcurrentDictionary<string, DateTimeOffset> _pendingDownlinkTimes = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _syncedContactIds = new(StringComparer.OrdinalIgnoreCase);

        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private WebSocket? _clientWs;
        private int _pendingContactSummaryCount;
        private DateTimeOffset _lastContactSummaryAt = DateTimeOffset.MinValue;
        private bool _disposed;

        public bool IsRunning { get; private set; }
        public int Port { get; private set; }
        public string WsUrl => Port > 0 ? $"ws://127.0.0.1:{Port}/api-im/platform/ws" : string.Empty;
        public string HttpBaseUrl => Port > 0 ? $"http://127.0.0.1:{Port}/api-im" : string.Empty;

        public bool IsClientConnected { get; private set; }
        public string ConnectedPlatform { get; private set; } = string.Empty;
        public string ConnectedAccountId { get; private set; } = string.Empty;
        public string ConnectedConnectorId { get; private set; } = string.Empty;
        public string SyncedProfileName { get; private set; } = string.Empty;
        public bool ClientWeChatReady { get; private set; }
        public string ClientReadyReason { get; private set; } = string.Empty;

        public int SyncedContactsCount => _syncedContactIds.Count;
        public int SyncedGroupsCount { get; private set; }
        public int UploadedFilesCount { get; private set; }
        public int UpstreamMessageCount { get; private set; }
        public int DownlinkSentCount { get; private set; }
        public int DownlinkAckOkCount { get; private set; }
        public int DownlinkAckFailCount { get; private set; }
        public int HeartbeatCount { get; private set; }

        public event Action? StateChanged;
        public event Action<MockImTrafficItem>? TrafficAdded;
        public event Action<MockDownlinkReceiptEvent>? DownlinkReceiptReceived;

        public IReadOnlyList<MockImTrafficItem> GetTrafficSnapshot()
        {
            lock (_trafficLock) return _traffic.ToList();
        }

        public void ClearTraffic()
        {
            lock (_trafficLock) _traffic.Clear();
            StateChanged?.Invoke();
        }

        public bool Start(out string errorMessage)
        {
            errorMessage = string.Empty;
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    errorMessage = "模拟服务已释放";
                    return false;
                }
                if (IsRunning && _listener is not null)
                {
                    return true;
                }

                try
                {
                    ResetSessionCounters();
                    var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    int boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;

                    _listener = listener;
                    _cts = new CancellationTokenSource();
                    Port = boundPort;
                    IsRunning = true;

                    AddTraffic("SYS", "server_started",
                        $"本地模拟智美 IM 服务端已启动（127.0.0.1:{boundPort}）",
                        FormatSimpleJson(w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("ws_url", WsUrl);
                            w.WriteString("upload_url", $"{HttpBaseUrl}/files/upload");
                            w.WriteString("mode", "local_loopback_simulator");
                            w.WriteEndObject();
                        }));

                    var ct = _cts.Token;
                    _ = Task.Run(() => AcceptLoopAsync(listener, ct), ct);
                    StateChanged?.Invoke();
                    return true;
                }
                catch (Exception ex)
                {
                    errorMessage = $"启动本地模拟 IM 服务端失败：{ex.Message}";
                    StopInternal();
                    return false;
                }
            }
        }

        public void Stop()
        {
            lock (_lifecycleLock)
            {
                if (!IsRunning && _listener is null) return;
                StopInternal();
            }
            AddTraffic("SYS", "server_stopped", "本地模拟智美 IM 服务端已停止。", "{}");
            StateChanged?.Invoke();
        }

        private void StopInternal()
        {
            IsRunning = false;
            IsClientConnected = false;
            ClientWeChatReady = false;
            Port = 0;

            var ws = _clientWs;
            _clientWs = null;
            if (ws is not null)
            {
                try { ws.Abort(); } catch { }
                try { ws.Dispose(); } catch { }
            }

            try { _cts?.Cancel(); } catch { }
            try { _cts?.Dispose(); } catch { }
            _cts = null;

            try { _listener?.Stop(); } catch { }
            _listener = null;
        }

        private void ResetSessionCounters()
        {
            IsClientConnected = false;
            ConnectedPlatform = string.Empty;
            ConnectedAccountId = string.Empty;
            ConnectedConnectorId = string.Empty;
            SyncedProfileName = string.Empty;
            ClientWeChatReady = false;
            ClientReadyReason = string.Empty;
            _syncedContactIds.Clear();
            _pendingDownlinkTimes.Clear();
            SyncedGroupsCount = 0;
            UploadedFilesCount = 0;
            UpstreamMessageCount = 0;
            DownlinkSentCount = 0;
            DownlinkAckOkCount = 0;
            DownlinkAckFailCount = 0;
            HeartbeatCount = 0;
            _pendingContactSummaryCount = 0;
            _lastContactSummaryAt = DateTimeOffset.MinValue;
        }

        // =========================================================================
        // Server-Side Actions: Downlink Message Push & System Sync Commands
        // =========================================================================

        public async Task<(bool Ok, string OriginalMessageId, string Message)> PushDownlinkMessageAsync(
            string externalId,
            string targetType,
            string contentType,
            string textContent,
            string? localMediaFilePath,
            IReadOnlyList<string>? atList,
            CancellationToken ct = default)
        {
            var ws = _clientWs;
            if (!IsRunning || ws is null || ws.State != WebSocketState.Open)
            {
                return (false, string.Empty, "模拟联调尚未建连，请先点击「启动模拟接入」。");
            }

            string cleanExt = (externalId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanExt))
            {
                return (false, string.Empty, "请选择或填写下行目标联系人 / 群聊 ID。");
            }

            string cleanTargetType = string.Equals(targetType, "group", StringComparison.OrdinalIgnoreCase) ? "group" : "person";
            string cleanContentType = ZhimeiImProtocol.NormalizeContentType(contentType);

            StoredMockFile? stagedMedia = null;
            string mediaUrl = string.Empty;
            int audioDurationSec = 0;
            if (cleanContentType != "text")
            {
                if (string.IsNullOrWhiteSpace(localMediaFilePath) || !File.Exists(localMediaFilePath))
                {
                    return (false, string.Empty, $"当前下行类型为 {cleanContentType}，请先选择一个本地媒体文件（或点击快捷生成/录音）。");
                }
                byte[] bytes = await File.ReadAllBytesAsync(localMediaFilePath, ct);
                if (bytes.Length == 0)
                {
                    return (false, string.Empty, "所选本地文件为空，无法模拟下发。");
                }
                string fileName = Path.GetFileName(localMediaFilePath);
                string mime = ZhimeiImProtocol.GuessMimeType(fileName, bytes);
                if (cleanContentType == "audio" && bytes.Length >= 44 &&
                    bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F')
                {
                    int byteRate = BitConverter.ToInt32(bytes, 28);
                    if (byteRate > 0) audioDurationSec = Math.Max(1, (int)Math.Round((bytes.Length - 44.0) / byteRate));
                }
                stagedMedia = StoreMockFile(fileName, mime, cleanContentType, bytes);
                mediaUrl = $"{HttpBaseUrl}/files/{stagedMedia.FileId}/{Uri.EscapeDataString(stagedMedia.FileName)}";
            }
            else if (string.IsNullOrWhiteSpace(textContent))
            {
                return (false, string.Empty, "请填写要下发的文本消息内容。");
            }

            string origMsgId = $"sim_dl_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            string finalContent = cleanContentType == "text" ? textContent.Trim() : mediaUrl;

            byte[] payload = BuildJsonBytes(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "message");
                w.WriteString("message_id", origMsgId);
                w.WriteString("timestamp", ZhimeiImProtocol.FormatIsoNow());
                w.WriteString("connector_id", ConnectedConnectorId);
                w.WriteNumber("third_account_id", 99001);
                w.WritePropertyName("data");
                w.WriteStartObject();
                w.WriteString("original_message_id", origMsgId);
                w.WriteString("external_id", cleanExt);
                w.WriteString("target_type", cleanTargetType);
                w.WriteString("content_type", cleanContentType);
                w.WriteString("content", finalContent);
                if (stagedMedia is not null)
                {
                    w.WritePropertyName("content_attributes");
                    w.WriteStartObject();
                    w.WriteString("file_url", mediaUrl);
                    w.WriteString("filename", stagedMedia.FileName);
                    w.WriteString("original_filename", stagedMedia.FileName);
                    w.WriteNumber("file_size", stagedMedia.Data.Length);
                    w.WriteString("file_category", stagedMedia.Category);
                    w.WriteString("mime_type", stagedMedia.MimeType);
                    if (audioDurationSec > 0) w.WriteNumber("duration", audioDurationSec);
                    w.WriteEndObject();
                }
                w.WritePropertyName("at_list");
                w.WriteStartArray();
                if (atList is not null)
                {
                    foreach (string a in atList)
                    {
                        if (!string.IsNullOrWhiteSpace(a)) w.WriteStringValue(a.Trim());
                    }
                }
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteBoolean("requires_ack", true);
                w.WriteEndObject();
            });

            _pendingDownlinkTimes[origMsgId] = DateTimeOffset.UtcNow;
            bool sent = await SendWsFrameAsync(ws, payload, ct);
            if (!sent)
            {
                _pendingDownlinkTimes.TryRemove(origMsgId, out _);
                return (false, origMsgId, "通过模拟 WebSocket 下发失败，请检查模拟连接是否在线。");
            }

            DownlinkSentCount++;
            string preview = cleanContentType == "text"
                ? Truncate(finalContent, 36)
                : $"{stagedMedia?.FileName} ({FormatBytes(stagedMedia?.Data.Length ?? 0)})";
            string atInfo = atList is { Count: > 0 } ? $" @{string.Join(",", atList)}" : string.Empty;
            AddTraffic("DOWN", "message",
                $"下发 {cleanTargetType}:{cleanExt} [{cleanContentType}]{atInfo} → {preview}",
                PrettyPrintJson(Encoding.UTF8.GetString(payload)),
                relatedMessageId: origMsgId);
            StateChanged?.Invoke();

            return (true, origMsgId, $"已由模拟 IM 服务端下发任务 {origMsgId}，等待连接器执行并回执...");
        }

        public async Task<(bool Ok, string Message)> PushSystemCommandAsync(
            string commandName,
            string? groupExternalId = null,
            CancellationToken ct = default)
        {
            var ws = _clientWs;
            if (!IsRunning || ws is null || ws.State != WebSocketState.Open)
            {
                return (false, "模拟联调尚未建连，请先点击「启动模拟接入」。");
            }

            string cleanCmd = (commandName ?? string.Empty).Trim();
            string msgId = $"sim_cmd_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            byte[] payload = BuildJsonBytes(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "system_command");
                w.WriteString("message_id", msgId);
                w.WriteString("timestamp", ZhimeiImProtocol.FormatIsoNow());
                w.WriteString("connector_id", ConnectedConnectorId);
                w.WriteNumber("third_account_id", 99001);
                w.WritePropertyName("data");
                w.WriteStartObject();
                w.WriteString("command", cleanCmd);
                if (!string.IsNullOrWhiteSpace(groupExternalId))
                {
                    w.WriteString("group_external_id", groupExternalId.Trim());
                }
                w.WriteEndObject();
                w.WriteBoolean("requires_ack", false);
                w.WriteEndObject();
            });

            if (!await SendWsFrameAsync(ws, payload, ct))
            {
                return (false, $"下发指令 {cleanCmd} 失败。");
            }

            string extra = string.IsNullOrWhiteSpace(groupExternalId) ? string.Empty : $" (group={groupExternalId.Trim()})";
            AddTraffic("DOWN", cleanCmd,
                $"模拟服务端下发同步指令：{cleanCmd}{extra}",
                PrettyPrintJson(Encoding.UTF8.GetString(payload)),
                relatedMessageId: msgId);
            StateChanged?.Invoke();
            return (true, $"已下发指令 {cleanCmd}{extra}");
        }

        // =========================================================================
        // Loopback TCP HTTP + RFC6455 WebSocket Server Core
        // =========================================================================

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleTcpConnectionAsync(tcp, ct), ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        private async Task HandleTcpConnectionAsync(TcpClient tcp, CancellationToken ct)
        {
            using (tcp)
            {
                try
                {
                    tcp.NoDelay = true;
                    using var netStream = tcp.GetStream();
                    var parsed = await ReadHttpRequestHeadAsync(netStream, ct);
                    if (parsed is null) return;

                    var (method, rawTarget, headers, bodyStream) = parsed.Value;
                    string path = rawTarget;
                    string query = string.Empty;
                    int qIdx = rawTarget.IndexOf('?');
                    if (qIdx >= 0)
                    {
                        path = rawTarget[..qIdx];
                        query = rawTarget[(qIdx + 1)..];
                    }

                    bool isWsUpgrade =
                        headers.TryGetValue("Upgrade", out string? upg) &&
                        upg.Contains("websocket", StringComparison.OrdinalIgnoreCase) &&
                        headers.TryGetValue("Sec-WebSocket-Key", out string? wsKey) &&
                        !string.IsNullOrWhiteSpace(wsKey);

                    if (isWsUpgrade && path.Contains("/platform/ws", StringComparison.OrdinalIgnoreCase))
                    {
                        await HandleWebSocketSessionAsync(bodyStream, headers["Sec-WebSocket-Key"], query, ct);
                        return;
                    }

                    if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                        path.EndsWith("/files/upload", StringComparison.OrdinalIgnoreCase))
                    {
                        await HandleFileUploadHttpAsync(bodyStream, netStream, headers, ct);
                        return;
                    }

                    if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                        path.Contains("/files/", StringComparison.OrdinalIgnoreCase))
                    {
                        await HandleFileDownloadHttpAsync(netStream, path, ct);
                        return;
                    }

                    if (method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) ||
                        method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteHttpJsonResponseAsync(netStream, 200, "OK",
                            "{\"ok\":true,\"service\":\"zhimei_local_mock_im\"}", ct);
                        return;
                    }

                    await WriteHttpJsonResponseAsync(netStream, 404, "Not Found", "{\"error\":\"not_found\"}", ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (IsRunning && !ct.IsCancellationRequested)
                    {
                        AddTraffic("SYS", "http_error", $"模拟连接处理异常：{ex.Message}", "{}", isError: true);
                    }
                }
            }
        }

        private async Task HandleWebSocketSessionAsync(Stream stream, string secWebSocketKey, string query, CancellationToken ct)
        {
            // Complete RFC 6455 handshake
            string accept = Convert.ToBase64String(
                SHA1.HashData(Encoding.ASCII.GetBytes(secWebSocketKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            string handshake =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
            byte[] hsBytes = Encoding.ASCII.GetBytes(handshake);
            await stream.WriteAsync(hsBytes, ct);
            await stream.FlushAsync(ct);

            using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.Zero
            });

            var qp = ParseQueryString(query);
            string platform = qp.GetValueOrDefault("platform", "wechat");
            string userId = qp.GetValueOrDefault("third_party_user_id", "");
            string connId = $"sim_conn_99001_{Guid.NewGuid().ToString("N")[..8]}";

            // Replace any prior client socket cleanly
            var oldWs = _clientWs;
            _clientWs = ws;
            if (oldWs is not null && !ReferenceEquals(oldWs, ws))
            {
                try { oldWs.Abort(); } catch { }
            }

            IsClientConnected = true;
            ConnectedPlatform = platform;
            ConnectedAccountId = userId;
            ConnectedConnectorId = connId;

            byte[] authSuccess = BuildJsonBytes(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "auth_success");
                w.WriteString("message_id", $"srv_auth_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
                w.WriteString("timestamp", ZhimeiImProtocol.FormatIsoNow());
                w.WritePropertyName("data");
                w.WriteStartObject();
                w.WriteNumber("third_account_id", 99001);
                w.WriteString("connector_id", connId);
                w.WriteString("platform", platform);
                w.WriteString("message", "模拟智美 IM 服务端认证成功");
                w.WriteEndObject();
                w.WriteEndObject();
            });
            await SendWsFrameAsync(ws, authSuccess, ct);

            AddTraffic("ACK", "auth_success",
                $"连接器认证通过（平台={platform}，账号={userId}，connector_id={connId}）",
                PrettyPrintJson(Encoding.UTF8.GetString(authSuccess)));
            StateChanged?.Invoke();

            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    string? raw = await ReceiveWsTextAsync(ws, ct);
                    if (raw is null) break;
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    await HandleClientFrameAsync(ws, raw, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            catch (IOException) { }
            finally
            {
                if (ReferenceEquals(_clientWs, ws))
                {
                    _clientWs = null;
                    IsClientConnected = false;
                    ClientWeChatReady = false;
                    if (IsRunning && !ct.IsCancellationRequested)
                    {
                        AddTraffic("SYS", "ws_disconnected", "连接器已从模拟服务端断开。", "{}");
                    }
                    StateChanged?.Invoke();
                }
            }
        }

        private async Task HandleClientFrameAsync(WebSocket ws, string rawJson, CancellationToken ct)
        {
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;
                string type = ZhimeiImProtocol.GetStr(root, "type").ToLowerInvariant();
                var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;

                switch (type)
                {
                    case "ping":
                    {
                        HeartbeatCount++;
                        byte[] pong = ZhimeiImProtocol.BuildPong(ConnectedConnectorId, 99001);
                        await SendWsFrameAsync(ws, pong, ct);
                        AddTraffic("SYS", "ping/pong",
                            $"收到连接器心跳 ping，已回传 pong（累计 {HeartbeatCount} 次）",
                            PrettyPrintJson(rawJson), isHeartbeat: true);
                        StateChanged?.Invoke();
                        return;
                    }

                    case "message":
                    {
                        FlushPendingContactSummary();
                        UpstreamMessageCount++;
                        string extId = ZhimeiImProtocol.GetStr(data, "external_id");
                        string targetType = ZhimeiImProtocol.GetStr(data, "target_type", "person");
                        string contentType = ZhimeiImProtocol.GetStr(data, "content_type", "text");
                        string content = ZhimeiImProtocol.GetStr(data, "content");
                        string senderType = ZhimeiImProtocol.GetStr(data, "sender_type", "customer");
                        string msgId = ZhimeiImProtocol.GetStr(data, "message_id", ZhimeiImProtocol.GetStr(root, "message_id"));

                        AddTraffic("UP", "message",
                            $"[{senderType}] {targetType}:{extId} ({contentType}) → {Truncate(content, 48)}",
                            PrettyPrintJson(rawJson),
                            relatedMessageId: msgId);

                        // Send real Zhimei IM message_sent ACK
                        byte[] ack = BuildJsonBytes(w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("type", "message_sent");
                            w.WriteString("message_id", $"srv_ack_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
                            w.WriteString("timestamp", ZhimeiImProtocol.FormatIsoNow());
                            w.WritePropertyName("data");
                            w.WriteStartObject();
                            w.WriteString("original_message_id", msgId);
                            w.WriteString("status", "sent");
                            w.WriteEndObject();
                            w.WriteEndObject();
                        });
                        await SendWsFrameAsync(ws, ack, ct);
                        AddTraffic("ACK", "message_sent",
                            $"模拟服务端已确认上行消息落库：{msgId}",
                            PrettyPrintJson(Encoding.UTF8.GetString(ack)),
                            relatedMessageId: msgId);
                        StateChanged?.Invoke();
                        return;
                    }

                    case "contact_update":
                    {
                        string extId = ZhimeiImProtocol.GetStr(data, "external_id");
                        if (!string.IsNullOrWhiteSpace(extId))
                        {
                            _syncedContactIds[extId] = 1;
                        }
                        _pendingContactSummaryCount++;
                        var now = DateTimeOffset.UtcNow;
                        if (_pendingContactSummaryCount == 1 || (now - _lastContactSummaryAt).TotalSeconds >= 2.0)
                        {
                            string name = ZhimeiImProtocol.GetStr(data, "name");
                            string remark = ZhimeiImProtocol.GetStr(data, "remark_name");
                            string label = !string.IsNullOrWhiteSpace(remark) ? remark : name;
                            AddTraffic("UP", "contact_update",
                                $"联系人同步流：累计已收 {_syncedContactIds.Count} 人（最新：{label} / {extId}）",
                                PrettyPrintJson(rawJson));
                            _lastContactSummaryAt = now;
                            _pendingContactSummaryCount = 0;
                            StateChanged?.Invoke();
                        }
                        return;
                    }

                    case "platform_event":
                    {
                        FlushPendingContactSummary();
                        string evType = ZhimeiImProtocol.GetStr(data, "event_type");
                        var extra = data.TryGetProperty("extra", out var ex) && ex.ValueKind == JsonValueKind.Object ? ex : data;
                        string summary = HandlePlatformEventStats(evType, extra);
                        AddTraffic("UP", $"event:{evType}", summary, PrettyPrintJson(rawJson));
                        StateChanged?.Invoke();
                        return;
                    }

                    case "message_connector_sent":
                    case "message_connector_failed":
                    {
                        FlushPendingContactSummary();
                        bool ok = type == "message_connector_sent";
                        string oid = ZhimeiImProtocol.GetStr(data, "original_message_id", ZhimeiImProtocol.GetStr(root, "message_id"));
                        string errMsg = ZhimeiImProtocol.GetStr(data, "error_message");
                        long elapsedMs = 0;
                        if (_pendingDownlinkTimes.TryRemove(oid, out var sentAt))
                        {
                            elapsedMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - sentAt).TotalMilliseconds);
                        }

                        if (ok) DownlinkAckOkCount++;
                        else DownlinkAckFailCount++;

                        AddTraffic("ACK", type,
                            ok
                                ? $"下行送达确认：id={oid}（耗时 {elapsedMs} ms）"
                                : $"下行执行失败：id={oid} — {errMsg}",
                            PrettyPrintJson(rawJson),
                            relatedMessageId: oid,
                            isError: !ok);
                        DownlinkReceiptReceived?.Invoke(new MockDownlinkReceiptEvent
                        {
                            OriginalMessageId = oid,
                            Success = ok,
                            ErrorMessage = errMsg,
                            ElapsedMs = elapsedMs
                        });
                        StateChanged?.Invoke();
                        return;
                    }

                    default:
                    {
                        AddTraffic("UP", string.IsNullOrWhiteSpace(type) ? "unknown" : type,
                            $"收到上行帧 type={type}",
                            PrettyPrintJson(rawJson));
                        StateChanged?.Invoke();
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                AddTraffic("SYS", "parse_error", $"解析上行 JSON 失败：{ex.Message}", rawJson, isError: true);
            }
        }

        private string HandlePlatformEventStats(string evType, JsonElement extra)
        {
            switch (evType)
            {
                case "wechat_ready_changed":
                {
                    bool ready = extra.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True;
                    string reason = ZhimeiImProtocol.GetStr(extra, "reason");
                    ClientWeChatReady = ready;
                    ClientReadyReason = reason;
                    return ready
                        ? "客户端状态变更：已就绪 (ready=true)"
                        : $"客户端状态变更：未就绪 (ready=false, reason={reason})";
                }
                case "account_profile_sync_result":
                {
                    if (extra.TryGetProperty("profile", out var p) && p.ValueKind == JsonValueKind.Object)
                    {
                        string nick = ZhimeiImProtocol.GetStr(p, "nick_name");
                        string uid = ZhimeiImProtocol.GetStr(p, "third_party_user_id");
                        SyncedProfileName = !string.IsNullOrWhiteSpace(nick) ? nick : uid;
                        return $"账号资料同步完成：{SyncedProfileName} ({uid})";
                    }
                    return "收到账号资料同步结果";
                }
                case "group_list_sync_result":
                {
                    int cnt = extra.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                        ? items.GetArrayLength()
                        : 0;
                    SyncedGroupsCount = cnt;
                    return $"群聊列表同步完成：共 {cnt} 个群聊";
                }
                case "group_members_sync_result":
                {
                    string gid = ZhimeiImProtocol.GetStr(extra, "group_external_id");
                    int cnt = extra.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                        ? items.GetArrayLength()
                        : 0;
                    bool full = extra.TryGetProperty("is_full_snapshot", out var fs) && fs.ValueKind == JsonValueKind.True;
                    return $"群成员同步完成：{gid} 共 {cnt} 人（完整快照={(full ? "是" : "否")}）";
                }
                case "group_info_result":
                {
                    string gid = ZhimeiImProtocol.GetStr(extra, "group_external_id");
                    return $"群资料查询返回：{gid}";
                }
                default:
                    return $"收到平台事件：{evType}";
            }
        }

        private void FlushPendingContactSummary()
        {
            if (_pendingContactSummaryCount > 0)
            {
                int total = _syncedContactIds.Count;
                _pendingContactSummaryCount = 0;
                AddTraffic("UP", "contact_update", $"联系人同步流汇总：累计已同步 {total} 位联系人。",
                    FormatSimpleJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteNumber("synced_contacts_total", total);
                        w.WriteEndObject();
                    }));
            }
        }

        // =========================================================================
        // HTTP /files/upload & GET /files/{id}
        // =========================================================================

        private async Task HandleFileUploadHttpAsync(
            Stream bodyStream,
            Stream responseStream,
            Dictionary<string, string> headers,
            CancellationToken ct)
        {
            if (!headers.TryGetValue("Content-Length", out string? clStr) ||
                !long.TryParse(clStr, out long contentLength) || contentLength <= 0 || contentLength > 32 * 1024 * 1024)
            {
                await WriteHttpJsonResponseAsync(responseStream, 400, "Bad Request",
                    "{\"success\":false,\"detail\":\"invalid_content_length\"}", ct);
                return;
            }

            byte[] body = new byte[contentLength];
            int readTotal = 0;
            while (readTotal < contentLength)
            {
                int n = await bodyStream.ReadAsync(body.AsMemory(readTotal, (int)contentLength - readTotal), ct);
                if (n <= 0) break;
                readTotal += n;
            }

            string contentType = headers.GetValueOrDefault("Content-Type", "");
            var (fileName, partMime, fileBytes) = ExtractMultipartFile(body, readTotal, contentType);
            if (fileBytes.Length == 0)
            {
                await WriteHttpJsonResponseAsync(responseStream, 400, "Bad Request",
                    "{\"success\":false,\"detail\":\"empty_file\"}", ct);
                return;
            }

            string mime = string.IsNullOrWhiteSpace(partMime) || partMime.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
                ? ZhimeiImProtocol.GuessMimeType(fileName, fileBytes)
                : partMime;
            string category = ZhimeiImProtocol.GuessFileCategory(fileName, mime);
            var stored = StoreMockFile(fileName, mime, category, fileBytes);
            string fileUrl = $"{HttpBaseUrl}/files/{stored.FileId}/{Uri.EscapeDataString(stored.FileName)}";
            UploadedFilesCount++;

            string respJson = FormatSimpleJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("success", true);
                w.WriteString("file_id", stored.FileId);
                w.WriteString("file_url", fileUrl);
                w.WriteString("original_filename", stored.FileName);
                w.WriteNumber("file_size", stored.Data.Length);
                w.WriteString("file_category", stored.Category);
                w.WriteString("mime_type", stored.MimeType);
                w.WriteString("upload_time", ZhimeiImProtocol.FormatIsoNow());
                w.WriteEndObject();
            });

            await WriteHttpJsonResponseAsync(responseStream, 200, "OK", respJson, ct);
            AddTraffic("FILE", "POST /files/upload",
                $"收到上行媒体上传：{stored.FileName} ({FormatBytes(stored.Data.Length)}, {stored.Category}) → {fileUrl}",
                respJson);
            StateChanged?.Invoke();
        }

        private async Task HandleFileDownloadHttpAsync(Stream responseStream, string path, CancellationToken ct)
        {
            int idx = path.IndexOf("/files/", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                await WriteHttpJsonResponseAsync(responseStream, 404, "Not Found", "{\"error\":\"not_found\"}", ct);
                return;
            }

            string rest = path[(idx + "/files/".Length)..].Trim('/');
            int slash = rest.IndexOf('/');
            string fileId = slash >= 0 ? rest[..slash] : rest;

            if (!_files.TryGetValue(fileId, out var stored))
            {
                await WriteHttpJsonResponseAsync(responseStream, 404, "Not Found", "{\"error\":\"file_not_found\"}", ct);
                return;
            }

            string header =
                "HTTP/1.1 200 OK\r\n" +
                $"Content-Type: {stored.MimeType}\r\n" +
                $"Content-Length: {stored.Data.Length}\r\n" +
                "Connection: close\r\n\r\n";
            await responseStream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
            await responseStream.WriteAsync(stored.Data, ct);
            await responseStream.FlushAsync(ct);

            AddTraffic("FILE", "GET /files",
                $"连接器已拉取下行媒体：{stored.FileName} ({FormatBytes(stored.Data.Length)})",
                FormatSimpleJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("file_id", stored.FileId);
                    w.WriteString("filename", stored.FileName);
                    w.WriteNumber("file_size", stored.Data.Length);
                    w.WriteString("mime_type", stored.MimeType);
                    w.WriteEndObject();
                }));
        }

        private StoredMockFile StoreMockFile(string fileName, string mimeType, string category, byte[] data)
        {
            string safeName = string.IsNullOrWhiteSpace(fileName) ? "file.bin" : Path.GetFileName(fileName);
            string id = $"mf_{Guid.NewGuid().ToString("N")[..12]}";
            var entry = new StoredMockFile(id, safeName, mimeType, category, data);
            _files[id] = entry;
            _fileOrder.Enqueue(id);
            while (_fileOrder.Count > 40 && _fileOrder.TryDequeue(out string? oldId))
            {
                _files.TryRemove(oldId, out _);
            }
            return entry;
        }

        // =========================================================================
        // Low-Level HTTP / WebSocket / Multipart Parsing Helpers
        // =========================================================================

        private sealed class PrefixedStream : Stream
        {
            private readonly byte[] _prefix;
            private int _prefixOffset;
            private readonly Stream _inner;

            public PrefixedStream(byte[] prefix, Stream inner)
            {
                _prefix = prefix;
                _inner = inner;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _inner.WriteAsync(buffer, offset, count, ct);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _inner.WriteAsync(buffer, ct);

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_prefixOffset < _prefix.Length)
                {
                    int take = Math.Min(count, _prefix.Length - _prefixOffset);
                    Buffer.BlockCopy(_prefix, _prefixOffset, buffer, offset, take);
                    _prefixOffset += take;
                    return take;
                }
                return _inner.Read(buffer, offset, count);
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (_prefixOffset < _prefix.Length)
                {
                    int take = Math.Min(buffer.Length, _prefix.Length - _prefixOffset);
                    _prefix.AsSpan(_prefixOffset, take).CopyTo(buffer.Span);
                    _prefixOffset += take;
                    return ValueTask.FromResult(take);
                }
                return _inner.ReadAsync(buffer, ct);
            }
        }

        private static async Task<(string Method, string Target, Dictionary<string, string> Headers, Stream BodyStream)?> ReadHttpRequestHeadAsync(
            Stream stream,
            CancellationToken ct)
        {
            byte[] buf = new byte[4096];
            using var ms = new MemoryStream();
            int headerEnd = -1;

            while (ms.Length < 64 * 1024)
            {
                int n = await stream.ReadAsync(buf, ct);
                if (n <= 0) return null;
                ms.Write(buf, 0, n);
                byte[] all = ms.ToArray();
                headerEnd = IndexOfBytes(all, "\r\n\r\n"u8);
                if (headerEnd >= 0)
                {
                    string headText = Encoding.UTF8.GetString(all, 0, headerEnd);
                    string[] lines = headText.Split("\r\n", StringSplitOptions.None);
                    if (lines.Length == 0) return null;
                    string[] reqParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    if (reqParts.Length < 2) return null;

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0)
                        {
                            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                        }
                    }

                    int bodyOffset = headerEnd + 4;
                    int remain = all.Length - bodyOffset;
                    Stream bodyStream = remain > 0
                        ? new PrefixedStream(all.AsSpan(bodyOffset, remain).ToArray(), stream)
                        : stream;

                    return (reqParts[0], reqParts[1], headers, bodyStream);
                }
            }
            return null;
        }

        private static (string FileName, string MimeType, byte[] Bytes) ExtractMultipartFile(byte[] body, int length, string contentType)
        {
            string boundary = string.Empty;
            int bIdx = contentType.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase);
            if (bIdx >= 0)
            {
                boundary = contentType[(bIdx + "boundary=".Length)..].Trim();
                int semi = boundary.IndexOf(';');
                if (semi >= 0) boundary = boundary[..semi].Trim();
                boundary = boundary.Trim('"');
            }
            if (string.IsNullOrWhiteSpace(boundary))
            {
                return ("upload.bin", "application/octet-stream", body[..length]);
            }

            byte[] delim = Encoding.ASCII.GetBytes("--" + boundary);
            var span = body.AsSpan(0, length);
            int first = IndexOfBytes(span, delim);
            if (first < 0) return ("upload.bin", "application/octet-stream", []);

            int partStart = first + delim.Length;
            if (partStart + 2 <= length && span[partStart] == '\r' && span[partStart + 1] == '\n') partStart += 2;

            int headSep = IndexOfBytes(span[partStart..], "\r\n\r\n"u8);
            if (headSep < 0) return ("upload.bin", "application/octet-stream", []);

            string partHead = Encoding.UTF8.GetString(span.Slice(partStart, headSep));
            string fileName = "upload.bin";
            string mime = "application/octet-stream";

            foreach (string line in partHead.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Disposition:", StringComparison.OrdinalIgnoreCase))
                {
                    // Prefer RFC 5987 UTF-8 filename*=utf-8''... emitted by HttpClient for non-ASCII names
                    int fnStarIdx = line.IndexOf("filename*=", StringComparison.OrdinalIgnoreCase);
                    if (fnStarIdx >= 0)
                    {
                        string rawStar = line[(fnStarIdx + "filename*=".Length)..].Trim();
                        int semi = rawStar.IndexOf(';');
                        if (semi >= 0) rawStar = rawStar[..semi].Trim();
                        int quotes = rawStar.IndexOf("''", StringComparison.Ordinal);
                        if (quotes >= 0) rawStar = rawStar[(quotes + 2)..];
                        try { fileName = Uri.UnescapeDataString(rawStar.Trim('"')); } catch { }
                    }
                    else
                    {
                        int fnIdx = line.IndexOf("filename=", StringComparison.OrdinalIgnoreCase);
                        if (fnIdx >= 0)
                        {
                            string raw = line[(fnIdx + "filename=".Length)..].Trim();
                            int semi = raw.IndexOf(';');
                            if (semi >= 0) raw = raw[..semi].Trim();
                            fileName = raw.Trim('"');
                        }
                    }
                }
                else if (line.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase))
                {
                    mime = line["Content-Type:".Length..].Trim();
                }
            }

            int dataStart = partStart + headSep + 4;
            byte[] endMarker = Encoding.ASCII.GetBytes("\r\n--" + boundary);
            int dataEndRel = IndexOfBytes(span[dataStart..], endMarker);
            int dataLen = dataEndRel >= 0 ? dataEndRel : Math.Max(0, length - dataStart);

            return (fileName, mime, span.Slice(dataStart, dataLen).ToArray());
        }

        private static int IndexOfBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
            haystack.IndexOf(needle);

        private static Dictionary<string, string> ParseQueryString(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in (query ?? string.Empty).Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    dict[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
                }
            }
            return dict;
        }

        private async Task<bool> SendWsFrameAsync(WebSocket ws, byte[] payload, CancellationToken ct)
        {
            if (ws.State != WebSocketState.Open) return false;
            await _wsSendLock.WaitAsync(ct);
            try
            {
                if (ws.State != WebSocketState.Open) return false;
                await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, ct);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _wsSendLock.Release();
            }
        }

        private static async Task<string?> ReceiveWsTextAsync(WebSocket ws, CancellationToken ct)
        {
            byte[] buf = new byte[16 * 1024];
            using var ms = new MemoryStream();
            while (true)
            {
                var res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                if (res.MessageType == WebSocketMessageType.Close) return null;
                if (res.Count > 0) ms.Write(buf, 0, res.Count);
                if (res.EndOfMessage) break;
                if (ms.Length > 8 * 1024 * 1024) throw new InvalidOperationException("Frame exceeded 8MB");
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static async Task WriteHttpJsonResponseAsync(Stream stream, int code, string reason, string json, CancellationToken ct)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            string head =
                $"HTTP/1.1 {code} {reason}\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                $"Content-Length: {body.Length}\r\n" +
                "Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
            await stream.WriteAsync(body, ct);
            await stream.FlushAsync(ct);
        }

        private void AddTraffic(
            string direction,
            string frameType,
            string summary,
            string prettyJson,
            string relatedMessageId = "",
            bool isHeartbeat = false,
            bool isError = false)
        {
            var item = new MockImTrafficItem
            {
                Direction = direction,
                FrameType = frameType,
                Summary = summary,
                PrettyJson = prettyJson,
                RelatedMessageId = relatedMessageId,
                IsHeartbeat = isHeartbeat,
                IsError = isError
            };
            lock (_trafficLock)
            {
                _traffic.AddFirst(item);
                while (_traffic.Count > 200) _traffic.RemoveLast();
            }
            TrafficAdded?.Invoke(item);
        }

        private static byte[] BuildJsonBytes(Action<Utf8JsonWriter> write)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }))
            {
                write(w);
            }
            return ms.ToArray();
        }

        private static string FormatSimpleJson(Action<Utf8JsonWriter> write)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
            {
                Indented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }))
            {
                write(w);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static string PrettyPrintJson(string raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
                {
                    Indented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }))
                {
                    doc.RootElement.WriteTo(w);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
            catch
            {
                return raw;
            }
        }

        /// <summary>
        /// Generates a clean ~2.2-second pleasant dual-tone chime WAV file in temp storage for 1-click
        /// local audio uplink/downlink &amp; WeChat native voice-bubble testing (zero external dependencies).
        /// </summary>
        public static string CreateSyntheticTestWavFile()
        {
            const int sampleRate = 24000;
            const double durationSec = 2.2;
            int totalSamples = (int)(sampleRate * durationSec);
            byte[] pcm = new byte[totalSamples * 2];

            for (int i = 0; i < totalSamples; i++)
            {
                double t = i / (double)sampleRate;
                double env = 1.0;
                if (t < 0.08) env = t / 0.08;
                else if (t > durationSec - 0.15) env = Math.Max(0, (durationSec - t) / 0.15);

                double freq = t < 0.72 ? 523.25 : t < 1.44 ? 659.25 : 783.99; // C5 -> E5 -> G5 triad
                double wave = 0.65 * Math.Sin(2.0 * Math.PI * freq * t)
                            + 0.25 * Math.Sin(2.0 * Math.PI * (freq * 1.5) * t);
                short sample = (short)Math.Clamp(wave * env * 13500.0, short.MinValue, short.MaxValue);
                pcm[i * 2] = (byte)(sample & 0xFF);
                pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
            }

            byte[] wav = WeChat4Db.WeChat4MediaDecoder.BuildStandardPcmWav(pcm, sampleRate, channels: 1, bitsPerSample: 16);
            string dir = Path.Combine(Path.GetTempPath(), "ZhimeiSimMedia");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"sim_voice_{DateTime.Now:HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.wav");
            File.WriteAllBytes(path, wav);
            return path;
        }

        /// <summary>
        /// Generates a crisp 240x140 gradient PNG test card in temp storage with zero external libraries
        /// (pure RFC 2083 PNG + uncompressed zlib stream) for 1-click WS image uplink/downlink verification.
        /// </summary>
        public static string CreateSyntheticTestPngFile()
        {
            const int w = 240;
            const int h = 140;
            int rowStride = 1 + w * 3;
            byte[] rawScanlines = new byte[rowStride * h];

            for (int y = 0; y < h; y++)
            {
                int rowOff = y * rowStride;
                rawScanlines[rowOff] = 0; // Filter type 0 (None)
                for (int x = 0; x < w; x++)
                {
                    bool border = x < 6 || x >= w - 6 || y < 6 || y >= h - 6;
                    bool innerCard = x >= 22 && x < w - 22 && y >= 22 && y < h - 22;
                    bool checkBar = y >= 58 && y <= 82 && x >= 44 && x < w - 44;
                    byte r, g, b;
                    if (border)
                    {
                        r = 99; g = 102; b = 241; // Brand indigo border
                    }
                    else if (checkBar)
                    {
                        r = 7; g = 193; b = 96; // WeChat green accent bar
                    }
                    else if (innerCard)
                    {
                        r = 250; g = 251; b = 255;
                    }
                    else
                    {
                        r = (byte)(232 + (x * 18) / w);
                        g = (byte)(236 + (y * 14) / h);
                        b = 252;
                    }
                    int px = rowOff + 1 + x * 3;
                    rawScanlines[px] = r;
                    rawScanlines[px + 1] = g;
                    rawScanlines[px + 2] = b;
                }
            }

            byte[] png = EncodeRgbPng(w, h, rawScanlines);
            string dir = Path.Combine(Path.GetTempPath(), "ZhimeiSimMedia");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"sim_img_{DateTime.Now:HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.png");
            File.WriteAllBytes(path, png);
            return path;
        }

        private static byte[] EncodeRgbPng(int width, int height, byte[] rawScanlines)
        {
            using var ms = new MemoryStream();
            ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

            byte[] ihdr = new byte[13];
            WriteBeUInt32(ihdr, 0, (uint)width);
            WriteBeUInt32(ihdr, 4, (uint)height);
            ihdr[8] = 8; // 8-bit depth
            ihdr[9] = 2; // RGB color type
            WritePngChunk(ms, "IHDR"u8, ihdr);

            using var zms = new MemoryStream();
            zms.WriteByte(0x78); // zlib CMF
            zms.WriteByte(0x9C); // zlib FLG
            using (var ds = new System.IO.Compression.DeflateStream(zms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                ds.Write(rawScanlines, 0, rawScanlines.Length);
            }
            uint adler = ComputeAdler32(rawScanlines);
            byte[] adlerBytes = new byte[4];
            WriteBeUInt32(adlerBytes, 0, adler);
            zms.Write(adlerBytes);
            WritePngChunk(ms, "IDAT"u8, zms.ToArray());

            WritePngChunk(ms, "IEND"u8, []);
            return ms.ToArray();
        }

        private static void WritePngChunk(Stream s, ReadOnlySpan<byte> type, byte[] data)
        {
            byte[] len = new byte[4];
            WriteBeUInt32(len, 0, (uint)data.Length);
            s.Write(len);
            s.Write(type);
            if (data.Length > 0) s.Write(data);

            uint crc = 0xFFFFFFFFu;
            foreach (byte b in type) crc = UpdateCrc32(crc, b);
            foreach (byte b in data) crc = UpdateCrc32(crc, b);
            crc ^= 0xFFFFFFFFu;
            byte[] crcBytes = new byte[4];
            WriteBeUInt32(crcBytes, 0, crc);
            s.Write(crcBytes);
        }

        private static uint UpdateCrc32(uint crc, byte b)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            return crc;
        }

        private static uint ComputeAdler32(byte[] data)
        {
            uint a = 1, b = 0;
            foreach (byte v in data)
            {
                a = (a + v) % 65521u;
                b = (b + a) % 65521u;
            }
            return (b << 16) | a;
        }

        private static void WriteBeUInt32(byte[] buf, int offset, uint val)
        {
            buf[offset] = (byte)(val >> 24);
            buf[offset + 1] = (byte)(val >> 16);
            buf[offset + 2] = (byte)(val >> 8);
            buf[offset + 3] = (byte)val;
        }

        private static string Truncate(string s, int max)
        {
            string t = (s ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length <= max ? t : t[..max] + "...";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.1} KB";
            return $"{bytes / (1024.0 * 1024.0):0.2} MB";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_lifecycleLock) StopInternal();
            _wsSendLock.Dispose();
        }
    }
}
