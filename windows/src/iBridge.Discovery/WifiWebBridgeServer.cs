using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using iBridge.Core.Models;
using iBridge.Protocol.Security;

namespace iBridge.Discovery;

public sealed record WebBridgeUploadEvent(
    string FileName,
    string StagingFilePath,
    long SizeBytes,
    string Sha256,
    DateTimeOffset LastModifiedUtc,
    DuplicatePolicy? OverrideDuplicatePolicy = null);

public sealed record WebBridgeDuplicateCheckItem(string FileName, long SizeBytes);

public sealed class WifiWebBridgeServer : IAsyncDisposable
{
    private readonly Func<WebBridgeUploadEvent, CancellationToken, Task> _onFileUploaded;
    private readonly Func<IReadOnlyList<(string Name, string FullPath, long Size)>> _sharedDownloadsProvider;
    private readonly Func<IReadOnlyList<WebBridgeDuplicateCheckItem>, IReadOnlyList<string>>? _duplicateChecker;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private int _failedPinAttempts;
    private DateTimeOffset _lockoutUntilUtc = DateTimeOffset.MinValue;

    public string Pin { get; private set; } = PairingCrypto.GenerateSixDigitPin();
    public int Port { get; private set; }
    public bool IsRunning => _listener is not null && _cts is { IsCancellationRequested: false };
    public string? ActiveUrl { get; private set; }

    public WifiWebBridgeServer(
        Func<WebBridgeUploadEvent, CancellationToken, Task> onFileUploaded,
        Func<IReadOnlyList<(string Name, string FullPath, long Size)>>? sharedDownloadsProvider = null,
        Func<IReadOnlyList<WebBridgeDuplicateCheckItem>, IReadOnlyList<string>>? duplicateChecker = null)
    {
        _onFileUploaded = onFileUploaded;
        _sharedDownloadsProvider = sharedDownloadsProvider ?? (() => []);
        _duplicateChecker = duplicateChecker;
    }

    public string Start(int preferredPort = 8787)
    {
        Stop();
        Pin = PairingCrypto.GenerateSixDigitPin();
        _failedPinAttempts = 0;
        _lockoutUntilUtc = DateTimeOffset.MinValue;
        _sessions.Clear();

        try
        {
            _listener = new TcpListener(IPAddress.Any, preferredPort);
            _listener.Start();
        }
        catch (SocketException)
        {
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
        }

        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        var lanIp = GetPrimaryLanIPv4() ?? "127.0.0.1";
        ActiveUrl = $"http://{lanIp}:{Port}/";

        _cts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        return ActiveUrl;
    }

