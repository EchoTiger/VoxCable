using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VoxCable.Remote;

public sealed record RemoteDeckState(
    bool IsRunning,
    bool MuteOutput,
    bool MasterBypass,
    bool HoldToBleep,
    string? ActivePreset,
    IReadOnlyList<string> Presets,
    IReadOnlyList<string> Pads);

public sealed record RemoteDeckCommand(string Action, string? Value = null, int Index = -1, bool Flag = false);

/// <summary>
/// Opt-in zero-dependency local HTTP + WebSocket server ("Redfur Relay Touch Deck")
/// allowing a phone, tablet, or browser on localhost/LAN to act as a live wireless Stream Deck
/// for VoxCable presets, soundboard pads, mute, bypass, and hold-to-bleep.
/// Protected by a 6-digit pairing PIN (header, query param, or HttpOnly SameSite=Strict cookie)
/// and strict Origin validation against Cross-Site WebSocket Hijacking (CSWSH).
/// </summary>
public sealed class RemoteDeckServer : IDisposable
{
    private const string SessionCookieName = "voxcable_session";
    private const string PinHeaderName = "X-VoxCable-Pin";
    private const int MaxWebSocketMessageBytes = 64 * 1024;
    private const int MaxHttpBodyBytes = 64 * 1024;
    private const int MaxActiveSessions = 64;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions JsonCaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    private sealed class ClientConnection : IDisposable
    {
        public WebSocket Socket { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        private int _disposed;

        public ClientConnection(WebSocket socket) => Socket = socket;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Socket.Dispose(); } catch { }
            try { SendLock.Dispose(); } catch { }
        }
    }

    private readonly Func<RemoteDeckState> _stateProvider;
    private readonly Action<RemoteDeckCommand> _commandHandler;
    private readonly ConcurrentDictionary<Guid, ClientConnection> _clients = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new();

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private bool _disposed;

    public bool IsRunning { get; private set; }
    public string ActiveUrl { get; private set; } = string.Empty;
    public string PairingPin { get; private set; } = string.Empty;
    public int ClientCount => _clients.Count;

    public static string GeneratePairingPin() =>
        RandomNumberGenerator.GetInt32(100000, 1000000).ToString("D6", CultureInfo.InvariantCulture);

    public RemoteDeckServer(Func<RemoteDeckState> stateProvider, Action<RemoteDeckCommand> commandHandler)
    {
        _stateProvider = stateProvider ?? throw new ArgumentNullException(nameof(stateProvider));
        _commandHandler = commandHandler ?? throw new ArgumentNullException(nameof(commandHandler));
    }

    public string Start(int port = 8765, bool allowLan = false, string? pairingPin = null)
    {
        Stop();

        port = Math.Clamp(port, 1024, 65535);
        PairingPin = (!string.IsNullOrWhiteSpace(pairingPin) && pairingPin.Trim().Length >= 6)
            ? pairingPin.Trim()
            : GeneratePairingPin();

        _cts = new CancellationTokenSource();

        // Try LAN wildcard bind if requested; gracefully fall back to localhost if URLACL is unconfigured
        var listener = new HttpListener();
        bool boundLan = false;
        if (allowLan)
        {
            try
            {
                listener.Prefixes.Add($"http://+:{port}/");
                listener.Start();
                boundLan = true;
            }
            catch
            {
                try { listener.Close(); } catch { }
                listener = new HttpListener();
            }
        }

        if (!boundLan)
        {
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
        }

        _listener = listener;
        IsRunning = true;
        ActiveUrl = boundLan
            ? $"http://{GetLocalLanIp() ?? "localhost"}:{port}/"
            : $"http://localhost:{port}/";

        Trace.WriteLine($"[VoxCable] RemoteDeck started at {ActiveUrl} (Pairing PIN: {PairingPin})");

        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        return ActiveUrl;
    }

    public void BroadcastState()
    {
        if (!IsRunning || _clients.IsEmpty) return;

        string json = JsonSerializer.Serialize(_stateProvider());
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        foreach (var kv in _clients)
        {
            if (kv.Value.Socket.State == WebSocketState.Open)
            {
                _ = SendSafeAsync(kv.Key, kv.Value, bytes, CancellationToken.None);
            }
            else
            {
                RemoveClient(kv.Key);
            }
        }
    }

    private async Task<bool> SendSafeAsync(Guid id, ClientConnection conn, byte[] bytes, CancellationToken ct)
    {
        bool lockTaken = false;
        try
        {
            await conn.SendLock.WaitAsync(ct).ConfigureAwait(false);
            lockTaken = true;
            if (conn.Socket.State != WebSocketState.Open)
            {
                RemoveClient(id);
                return false;
            }
            await conn.Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            RemoveClient(id);
            return false;
        }
        finally
        {
            if (lockTaken)
            {
                try { conn.SendLock.Release(); } catch { }
            }
        }
    }

    private static async Task CloseSocketSafeAsync(ClientConnection conn, WebSocketCloseStatus status, string description, CancellationToken ct)
    {
        bool lockTaken = false;
        try
        {
            await conn.SendLock.WaitAsync(ct).ConfigureAwait(false);
            lockTaken = true;
            if (conn.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await conn.Socket.CloseAsync(status, description, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            try { conn.Socket.Abort(); } catch { }
        }
        finally
        {
            if (lockTaken)
            {
                try { conn.SendLock.Release(); } catch { }
            }
        }
    }

    private void RemoveClient(Guid id)
    {
        if (_clients.TryRemove(id, out var removed))
        {
            try { removed.Socket.Abort(); } catch { }
        }
    }

    private bool IsPinValid(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrEmpty(PairingPin))
            return false;
        byte[] a = Encoding.UTF8.GetBytes(candidate.Trim());
        byte[] b = Encoding.UTF8.GetBytes(PairingPin);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private string IssueSessionToken()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _sessions)
        {
            if (kv.Value <= now) _sessions.TryRemove(kv.Key, out _);
        }
        while (_sessions.Count >= MaxActiveSessions)
        {
            var oldest = _sessions.OrderBy(kv => kv.Value).FirstOrDefault();
            if (string.IsNullOrEmpty(oldest.Key)) break;
            _sessions.TryRemove(oldest.Key, out _);
        }

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessions[token] = now.Add(SessionLifetime);
        return token;
    }

    private void SetSessionCookie(HttpListenerResponse response, string token)
    {
        response.Headers.Add("Set-Cookie", $"{SessionCookieName}={token}; Path=/; HttpOnly; SameSite=Strict");
    }

    private bool HasValidSessionCookie(HttpListenerRequest req)
    {
        string? token = req.Cookies[SessionCookieName]?.Value;
        if (string.IsNullOrWhiteSpace(token))
        {
            // Fallback raw Cookie header parse in case HttpListener cookie parser skipped an attribute
            string? rawCookie = req.Headers["Cookie"];
            if (!string.IsNullOrWhiteSpace(rawCookie))
            {
                foreach (var part in rawCookie.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    var name = part.Substring(0, eq).Trim();
                    if (name.Equals(SessionCookieName, StringComparison.Ordinal))
                    {
                        token = part.Substring(eq + 1).Trim();
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(token))
            return false;

        if (_sessions.TryGetValue(token, out var expiresAt))
        {
            if (expiresAt > DateTimeOffset.UtcNow)
                return true;
            _sessions.TryRemove(token, out _);
        }
        return false;
    }

    private bool IsRequestAuthorized(HttpListenerRequest req)
    {
        if (IsPinValid(req.Headers[PinHeaderName]))
            return true;
        if (IsPinValid(req.QueryString["pin"]))
            return true;
        if (HasValidSessionCookie(req))
            return true;
        return false;
    }

    private static bool IsOriginAllowed(HttpListenerRequest req)
    {
        string? origin = req.Headers["Origin"];
        if (string.IsNullOrEmpty(origin))
        {
            // Non-browser clients omit Origin; PIN/cookie authentication still applies.
            return true;
        }

        if (origin.Equals("null", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
            return false;

        if (!originUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !originUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        string? hostHeader = req.Headers["Host"];
        if (string.IsNullOrWhiteSpace(hostHeader))
            return false;

        if (!Uri.TryCreate($"http://{hostHeader}", UriKind.Absolute, out var hostUri))
            return false;

        return string.Equals(originUri.Host, hostUri.Host, StringComparison.OrdinalIgnoreCase)
            && originUri.Port == hostUri.Port;
    }

    private static async Task<(bool Ok, string Body)> ReadBoundedBodyAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
                return (false, string.Empty);
            ms.Write(buf, 0, read);
        }
        return (true, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
    }

    private static async Task WriteJsonResponseAsync(HttpListenerResponse response, int statusCode, string json, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        response.Close();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            string method = ctx.Request.HttpMethod ?? "GET";

            // WebSocket upgrade: enforce Origin validation (CSWSH protection) + PIN/session auth
            if (path.Equals("/ws", StringComparison.OrdinalIgnoreCase) && ctx.Request.IsWebSocketRequest)
            {
                if (!IsOriginAllowed(ctx.Request))
                {
                    await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.Forbidden, "{\"error\":\"Forbidden origin\"}", ct).ConfigureAwait(false);
                    return;
                }
                if (!IsRequestAuthorized(ctx.Request))
                {
                    await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.Unauthorized, "{\"error\":\"Unauthorized — valid pairing PIN required\"}", ct).ConfigureAwait(false);
                    return;
                }

                var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
                await HandleWebSocketAsync(wsCtx.WebSocket, ct).ConfigureAwait(false);
                return;
            }

            // Auth status probe (non-mutating GET used by embedded deck UI)
            if (path.Equals("/api/auth/status", StringComparison.OrdinalIgnoreCase) &&
                method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                bool auth = IsRequestAuthorized(ctx.Request);
                await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.OK,
                    auth ? "{\"authorized\":true}" : "{\"authorized\":false}", ct).ConfigureAwait(false);
                return;
            }

            // Pairing PIN authentication endpoint (issues HttpOnly; SameSite=Strict session cookie)
            if (path.Equals("/api/auth", StringComparison.OrdinalIgnoreCase) &&
                method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsOriginAllowed(ctx.Request))
                {
                    await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.Forbidden, "{\"ok\":false,\"error\":\"Forbidden origin\"}", ct).ConfigureAwait(false);
                    return;
                }

                string? candidatePin = ctx.Request.Headers[PinHeaderName] ?? ctx.Request.QueryString["pin"];
                if (string.IsNullOrWhiteSpace(candidatePin) && ctx.Request.HasEntityBody)
                {
                    var (bodyOk, bodyText) = await ReadBoundedBodyAsync(ctx.Request.InputStream, 1024, ct).ConfigureAwait(false);
                    if (!bodyOk)
                    {
                        await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.RequestEntityTooLarge, "{\"ok\":false,\"error\":\"Payload too large\"}", ct).ConfigureAwait(false);
                        return;
                    }
                    try
                    {
                        using var doc = JsonDocument.Parse(bodyText);
                        if (doc.RootElement.TryGetProperty("pin", out var pinProp) && pinProp.ValueKind == JsonValueKind.String)
                        {
                            candidatePin = pinProp.GetString();
                        }
                    }
                    catch (JsonException) { }
                }

                if (!IsPinValid(candidatePin))
                {
                    await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.Unauthorized, "{\"ok\":false,\"error\":\"Invalid pairing PIN\"}", ct).ConfigureAwait(false);
                    return;
                }

                string token = IssueSessionToken();
                SetSessionCookie(ctx.Response, token);
                await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.OK, "{\"ok\":true}", ct).ConfigureAwait(false);
                return;
            }

            // All state-mutating HTTP requests require same-origin + valid PIN/session cookie
            bool isMutatingMethod = !method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                && !method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
                && !method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase);

            if (isMutatingMethod)
            {
                if (!IsOriginAllowed(ctx.Request))
                {
                    await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.Forbidden, "{\"error\":\"Forbidden origin\"}", ct).ConfigureAwait(false);
                    return;
                }
                if (!IsRequestAuthorized(ctx.Request))
                {
                    await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.Unauthorized, "{\"error\":\"Unauthorized — valid pairing PIN required\"}", ct).ConfigureAwait(false);
                    return;
                }

                if (path.Equals("/api/command", StringComparison.OrdinalIgnoreCase))
                {
                    var (bodyOk, bodyText) = await ReadBoundedBodyAsync(ctx.Request.InputStream, MaxHttpBodyBytes, ct).ConfigureAwait(false);
                    if (!bodyOk)
                    {
                        await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.RequestEntityTooLarge, "{\"error\":\"Payload exceeds 64 KB limit\"}", ct).ConfigureAwait(false);
                        return;
                    }
                    try
                    {
                        var cmd = JsonSerializer.Deserialize<RemoteDeckCommand>(bodyText, JsonCaseInsensitive);
                        if (cmd == null || string.IsNullOrWhiteSpace(cmd.Action))
                        {
                            await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.BadRequest, "{\"error\":\"Invalid command\"}", ct).ConfigureAwait(false);
                            return;
                        }
                        _commandHandler(cmd);
                        await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.OK, JsonSerializer.Serialize(_stateProvider()), ct).ConfigureAwait(false);
                    }
                    catch (JsonException)
                    {
                        await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.BadRequest, "{\"error\":\"Malformed JSON\"}", ct).ConfigureAwait(false);
                    }
                    return;
                }

                await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.NotFound, "{\"error\":\"Not found\"}", ct).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/api/state", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonResponseAsync(ctx.Response, (int)HttpStatusCode.OK, JsonSerializer.Serialize(_stateProvider()), ct).ConfigureAwait(false);
                return;
            }

            // If user opened the Touch Deck with a valid ?pin= query param, mint an HttpOnly SameSite=Strict session cookie
            if (IsPinValid(ctx.Request.QueryString["pin"]))
            {
                string token = IssueSessionToken();
                SetSessionCookie(ctx.Response, token);
            }

            // Serve embedded mobile Touch Deck PWA
            byte[] htmlBytes = Encoding.UTF8.GetBytes(DeckHtml);
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = htmlBytes.Length;
            await ctx.Response.OutputStream.WriteAsync(htmlBytes, ct).ConfigureAwait(false);
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { }
        }
    }

    private async Task HandleWebSocketAsync(WebSocket ws, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var conn = new ClientConnection(ws);
        _clients[id] = conn;

        try
        {
            // Push initial state immediately through the serialized per-client send lock
            byte[] initBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_stateProvider()));
            if (!await SendSafeAsync(id, conn, initBytes, ct).ConfigureAwait(false))
            {
                return;
            }

            var recvBuf = new byte[4096];
            using var msgStream = new MemoryStream();

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                msgStream.SetLength(0);
                WebSocketReceiveResult res;
                bool exceededLimit = false;

                do
                {
                    res = await ws.ReceiveAsync(recvBuf, ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                    if (res.Count > 0)
                    {
                        if (msgStream.Length + res.Count > MaxWebSocketMessageBytes)
                        {
                            exceededLimit = true;
                            break;
                        }
                        msgStream.Write(recvBuf, 0, res.Count);
                    }
                } while (!res.EndOfMessage);

                if (exceededLimit)
                {
                    await CloseSocketSafeAsync(conn, WebSocketCloseStatus.PolicyViolation, "Message exceeds 64 KB limit", ct).ConfigureAwait(false);
                    break;
                }

                if (res.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (res.MessageType == WebSocketMessageType.Text && msgStream.Length > 0)
                {
                    string text = Encoding.UTF8.GetString(msgStream.GetBuffer(), 0, (int)msgStream.Length);
                    try
                    {
                        var cmd = JsonSerializer.Deserialize<RemoteDeckCommand>(text, JsonCaseInsensitive);
                        if (cmd != null && !string.IsNullOrWhiteSpace(cmd.Action))
                        {
                            _commandHandler(cmd);
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed JSON frames without crashing the connection
                    }
                }
            }
        }
        catch
        {
            // Client disconnected
        }
        finally
        {
            _clients.TryRemove(id, out _);
            // Wait briefly for any in-flight BroadcastState send before disposing socket & semaphore
            bool acquired = false;
            try
            {
                acquired = conn.SendLock.Wait(200);
            }
            catch { }
            finally
            {
                if (acquired)
                {
                    try { conn.SendLock.Release(); } catch { }
                }
            }
            conn.Dispose();
        }
    }

    public void Stop()
    {
        IsRunning = false;
        ActiveUrl = string.Empty;

        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _listener = null;

        foreach (var kv in _clients)
        {
            try { kv.Value.Socket.Abort(); } catch { }
        }
        _clients.Clear();
        _sessions.Clear();

        _cts?.Dispose();
        _cts = null;
        _acceptLoop = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private static string? GetLocalLanIp()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(addr.Address))
                    {
                        return addr.Address.ToString();
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private const string DeckHtml = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no" />
<title>VoxCable Touch Deck</title>
<style>
  :root { --bg:#0d1117; --card:#161b26; --bdr:#252e40; --cyan:#38bdf8; --red:#e5484d; --green:#22c55e; --amber:#f59e0b; --txt:#f1f5f9; --mut:#8b9bb4; }
  * { box-sizing:border-box; -webkit-tap-highlight-color:transparent; user-select:none; }
  body { margin:0; padding:14px; background:var(--bg); color:var(--txt); font-family:system-ui,-apple-system,Segoe UI,sans-serif; }
  .top { display:flex; align-items:center; justify-content:space-between; margin-bottom:12px; }
  .title { font-size:18px; font-weight:800; letter-spacing:1px; }
  .pill { font-size:12px; font-weight:700; padding:4px 10px; border-radius:99px; background:#1e2534; border:1px solid var(--bdr); color:var(--mut); }
  .pill.live { color:var(--green); border-color:var(--green); }
  .row { display:grid; grid-template-columns:repeat(4,1fr); gap:8px; margin-bottom:14px; }
  .btn { background:var(--card); border:1px solid var(--bdr); color:var(--txt); border-radius:10px; padding:14px 8px; font-weight:700; font-size:13px; text-align:center; cursor:pointer; transition:transform .06s, border-color .15s; }
  .btn:active { transform:scale(.96); }
  .btn.on-red { background:#451218; border-color:var(--red); color:#fecaca; }
  .btn.on-amber { background:#3b2608; border-color:var(--amber); color:#fde68a; }
  .btn.on-green { background:#113a21; border-color:var(--green); color:#bbf7d0; }
  .btn.on-cyan { background:#102b40; border-color:var(--cyan); color:#bae6fd; }
  h3 { font-size:11px; letter-spacing:1.2px; color:var(--mut); margin:12px 0 8px; text-transform:uppercase; }
  .presets { display:grid; grid-template-columns:repeat(auto-fill,minmax(120px,1fr)); gap:8px; }
  .pads { display:grid; grid-template-columns:repeat(4,1fr); gap:8px; }
  .pad { min-height:68px; display:flex; align-items:center; justify-content:center; padding:8px; background:#1b2231; border:1px solid #2d3950; border-radius:10px; color:var(--txt); font-weight:600; font-size:12.5px; text-align:center; }
  .pad:active { background:#1e3a5f; border-color:var(--cyan); transform:scale(.96); }
  .overlay { position:fixed; inset:0; background:rgba(9,12,18,.92); display:none; align-items:center; justify-content:center; padding:20px; z-index:999; backdrop-filter:blur(6px); }
  .overlay.show { display:flex; }
  .pin-card { width:100%; max-width:340px; background:var(--card); border:1px solid var(--bdr); border-radius:14px; padding:22px 18px; text-align:center; box-shadow:0 18px 48px rgba(0,0,0,.55); }
  .pin-title { font-size:15px; font-weight:800; letter-spacing:.8px; margin-bottom:6px; color:var(--cyan); }
  .pin-sub { font-size:12.5px; color:var(--mut); margin-bottom:14px; line-height:1.4; }
  .pin-input { width:100%; background:#0b0f17; border:1px solid #334155; border-radius:10px; color:var(--txt); font-size:24px; font-weight:800; letter-spacing:8px; text-align:center; padding:12px 10px; outline:none; user-select:text; }
  .pin-input:focus { border-color:var(--cyan); }
  .pin-err { min-height:18px; margin:8px 0 10px; font-size:12px; color:#fca5a5; }
  .pin-btn { width:100%; background:#0ea5e9; border:none; border-radius:10px; color:#04111d; font-weight:800; font-size:14px; padding:12px; cursor:pointer; }
  .pin-btn:active { transform:scale(.98); }
  @media(max-width:560px){ .pads{ grid-template-columns:repeat(2,1fr);} .row{ grid-template-columns:repeat(2,1fr);} }
</style>
</head>
<body>
  <div id="pinOverlay" class="overlay">
    <form class="pin-card" onsubmit="submitPin(event)">
      <div class="pin-title">PAIR VOXCABLE DECK</div>
      <div class="pin-sub">Enter the 6-digit Pairing PIN shown in VoxCable Settings to unlock remote control.</div>
      <input id="pinInput" class="pin-input" type="password" inputmode="numeric" pattern="[0-9]*" maxlength="6" autocomplete="one-time-code" placeholder="••••••" />
      <div id="pinErr" class="pin-err"></div>
      <button type="submit" class="pin-btn">UNLOCK DECK</button>
    </form>
  </div>
  <div class="top">
    <div class="title">VOXCABLE <span style="color:var(--cyan);font-size:12px">TOUCH DECK</span></div>
    <div id="status" class="pill">CONNECTING...</div>
  </div>
  <div class="row">
    <div id="btnConn" class="btn" onclick="send({action:'toggleConnect'})">CONNECT</div>
    <div id="btnMute" class="btn" onclick="send({action:'toggleMute'})">MUTE</div>
    <div id="btnByp" class="btn" onclick="send({action:'toggleBypass'})">BYPASS FX</div>
    <div id="btnBleep" class="btn" style="touch-action:none"
         onpointerdown="send({action:'setBleep',flag:true})"
         onpointerup="send({action:'setBleep',flag:false})"
         onpointerleave="send({action:'setBleep',flag:false})"
         onpointercancel="send({action:'setBleep',flag:false})">HOLD BLEEP</div>
  </div>
  <h3>Voice Presets</h3>
  <div id="presets" class="presets"></div>
  <div style="display:flex;justify-content:space-between;align-items:center;margin-top:14px;">
    <h3 style="margin:0">Soundboard Pads</h3>
    <div class="btn" style="padding:6px 12px;font-size:11px" onclick="send({action:'stopAll'})">STOP ALL SFX</div>
  </div>
  <div id="pads" class="pads" style="margin-top:8px"></div>
<script>
let ws;
let reconnectTimer;
function showPinPrompt(msg){
  const ov = document.getElementById('pinOverlay');
  ov.classList.add('show');
  document.getElementById('pinErr').textContent = msg || '';
  document.getElementById('status').textContent = 'LOCKED';
  setTimeout(() => document.getElementById('pinInput').focus(), 40);
}
function hidePinPrompt(){
  document.getElementById('pinOverlay').classList.remove('show');
  document.getElementById('pinErr').textContent = '';
}
async function checkAuthAndConnect(){
  try {
    const r = await fetch('/api/auth/status', { credentials: 'same-origin' });
    const data = await r.json();
    if (!data.authorized) {
      showPinPrompt('');
      return;
    }
    hidePinPrompt();
    connect();
  } catch {
    document.getElementById('status').textContent = 'RECONNECTING...';
    reconnectTimer = setTimeout(checkAuthAndConnect, 1500);
  }
}
async function submitPin(ev){
  ev.preventDefault();
  const inp = document.getElementById('pinInput');
  const pin = (inp.value || '').trim();
  if (pin.length < 6) {
    document.getElementById('pinErr').textContent = 'Enter all 6 digits of the pairing PIN.';
    return;
  }
  try {
    const r = await fetch('/api/auth', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'X-VoxCable-Pin': pin }
    });
    if (r.ok) {
      inp.value = '';
      hidePinPrompt();
      if (location.search.includes('pin=')) {
        history.replaceState(null, '', location.pathname);
      }
      connect();
    } else {
      document.getElementById('pinErr').textContent = 'Invalid pairing PIN. Check VoxCable Settings.';
      inp.select();
    }
  } catch {
    document.getElementById('pinErr').textContent = 'Connection error. Retry in a moment.';
  }
}
function connect(){
  clearTimeout(reconnectTimer);
  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  ws = new WebSocket(`${proto}//${location.host}/ws`);
  ws.onopen = () => { document.getElementById('status').textContent = 'LINKED'; };
  ws.onclose = () => {
    document.getElementById('status').textContent = 'RECONNECTING...';
    reconnectTimer = setTimeout(checkAuthAndConnect, 1500);
  };
  ws.onmessage = (e) => render(JSON.parse(e.data));
}
function send(obj){ if(ws && ws.readyState === 1) ws.send(JSON.stringify(obj)); }
function render(s){
  const st = document.getElementById('status');
  st.textContent = s.IsRunning ? 'LIVE' : 'STANDBY';
  st.className = 'pill ' + (s.IsRunning ? 'live' : '');
  const bc = document.getElementById('btnConn');
  bc.textContent = s.IsRunning ? 'DISCONNECT' : 'CONNECT';
  bc.className = 'btn ' + (s.IsRunning ? 'on-green' : '');
  document.getElementById('btnMute').className = 'btn ' + (s.MuteOutput ? 'on-red' : '');
  document.getElementById('btnByp').className = 'btn ' + (s.MasterBypass ? 'on-amber' : '');
  document.getElementById('btnBleep').className = 'btn ' + (s.HoldToBleep ? 'on-red' : '');
  const pEl = document.getElementById('presets');
  pEl.innerHTML = '';
  (s.Presets || []).forEach(name => {
    const d = document.createElement('div');
    d.className = 'btn ' + (s.ActivePreset === name ? 'on-cyan' : '');
    d.textContent = name;
    d.onclick = () => send({action:'applyPreset', value:name});
    pEl.appendChild(d);
  });
  const sEl = document.getElementById('pads');
  sEl.innerHTML = '';
  (s.Pads || []).forEach((name, idx) => {
    const d = document.createElement('div');
    d.className = 'pad';
    d.textContent = name;
    d.onclick = () => send({action:'triggerPad', index:idx});
    sEl.appendChild(d);
  });
}
checkAuthAndConnect();
</script>
</body>
</html>
""";
}