    public void RotatePin()
    {
        Pin = PairingCrypto.GenerateSixDigitPin();
        _failedPinAttempts = 0;
        _sessions.Clear();
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        ActiveUrl = null;
        Port = 0;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var clientScope = client;
        client.NoDelay = true;
        await using var stream = client.GetStream();

        var (method, path, headers, leftover) = await ReadHttpRequestHeadAsync(stream, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(method)) return;

        if (method == "GET" && (path == "/" || path.StartsWith("/?", StringComparison.Ordinal)))
        {
            var html = BuildMobileWebUiHtml();
            await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), ct).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/api/auth")
        {
            if (DateTimeOffset.UtcNow < _lockoutUntilUtc)
            {
                await WriteJsonAsync(stream, 429, new { ok = false, error = "Too many wrong PINs. Wait 60 seconds." }, ct).ConfigureAwait(false);
                return;
            }

            var bodyBytes = await ReadExactBodyAsync(stream, headers, leftover, maxLen: 4096, ct).ConfigureAwait(false);
            string candidatePin = string.Empty;
            try
            {
                using var doc = JsonDocument.Parse(bodyBytes);
                if (doc.RootElement.TryGetProperty("pin", out var pinEl))
                {
                    candidatePin = pinEl.GetString()?.Trim() ?? string.Empty;
                }
            }
            catch { }

            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidatePin), Encoding.UTF8.GetBytes(Pin)))
            {
                var fails = Interlocked.Increment(ref _failedPinAttempts);
                if (fails >= 5)
                {
                    _lockoutUntilUtc = DateTimeOffset.UtcNow.AddSeconds(60);
                }
                await WriteJsonAsync(stream, 401, new { ok = false, error = "Incorrect PIN" }, ct).ConfigureAwait(false);
                return;
            }

            _failedPinAttempts = 0;
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            _sessions[token] = DateTimeOffset.UtcNow.AddHours(12);
            await WriteJsonAsync(stream, 200, new { ok = true, token }, ct).ConfigureAwait(false);
            return;
        }

        if (!IsAuthorized(headers, path, out _))
        {
            await WriteJsonAsync(stream, 401, new { ok = false, error = "Unauthorized. Enter PIN first." }, ct).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/api/check-duplicates")
        {
            var bodyBytes = await ReadExactBodyAsync(stream, headers, leftover, maxLen: 1024 * 1024, ct).ConfigureAwait(false);
            var checkItems = new List<WebBridgeDuplicateCheckItem>();
            try
            {
                using var doc = JsonDocument.Parse(bodyBytes);
                if (doc.RootElement.TryGetProperty("files", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        var nm = el.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        var sz = el.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var val) ? val : 0L;
                        if (!string.IsNullOrWhiteSpace(nm))
                            checkItems.Add(new WebBridgeDuplicateCheckItem(SafePathValidator.SanitizeFileName(nm), sz));
                    }
                }
            }
            catch { }

            var existing = _duplicateChecker?.Invoke(checkItems) ?? [];
            await WriteJsonAsync(stream, 200, new { ok = true, duplicates = existing }, ct).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/api/upload")
        {
            if (!headers.TryGetValue("content-length", out var lenStr) || !long.TryParse(lenStr, out var contentLength) || contentLength < 0)
            {
                await WriteJsonAsync(stream, 411, new { ok = false, error = "Content-Length required" }, ct).ConfigureAwait(false);
                return;
            }

            var encodedName = headers.GetValueOrDefault("x-file-name", "uploaded_file.bin");
            var rawName = Uri.UnescapeDataString(encodedName);
            var safeName = SafePathValidator.SanitizeFileName(rawName);

            DuplicatePolicy? dupOverride = null;
            if (headers.TryGetValue("x-duplicate-mode", out var dupHeader) &&
                dupHeader.Equals("keep_both", StringComparison.OrdinalIgnoreCase))
            {
                dupOverride = DuplicatePolicy.KeepBoth;
            }

            var mtime = DateTimeOffset.UtcNow;
            if (headers.TryGetValue("x-file-mtime", out var msStr) && long.TryParse(msStr, out var ms) && ms > 0)
            {
                try { mtime = DateTimeOffset.FromUnixTimeMilliseconds(ms); } catch { }
            }

            var stageDir = Path.Combine(Path.GetTempPath(), "iBridgeWebStage");
            Directory.CreateDirectory(stageDir);
            var stagePath = Path.Combine(stageDir, $"{Guid.NewGuid():N}_{safeName}");

            try
            {
                string sha;
                long written;
                (written, sha) = await StreamBodyToFileAsync(stream, leftover, contentLength, stagePath, ct).ConfigureAwait(false);

                await _onFileUploaded(new WebBridgeUploadEvent(safeName, stagePath, written, sha, mtime, dupOverride), ct).ConfigureAwait(false);
                await WriteJsonAsync(stream, 200, new { ok = true, filename = safeName, size = written, sha256 = sha }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(stream, 500, new { ok = false, error = ex.Message }, ct).ConfigureAwait(false);
            }
            finally
            {
                try { if (File.Exists(stagePath)) File.Delete(stagePath); } catch { }
            }
            return;
        }

        if (method == "GET" && path == "/api/files")
        {
            var list = _sharedDownloadsProvider().Select(f => new { name = f.Name, size = f.Size }).ToArray();
            await WriteJsonAsync(stream, 200, new { ok = true, files = list }, ct).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && path.StartsWith("/api/download?", StringComparison.Ordinal))
        {
            var reqName = ExtractQueryParam(path, "name");
            var match = _sharedDownloadsProvider().FirstOrDefault(f => string.Equals(f.Name, reqName, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(match.FullPath) || !File.Exists(match.FullPath))
            {
                await WriteJsonAsync(stream, 404, new { ok = false, error = "File not found" }, ct).ConfigureAwait(false);
                return;
            }

            var len = new FileInfo(match.FullPath).Length;
            var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"{SafePathValidator.SanitizeFileName(match.Name)}\"\r\nContent-Length: {len}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct).ConfigureAwait(false);
            await using var fs = new FileStream(match.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true);
            await fs.CopyToAsync(stream, 256 * 1024, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(stream, 404, new { ok = false, error = "Not found" }, ct).ConfigureAwait(false);
    }

    private bool IsAuthorized(Dictionary<string, string> headers, string path, out string? token)
    {
        token = headers.GetValueOrDefault("x-bridge-token") ?? ExtractQueryParam(path, "token");
        if (string.IsNullOrWhiteSpace(token)) return false;
        return _sessions.TryGetValue(token, out var exp) && DateTimeOffset.UtcNow <= exp;
    }

    private static string? ExtractQueryParam(string path, string key)
    {
        var qIdx = path.IndexOf('?');
        if (qIdx < 0) return null;
        var parts = path[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(part[(eq + 1)..]);
            }
        }
        return null;
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers, byte[] Leftover)> ReadHttpRequestHeadAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var buffer = new byte[16384];
        var filled = 0;
        var headerEnd = -1;

        while (filled < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), ct).ConfigureAwait(false);
            if (n == 0) break;
            filled += n;
            headerEnd = IndexOfCrLfCrLf(buffer.AsSpan(0, filled));
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return (string.Empty, string.Empty, new(), []);

        var headText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headText.Split("\r\n");
        var firstParts = lines[0].Split(' ', 3);
        if (firstParts.Length < 2) return (string.Empty, string.Empty, new(), []);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        var bodyStart = headerEnd + 4;
        var leftover = filled > bodyStart ? buffer.AsSpan(bodyStart, filled - bodyStart).ToArray() : [];
        return (firstParts[0].ToUpperInvariant(), firstParts[1], headers, leftover);
    }

    private static int IndexOfCrLfCrLf(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task<byte[]> ReadExactBodyAsync(
        Stream stream,
        Dictionary<string, string> headers,
        byte[] leftover,
        int maxLen,
        CancellationToken ct)
    {
        if (!headers.TryGetValue("content-length", out var lenStr) || !int.TryParse(lenStr, out var len) || len <= 0 || len > maxLen)
            return [];

        var buf = new byte[len];
        var copied = Math.Min(leftover.Length, len);
        leftover.AsSpan(0, copied).CopyTo(buf);

        while (copied < len)
        {
            var n = await stream.ReadAsync(buf.AsMemory(copied, len - copied), ct).ConfigureAwait(false);
            if (n == 0) break;
            copied += n;
        }
        return buf;
    }

    private static async Task<(long Written, string Sha256)> StreamBodyToFileAsync(
        Stream stream,
        byte[] leftover,
        long contentLength,
        string filePath,
        CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long remaining = contentLength;
        long total = 0;
        var buf = new byte[256 * 1024];

        await using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, buf.Length, useAsync: true);
        if (leftover.Length > 0)
        {
            var initial = (int)Math.Min(leftover.Length, remaining);
            await fs.WriteAsync(leftover.AsMemory(0, initial), ct).ConfigureAwait(false);
            sha.AppendData(leftover, 0, initial);
            remaining -= initial;
            total += initial;
        }

        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buf.Length, remaining);
            var n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("Connection closed before full upload completed.");
            await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            sha.AppendData(buf, 0, n);
            remaining -= n;
            total += n;
        }

        return (total, Convert.ToHexStringLower(sha.GetHashAndReset()));
    }

    private static Task WriteJsonAsync(Stream stream, int statusCode, object obj, CancellationToken ct) =>
        WriteResponseAsync(stream, statusCode, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(obj), ct);

    private static async Task WriteResponseAsync(Stream stream, int statusCode, string contentType, byte[] body, CancellationToken ct)
    {
        var statusText = statusCode switch { 200 => "OK", 401 => "Unauthorized", 404 => "Not Found", 429 => "Too Many Requests", _ => "Error" };
        var head = $"HTTP/1.1 {statusCode} {statusText}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static string? GetPrimaryLanIPv4()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            var props = ni.GetIPProperties();
            if (props.GatewayAddresses.Count == 0) continue;

            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                {
                    return ua.Address.ToString();
                }
            }
        }
        return null;
    }

    private static string BuildMobileWebUiHtml() => """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover" />
          <title>iBridge</title>
          <style>
            :root {
              --bg: #f2f2f7; --card: rgba(255,255,255,0.88); --card-solid: #ffffff;
              --text: #1c1c1e; --muted: #6e6e73; --sep: rgba(60,60,67,0.12);
              --blue: #007aff; --green: #34c759; --orange: #ff9500; --fill: rgba(118,118,128,0.12);
            }
            @media (prefers-color-scheme: dark) {
              :root {
                --bg: #000000; --card: rgba(28,28,30,0.86); --card-solid: #1c1c1e;
                --text: #ffffff; --muted: #98989d; --sep: rgba(255,255,255,0.14);
                --blue: #0a84ff; --green: #30d158; --orange: #ff9f0a; --fill: rgba(118,118,128,0.24);
              }
            }
            * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
            body {
              font-family: -apple-system, BlinkMacSystemFont, "SF Pro Display", "SF Pro Text", sans-serif;
              background: var(--bg); color: var(--text); margin: 0; padding: 20px 16px 40px;
              display: flex; justify-content: center;
            }
            .wrap { width: 100%; max-width: 460px; }
            .hero { text-align: center; padding: 12px 0 22px; }
            .app-icon {
              width: 64px; height: 64px; border-radius: 16px; margin: 0 auto 12px;
              background: linear-gradient(145deg, #0a84ff, #5e5ce6);
              display: flex; align-items: center; justify-content: center;
              box-shadow: 0 10px 24px rgba(0,122,255,0.28);
            }
            h1 { margin: 0; font-size: 28px; font-weight: 700; letter-spacing: -0.5px; }
            .sub { margin: 6px 0 0; font-size: 14px; color: var(--muted); }
            .card {
              background: var(--card); -webkit-backdrop-filter: blur(22px); backdrop-filter: blur(22px);
              border: 0.5px solid var(--sep); border-radius: 20px; padding: 20px;
              box-shadow: 0 8px 30px rgba(0,0,0,0.06); margin-bottom: 16px;
            }
            .label { font-size: 12px; font-weight: 600; text-transform: uppercase; letter-spacing: 0.6px; color: var(--muted); margin-bottom: 8px; }
            input[type=tel] {
              width: 100%; background: var(--fill); color: var(--text); border: none; border-radius: 14px;
              padding: 15px; font-size: 28px; font-weight: 700; text-align: center; letter-spacing: 8px;
              font-variant-numeric: tabular-nums; outline: none;
            }
            .btn {
              width: 100%; border: none; border-radius: 14px; padding: 15px 18px;
              font-size: 16px; font-weight: 600; cursor: pointer; margin-top: 12px;
              display: flex; align-items: center; justify-content: center; gap: 8px;
              transition: transform 0.12s ease, opacity 0.15s ease;
            }
            .btn:active { transform: scale(0.98); opacity: 0.88; }
            .btn-primary { background: var(--blue); color: #fff; }
            .btn-secondary { background: var(--fill); color: var(--text); }
            .btn-ghost { background: transparent; color: var(--blue); margin-top: 6px; padding: 10px; }
            .pill {
              display: inline-flex; align-items: center; gap: 6px; padding: 5px 11px;
              border-radius: 99px; background: rgba(52,199,89,0.14); color: var(--green);
              font-size: 12px; font-weight: 600; margin-bottom: 12px;
            }
            .dot { width: 7px; height: 7px; border-radius: 50%; background: var(--green); }
            .prog-track { width: 100%; height: 8px; background: var(--fill); border-radius: 99px; overflow: hidden; margin-top: 14px; }
            .prog-fill { height: 100%; width: 0%; background: var(--blue); border-radius: 99px; transition: width 0.15s ease; }
            .status { font-size: 13px; color: var(--muted); margin-top: 10px; line-height: 1.45; }
            .hidden { display: none !important; }
            .modal-backdrop {
              position: fixed; inset: 0; background: rgba(0,0,0,0.45);
              -webkit-backdrop-filter: blur(8px); backdrop-filter: blur(8px);
              display: flex; align-items: flex-end; justify-content: center; padding: 16px; z-index: 99;
            }
            @media (min-width: 520px) { .modal-backdrop { align-items: center; } }
            .modal-sheet {
              width: 100%; max-width: 440px; background: var(--card-solid);
              border-radius: 24px; padding: 22px; box-shadow: 0 20px 50px rgba(0,0,0,0.3);
            }
            .dup-list {
              max-height: 180px; overflow-y: auto; background: var(--fill); border-radius: 12px;
              padding: 10px 12px; margin: 12px 0; font-size: 13px; line-height: 1.6;
            }
          </style>
        </head>
        <body>
          <div class="wrap">
            <div class="hero">
              <div class="app-icon">
                <svg width="32" height="32" viewBox="0 0 24 24" fill="none" stroke="#fff" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                  <path d="M5 12.55a11 11 0 0 1 14.08 0"/><path d="M1.42 9a16 16 0 0 1 21.16 0"/>
                  <path d="M8.53 16.11a6 6 0 0 1 6.95 0"/><line x1="12" y1="20" x2="12.01" y2="20"/>
                </svg>
              </div>
              <h1>iBridge</h1>
              <p class="sub">Local Wi-Fi Transfer • Zero Cable • Original Quality</p>
            </div>

            <div id="authBox" class="card">
              <div class="label">One-Time Pairing PIN</div>
              <input id="pin" type="tel" inputmode="numeric" maxlength="6" placeholder="••••••" />
              <button class="btn btn-primary" onclick="login()">Connect to Windows PC</button>
              <div id="authErr" class="status"></div>
            </div>

            <div id="appBox" class="card hidden">
              <div class="pill"><span class="dot"></span>Connected over Local Wi-Fi</div>
              <div class="label">Send from iPhone to PC</div>
              <input id="mediaInput" type="file" accept="image/*,video/*" multiple class="hidden" onchange="prepareUpload(this.files)" />
              <input id="filesInput" type="file" multiple class="hidden" onchange="prepareUpload(this.files)" />
              <button class="btn btn-primary" onclick="document.getElementById('mediaInput').click()">Photos &amp; Videos</button>
              <button class="btn btn-secondary" onclick="document.getElementById('filesInput').click()">Files (On My iPhone, Chrome, PDF, Word)</button>
              <div id="progWrap" class="prog-track hidden"><div id="progFill" class="prog-fill"></div></div>
              <div id="status" class="status">Select photos, videos, or documents to transfer at full Wi-Fi speed.</div>
            </div>
          </div>

          <div id="dupModal" class="modal-backdrop hidden">
            <div class="modal-sheet">
              <h2 id="dupTitle" style="margin:0 0 6px;font-size:19px">Already Transferred</h2>
              <p id="dupDesc" class="sub" style="margin:0"></p>
              <div id="dupList" class="dup-list"></div>
              <button class="btn btn-primary" onclick="resolveDup('skip')">Skip Existing &amp; Send New Only</button>
              <button class="btn btn-secondary" onclick="resolveDup('keep_both')">Send All Anyway (Keep Both)</button>
              <button class="btn btn-ghost" onclick="resolveDup('cancel')">Cancel</button>
            </div>
          </div>

          <script>
            let token = "";
            let pendingDupResolve = null;

            async function login() {
              const pin = document.getElementById("pin").value.trim();
              const res = await fetch("/api/auth", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ pin }) });
              const data = await res.json();
              if (!data.ok) { document.getElementById("authErr").textContent = data.error || "Incorrect PIN"; return; }
              token = data.token;
              document.getElementById("authBox").classList.add("hidden");
              document.getElementById("appBox").classList.remove("hidden");
            }

            function askDuplicateChoice(dupNames) {
              return new Promise(resolve => {
                pendingDupResolve = resolve;
                document.getElementById("dupTitle").textContent =
                  dupNames.length === 1 ? "1 file was already transferred" : `${dupNames.length} files were already transferred`;
                document.getElementById("dupDesc").textContent =
                  "These files already exist on your PC from an earlier transfer. How would you like to proceed?";
                document.getElementById("dupList").innerHTML = dupNames.map(n => `• ${n.replace(/</g, "&lt;")}`).join("<br>");
                document.getElementById("dupModal").classList.remove("hidden");
              });
            }

            function resolveDup(choice) {
              document.getElementById("dupModal").classList.add("hidden");
              if (pendingDupResolve) { const r = pendingDupResolve; pendingDupResolve = null; r(choice); }
            }

            async function prepareUpload(fileList) {
              let files = Array.from(fileList || []);
              if (!files.length) return;
              const status = document.getElementById("status");
              status.textContent = "Checking for previously transferred files...";

              let dupMode = "normal";
              try {
                const checkResp = await fetch("/api/check-duplicates", {
                  method: "POST",
                  headers: { "Content-Type": "application/json", "X-Bridge-Token": token },
                  body: JSON.stringify({ files: files.map(f => ({ name: f.name, size: f.size })) })
                });
                const checkData = await checkResp.json();
                const dups = checkData.duplicates || [];
                if (dups.length > 0) {
                  const choice = await askDuplicateChoice(dups);
                  if (choice === "cancel") { status.textContent = "Transfer cancelled."; return; }
                  if (choice === "skip") {
                    const dupSet = new Set(dups.map(d => d.toLowerCase()));
                    files = files.filter(f => !dupSet.has(f.name.toLowerCase()));
                    if (!files.length) { status.textContent = "All selected files were already on your PC — nothing new to send."; return; }
                  } else if (choice === "keep_both") {
                    dupMode = "keep_both";
                  }
                }
              } catch {}

              const progWrap = document.getElementById("progWrap");
              const progFill = document.getElementById("progFill");
              progWrap.classList.remove("hidden");
              progFill.style.background = "var(--blue)";

              for (let i = 0; i < files.length; i++) {
                const f = files[i];
                status.textContent = `Sending ${i + 1} of ${files.length}: ${f.name}...`;
                await new Promise((resolve, reject) => {
                  const xhr = new XMLHttpRequest();
                  xhr.open("POST", "/api/upload", true);
                  xhr.setRequestHeader("X-Bridge-Token", token);
                  xhr.setRequestHeader("X-File-Name", encodeURIComponent(f.name));
                  xhr.setRequestHeader("X-File-Mtime", String(f.lastModified || Date.now()));
                  if (dupMode === "keep_both") xhr.setRequestHeader("X-Duplicate-Mode", "keep_both");
                  xhr.upload.onprogress = e => {
                    if (e.lengthComputable) progFill.style.width = (((i + e.loaded / e.total) / files.length) * 100).toFixed(1) + "%";
                  };
                  xhr.onload = () => xhr.status === 200 ? resolve() : reject(new Error(xhr.responseText));
                  xhr.onerror = () => reject(new Error("Network error"));
                  xhr.send(f);
                });
              }
              progFill.style.width = "100%";
              progFill.style.background = "var(--green)";
              status.textContent = `Done! Sent ${files.length} file(s) safely to your Windows PC.`;
            }
          </script>
        </body>
        </html>
        """;

    public ValueTask DisposeAsync()
    {
        Stop();
        _cts?.Dispose();
        return ValueTask.CompletedTask;
    }
}
