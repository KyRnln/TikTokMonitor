using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TikTokMonitor.Models;
using Windows.Security.Cryptography.DataProtection;

namespace TikTokMonitor.Services;

public sealed class McpUnauthorizedException : Exception
{
    public McpUnauthorizedException(string message) : base(message) { }
}

/// <summary>
/// Built-in TikTok Business MCP client with native OAuth 2.1 + PKCE,
/// DPAPI-encrypted refresh token persistence, and direct HTTPS communication
/// with https://business-api.tiktok.com/open_mcp/tt-ads-mcp-flat.
/// </summary>
public sealed class McpTikTokDataService : ITikTokDataService, IDisposable
{
    public const string OfficialMcpEndpoint = "https://business-api.tiktok.com/open_mcp/tt-ads-mcp-flat";
    private const string AuthorizationEndpoint = "https://business-api.tiktok.com/portal/mcp-tt4b-authorize";
    private const string TokenEndpoint = "https://business-api.tiktok.com/open_mcp/tt-ads-mcp-flat/oauth/token";
    private const string RegistrationEndpoint = "https://business-api.tiktok.com/open_mcp/tt-ads-mcp-flat/oauth/register";
    private const string OAuthScope = "mcp:tt4b";

    private static readonly string TokenFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TikTokMonitor", "oauth.dat");

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _authFlowLock = new(1, 1);
    private readonly SemaphoreSlim _rpcGate = new(2, 2);

    private string? _clientId;
    private string? _registeredRedirectUri;
    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;
    private bool _loadedFromDisk;

    private string? _sessionId;
    private int _rpcId = 1;

    private List<AdvertiserSummary>? _cachedAdvertisers;
    private string? _cachedStoreAdvId;
    private List<StoreSummary>? _cachedStores;
    private DateTimeOffset _cacheTime = DateTimeOffset.MinValue;

    public void InvalidateAccountCache()
    {
        _cachedAdvertisers = null;
        _cachedStores = null;
        _cachedStoreAdvId = null;
        _cacheTime = DateTimeOffset.MinValue;
    }

    public async Task<McpAuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var token = await GetValidAccessTokenAsync(cancellationToken);
            int remaining = token != null
                ? Math.Max(0, (int)Math.Round((_expiresAt - DateTimeOffset.UtcNow).TotalSeconds))
                : 0;
            return new McpAuthStatus(
                IsAuthorized: token != null,
                ExpiresInSeconds: remaining,
                HasRefreshToken: !string.IsNullOrEmpty(_refreshToken),
                OfficialEndpoint: OfficialMcpEndpoint,
                ErrorMessage: token != null ? null : "尚未授权 TikTok 广告账户");
        }
        catch (Exception ex)
        {
            return new McpAuthStatus(false, 0, !string.IsNullOrEmpty(_refreshToken), OfficialMcpEndpoint, ex.Message);
        }
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            _accessToken = null;
            _refreshToken = null;
            _expiresAt = DateTimeOffset.MinValue;
            _sessionId = null;
            _loadedFromDisk = true;
            InvalidateAccountCache();
            if (File.Exists(TokenFilePath))
                File.Delete(TokenFilePath);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<bool> AuthorizeInteractiveAsync(CancellationToken cancellationToken = default)
    {
        if (!await _authFlowLock.WaitAsync(0, cancellationToken))
        {
            // Another authorization flow is already active
            return false;
        }

        HttpListener? listener = null;
        try
        {
            await EnsureLoadedFromDiskAsync();

            int port = PickAvailablePort(3318);
            string redirectUri = $"http://127.0.0.1:{port}/auth/callback";

            listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            string clientId = await EnsureRegisteredClientAsync(redirectUri, cancellationToken);
            var (codeVerifier, codeChallenge) = GeneratePkce();
            string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

            var authUrl = BuildAuthorizeUrl(clientId, redirectUri, codeChallenge, state);
            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(5));

            while (!timeoutCts.Token.IsCancellationRequested)
            {
                var ctxTask = listener.GetContextAsync();
                var completed = await Task.WhenAny(ctxTask, Task.Delay(Timeout.Infinite, timeoutCts.Token));
                if (completed != ctxTask)
                    throw new OperationCanceledException("OAuth 授权等待超时，请重试。", timeoutCts.Token);

                var ctx = await ctxTask;
                var reqPath = ctx.Request.Url?.AbsolutePath ?? "/";

                if (!string.Equals(reqPath, "/auth/callback", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteHtmlResponseAsync(ctx.Response, 404, "Not Found", "<h3>无效路径</h3>");
                    continue;
                }

                string? error = ctx.Request.QueryString["error"];
                string? code = ctx.Request.QueryString["code"];
                string? returnedState = ctx.Request.QueryString["state"];

                if (!string.IsNullOrEmpty(error))
                {
                    await WriteHtmlResponseAsync(ctx.Response, 400, "TikTok 授权未完成",
                        RenderResultHtml(false, $"授权被取消或失败：{WebUtility.HtmlEncode(error)}"));
                    return false;
                }

                if (string.IsNullOrEmpty(code) || !string.Equals(returnedState, state, StringComparison.Ordinal))
                {
                    await WriteHtmlResponseAsync(ctx.Response, 400, "授权参数无效",
                        RenderResultHtml(false, "回调缺少授权码或 state 校验失败，请返回 TikTokMonitor 重试。"));
                    return false;
                }

                try
                {
                    await ExchangeCodeForTokensAsync(clientId, redirectUri, code, codeVerifier, cancellationToken);
                    InvalidateAccountCache();
                    _sessionId = null;

                    await WriteHtmlResponseAsync(ctx.Response, 200, "TikTok 授权成功",
                        RenderResultHtml(true, "已成功连接 TikTok for Business 官方 MCP，可以关闭此页面返回 TikTokMonitor。"));
                    return true;
                }
                catch (Exception ex)
                {
                    await WriteHtmlResponseAsync(ctx.Response, 500, "Token 交换失败",
                        RenderResultHtml(false, WebUtility.HtmlEncode(ex.Message)));
                    throw;
                }
            }

            return false;
        }
        finally
        {
            try { listener?.Stop(); listener?.Close(); } catch { }
            _authFlowLock.Release();
        }
    }

    private static int PickAvailablePort(int preferredPort)
    {
        for (int p = preferredPort; p <= preferredPort + 12; p++)
        {
            try
            {
                using var l = new TcpListener(IPAddress.Loopback, p);
                l.Start();
                l.Stop();
                return p;
            }
            catch { }
        }
        using var ephemeral = new TcpListener(IPAddress.Loopback, 0);
        ephemeral.Start();
        int freePort = ((IPEndPoint)ephemeral.LocalEndpoint).Port;
        ephemeral.Stop();
        return freePort;
    }

    private async Task<string> EnsureRegisteredClientAsync(string redirectUri, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_clientId) && string.Equals(_registeredRedirectUri, redirectUri, StringComparison.Ordinal))
            return _clientId;

        var payload = new JsonObject
        {
            ["client_name"] = "TikTokMonitor-Desktop",
            ["redirect_uris"] = new JsonArray { redirectUri }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, RegistrationEndpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using var resp = await _http.SendAsync(req, cancellationToken);
        string body = await resp.Content.ReadAsStringAsync(cancellationToken);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"OAuth 动态客户端注册失败 ({(int)resp.StatusCode}): {Truncate(body, 160)}");

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("client_id", out var cidEl) || string.IsNullOrWhiteSpace(cidEl.GetString()))
            throw new InvalidOperationException("OAuth 注册响应缺少 client_id。");

        _clientId = cidEl.GetString()!;
        _registeredRedirectUri = redirectUri;
        return _clientId;
    }

    private static (string CodeVerifier, string CodeChallenge) GeneratePkce()
    {
        var verifierBytes = RandomNumberGenerator.GetBytes(32);
        string verifier = Base64UrlEncode(verifierBytes);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        string challenge = Base64UrlEncode(hash);
        return (verifier, challenge);
    }

    private static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string BuildAuthorizeUrl(string clientId, string redirectUri, string codeChallenge, string state)
    {
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = OAuthScope,
            ["resource"] = OfficialMcpEndpoint,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state
        };
        var qs = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return $"{AuthorizationEndpoint}?{qs}";
    }

    private async Task ExchangeCodeForTokensAsync(
        string clientId, string redirectUri, string code, string codeVerifier, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
            ["resource"] = OfficialMcpEndpoint
        });

        using var resp = await _http.PostAsync(TokenEndpoint, content, cancellationToken);
        string body = await resp.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (!resp.IsSuccessStatusCode || root.TryGetProperty("error", out _) ||
            !root.TryGetProperty("access_token", out var atEl) || string.IsNullOrEmpty(atEl.GetString()))
        {
            string errDesc = root.TryGetProperty("error_description", out var ed) ? (ed.GetString() ?? body) : body;
            throw new InvalidOperationException($"Token 交换失败 ({(int)resp.StatusCode}): {Truncate(errDesc, 160)}");
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            _clientId = clientId;
            _registeredRedirectUri = redirectUri;
            _accessToken = atEl.GetString();
            _refreshToken = root.TryGetProperty("refresh_token", out var rtEl) ? rtEl.GetString() : _refreshToken;
            int expiresIn = root.TryGetProperty("expires_in", out var eiEl) && eiEl.TryGetInt32(out int ei) ? ei : 3600;
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            await PersistAuthLockedAsync();
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string?> GetValidAccessTokenAsync(CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!_loadedFromDisk)
                await LoadAuthLockedAsync();

            if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _expiresAt.AddSeconds(-60))
                return _accessToken;

            if (!string.IsNullOrEmpty(_refreshToken) && !string.IsNullOrEmpty(_clientId))
            {
                bool refreshed = await RefreshTokensLockedAsync(cancellationToken);
                if (refreshed && !string.IsNullOrEmpty(_accessToken))
                    return _accessToken;
            }

            if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _expiresAt)
                return _accessToken;

            return null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<bool> RefreshTokensLockedAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_refreshToken) || string.IsNullOrEmpty(_clientId))
            return false;

        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = _clientId,
                ["refresh_token"] = _refreshToken
            });

            using var resp = await _http.PostAsync(TokenEndpoint, content, cancellationToken);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken);
            if (!resp.IsSuccessStatusCode) return false;

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("access_token", out var atEl) || string.IsNullOrEmpty(atEl.GetString()))
                return false;

            _accessToken = atEl.GetString();
            if (root.TryGetProperty("refresh_token", out var rtEl) && !string.IsNullOrEmpty(rtEl.GetString()))
                _refreshToken = rtEl.GetString();
            int expiresIn = root.TryGetProperty("expires_in", out var eiEl) && eiEl.TryGetInt32(out int ei) ? ei : 3600;
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);

            await PersistAuthLockedAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task EnsureLoadedFromDiskAsync()
    {
        await _tokenLock.WaitAsync();
        try
        {
            if (!_loadedFromDisk)
                await LoadAuthLockedAsync();
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task LoadAuthLockedAsync()
    {
        _loadedFromDisk = true;
        try
        {
            if (!File.Exists(TokenFilePath)) return;
            byte[] cipherBytes = await File.ReadAllBytesAsync(TokenFilePath);
            var provider = new DataProtectionProvider();
            var plainBuf = await provider.UnprotectAsync(cipherBytes.AsBuffer());
            string json = Encoding.UTF8.GetString(plainBuf.ToArray());
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            _clientId = GetStr(root, "clientId");
            _registeredRedirectUri = GetStr(root, "redirectUri");
            _refreshToken = GetStr(root, "refreshToken");
        }
        catch
        {
            // Ignore corrupted or inaccessible credential cache
        }
    }

    private async Task PersistAuthLockedAsync()
    {
        if (string.IsNullOrEmpty(_clientId) || string.IsNullOrEmpty(_refreshToken)) return;
        try
        {
            string? dir = Path.GetDirectoryName(TokenFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var payload = new JsonObject
            {
                ["clientId"] = _clientId,
                ["redirectUri"] = _registeredRedirectUri ?? "",
                ["refreshToken"] = _refreshToken
            };
            byte[] plainBytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
            var provider = new DataProtectionProvider("LOCAL=user");
            var cipherBuf = await provider.ProtectAsync(plainBytes.AsBuffer());
            await File.WriteAllBytesAsync(TokenFilePath, cipherBuf.ToArray());
        }
        catch { }
    }

    private async Task EnsureInitializedAsync(string accessToken, CancellationToken cancellationToken)
    {
        if (_sessionId != null) return;

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_sessionId != null) return;

            var initParams = new JsonObject
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "TikTokMonitor",
                    ["version"] = "2.2.0"
                }
            };

            var (doc, sid) = await SendRpcRawAsync("initialize", initParams, accessToken, null, cancellationToken);
            doc.Dispose();
            _sessionId = sid ?? string.Empty;

            try
            {
                using var notifReq = new HttpRequestMessage(HttpMethod.Post, OfficialMcpEndpoint);
                notifReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                notifReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                notifReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                if (!string.IsNullOrEmpty(_sessionId))
                    notifReq.Headers.TryAddWithoutValidation("mcp-session-id", _sessionId);
                notifReq.Content = new StringContent(
                    "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
                    Encoding.UTF8, "application/json");
                using var _ = await _http.SendAsync(notifReq, cancellationToken);
            }
            catch { }
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<(JsonDocument Doc, string? SessionId)> SendRpcRawAsync(
        string method, JsonNode? parameters, string accessToken, string? sessionId, CancellationToken cancellationToken)
    {
        int id = Interlocked.Increment(ref _rpcId);
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (parameters != null) payload["params"] = parameters;

        using var req = new HttpRequestMessage(HttpMethod.Post, OfficialMcpEndpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(sessionId))
            req.Headers.TryAddWithoutValidation("mcp-session-id", sessionId);
        req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, cancellationToken);
        string? returnedSid = null;
        if (resp.Headers.TryGetValues("mcp-session-id", out var sidVals))
            returnedSid = sidVals.FirstOrDefault();

        string bodyText = await resp.Content.ReadAsStringAsync(cancellationToken);

        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw new McpUnauthorizedException("TikTok 授权已失效或尚未授权，请点击“授权 TikTok”重新登录。");

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"官方 MCP 请求失败 (HTTP {(int)resp.StatusCode}): {Truncate(bodyText, 160)}");

        string jsonPayload = ExtractJsonFromMcpResponse(bodyText, resp.Content.Headers.ContentType?.MediaType);
        return (JsonDocument.Parse(jsonPayload), returnedSid ?? sessionId);
    }

    private static string ExtractJsonFromMcpResponse(string raw, string? mediaType)
    {
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase) ||
            raw.TrimStart().StartsWith("event:", StringComparison.OrdinalIgnoreCase) ||
            raw.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            string? lastData = null;
            using var reader = new StringReader(raw);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var d = line.Substring(5).Trim();
                    if (d.StartsWith("{")) lastData = d;
                }
            }
            if (!string.IsNullOrEmpty(lastData)) return lastData;
        }
        return raw;
    }

    private async Task<JsonElement> CallToolAsync(string toolName, JsonObject? args, CancellationToken cancellationToken)
    {
        string? token = await GetValidAccessTokenAsync(cancellationToken);
        if (string.IsNullOrEmpty(token))
            throw new McpUnauthorizedException("尚未授权 TikTok 广告账户，请点击“授权 TikTok”完成登录。");

        await EnsureInitializedAsync(token, cancellationToken);

        var rpcParams = new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = args ?? new JsonObject()
        };

        JsonDocument doc;
        await _rpcGate.WaitAsync(cancellationToken);
        try
        {
            string? usedSessionId = _sessionId;
            try
            {
                (doc, _) = await SendRpcRawAsync("tools/call", rpcParams, token, usedSessionId, cancellationToken);
            }
            catch (McpUnauthorizedException)
            {
                // Try one refresh in case upstream revoked/rotated access token
                await _tokenLock.WaitAsync(cancellationToken);
                bool refreshed;
                try
                {
                    _accessToken = null;
                    refreshed = await RefreshTokensLockedAsync(cancellationToken);
                    token = _accessToken;
                }
                finally { _tokenLock.Release(); }

                if (!refreshed || string.IsNullOrEmpty(token)) throw;
                _sessionId = null;
                await EnsureInitializedAsync(token, cancellationToken);
                (doc, _) = await SendRpcRawAsync("tools/call", rpcParams, token, _sessionId, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                await Task.Delay(300, cancellationToken);
                if (string.Equals(_sessionId, usedSessionId, StringComparison.Ordinal))
                    _sessionId = null;
                await EnsureInitializedAsync(token, cancellationToken);
                (doc, _) = await SendRpcRawAsync("tools/call", rpcParams, token, _sessionId, cancellationToken);
            }
        }
        finally
        {
            _rpcGate.Release();
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var rpcErr))
            {
                string msg = rpcErr.TryGetProperty("message", out var m) ? m.GetString() ?? "未知 RPC 错误" : "未知 RPC 错误";
                throw new InvalidOperationException($"MCP 错误 ({toolName}): {msg}");
            }

            if (!root.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array ||
                content.GetArrayLength() == 0)
            {
                throw new InvalidOperationException($"MCP 工具 {toolName} 返回格式异常");
            }

            string innerText = content[0].TryGetProperty("text", out var txt) ? txt.GetString() ?? "{}" : "{}";
            if (result.TryGetProperty("isError", out var errFlag) && errFlag.GetBoolean())
                throw new InvalidOperationException($"{toolName}: {Truncate(innerText, 200)}");

            using var innerDoc = JsonDocument.Parse(innerText);
            var innerRoot = innerDoc.RootElement.Clone();
            if (innerRoot.TryGetProperty("code", out var codeEl) && codeEl.TryGetInt32(out int code) && code != 0)
            {
                string apiMsg = innerRoot.TryGetProperty("message", out var am) ? am.GetString() ?? $"code={code}" : $"code={code}";
                throw new InvalidOperationException($"TikTok API ({toolName}): {apiMsg}");
            }

            return innerRoot.TryGetProperty("data", out var dataEl) ? dataEl.Clone() : innerRoot;
        }
    }

    public async Task<(IReadOnlyList<AdvertiserSummary> Advertisers, IReadOnlyList<StoreSummary> Stores)> DiscoverAccountsAsync(
        string? advertiserId = null, bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        if (forceRefresh) InvalidateAccountCache();

        bool cacheValid = _cachedAdvertisers != null && (DateTimeOffset.Now - _cacheTime) < TimeSpan.FromMinutes(10);
        if (!cacheValid)
        {
            var advData = await CallToolAsync("auth_advertiser_get", null, cancellationToken);
            var ids = new List<string>();
            var fallbackNames = new Dictionary<string, string>();
            if (advData.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    string id = GetStr(item, "advertiser_id");
                    if (!string.IsNullOrEmpty(id))
                    {
                        ids.Add(id);
                        fallbackNames[id] = GetStr(item, "advertiser_name");
                    }
                }
            }

            var advList = new List<AdvertiserSummary>();
            if (ids.Count > 0)
            {
                var idsArr = new JsonArray();
                foreach (var id in ids.Take(20)) idsArr.Add(id);
                var infoData = await CallToolAsync("advertiser_info_get", new JsonObject { ["advertiser_ids"] = idsArr }, cancellationToken);
                if (infoData.TryGetProperty("list", out var infoList) && infoList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in infoList.EnumerateArray())
                    {
                        string id = GetStr(item, "advertiser_id");
                        string name = GetStr(item, "name");
                        if (string.IsNullOrEmpty(name) && fallbackNames.TryGetValue(id, out var fn)) name = fn;
                        advList.Add(new AdvertiserSummary(
                            id,
                            name,
                            GetStr(item, "currency", "USD"),
                            GetStr(item, "timezone", "Asia/Shanghai"),
                            GetDecimal(item, "balance"),
                            GetStr(item, "status", "STATUS_ENABLE")));
                    }
                }
            }

            _cachedAdvertisers = advList;
            _cacheTime = DateTimeOffset.Now;
            _cachedStores = null;
        }

        string targetAdvId = !string.IsNullOrEmpty(advertiserId)
            ? advertiserId
            : (!string.IsNullOrEmpty(AppSettings.Current.SelectedAdvertiserId)
                ? AppSettings.Current.SelectedAdvertiserId
                : _cachedAdvertisers!.FirstOrDefault()?.AdvertiserId ?? "");

        if (string.IsNullOrEmpty(targetAdvId))
            return (_cachedAdvertisers ?? new List<AdvertiserSummary>(), Array.Empty<StoreSummary>());

        if (_cachedStores == null || !string.Equals(_cachedStoreAdvId, targetAdvId, StringComparison.Ordinal))
        {
            var storeMap = new Dictionary<string, StoreSummary>(StringComparer.Ordinal);
            try
            {
                var gmvStoreData = await CallToolAsync("gmv_max_store_list_get", new JsonObject { ["advertiser_id"] = targetAdvId }, cancellationToken);
                if (gmvStoreData.TryGetProperty("store_list", out var sList) && sList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in sList.EnumerateArray())
                    {
                        string sid = GetStr(item, "store_id");
                        if (string.IsNullOrEmpty(sid)) continue;
                        storeMap[sid] = new StoreSummary(
                            sid,
                            GetStr(item, "store_name"),
                            GetStr(item, "store_code"),
                            item.TryGetProperty("is_gmv_max_available", out var av) && av.ValueKind == JsonValueKind.True,
                            ReadStringArray(item, "targeting_region_codes"));
                    }
                }
            }
            catch { }

            try
            {
                var storeListData = await CallToolAsync("store_list_get", new JsonObject { ["advertiser_id"] = targetAdvId }, cancellationToken);
                if (storeListData.TryGetProperty("stores", out var storesArr) && storesArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in storesArr.EnumerateArray())
                    {
                        string sid = GetStr(item, "store_id");
                        if (string.IsNullOrEmpty(sid) || storeMap.ContainsKey(sid)) continue;
                        storeMap[sid] = new StoreSummary(
                            sid,
                            GetStr(item, "store_name"),
                            GetStr(item, "store_code"),
                            false,
                            ReadStringArray(item, "targeting_region_codes"));
                    }
                }
            }
            catch { }

            _cachedStores = storeMap.Values
                .OrderByDescending(s => s.IsGmvMaxAvailable)
                .ThenBy(s => s.StoreName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _cachedStoreAdvId = targetAdvId;
        }

        return (_cachedAdvertisers!, _cachedStores);
    }

    public async Task<TodayMetrics> GetTodayAsync(CancellationToken cancellationToken = default)
    {
        var (advertisers, stores) = await DiscoverAccountsAsync(null, false, cancellationToken);
        var adv = advertisers.FirstOrDefault(a => a.AdvertiserId == AppSettings.Current.SelectedAdvertiserId)
                  ?? advertisers.FirstOrDefault()
                  ?? throw new InvalidOperationException("当前授权下未找到任何 TikTok 广告账户。");

        var gmvMaxStores = stores.Where(s => s.IsGmvMaxAvailable).ToList();
        string configuredStoreId = AppSettings.Current.SelectedStoreId;

        bool aggregateAllStores = string.Equals(configuredStoreId, AppSettings.AllStoresId, StringComparison.Ordinal) && gmvMaxStores.Count > 1;
        List<StoreSummary> targetStores;
        string activeStoreId;
        string activeStoreName;

        if (aggregateAllStores)
        {
            targetStores = gmvMaxStores;
            activeStoreId = AppSettings.AllStoresId;
            activeStoreName = $"全部店铺 ({gmvMaxStores.Count}家)";
        }
        else
        {
            var single = gmvMaxStores.FirstOrDefault(s => s.StoreId == configuredStoreId)
                         ?? stores.FirstOrDefault(s => s.StoreId == configuredStoreId)
                         ?? gmvMaxStores.FirstOrDefault()
                         ?? stores.FirstOrDefault();
            targetStores = single is { IsGmvMaxAvailable: true } ? new List<StoreSummary> { single } : new List<StoreSummary>();
            activeStoreId = single?.StoreId ?? "";
            activeStoreName = single?.StoreName ?? "";
        }

        var nowInTz = GetNowInTimezone(adv.Timezone);
        DateOnly today = DateOnly.FromDateTime(nowInTz);
        int currentHour = nowInTz.Hour;
        string dateStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        decimal spend = 0m;
        decimal netCost = 0m;
        decimal revenue = 0m;
        int orders = 0;
        decimal? reportedRoi = null;
        decimal? reportedCpo = null;
        int clicks = 0;
        var campaigns = new List<CampaignMetric>();
        var hourlySeries = new List<HourlyMetric>();

        if (targetStores.Count > 0)
        {
            var results = new List<(StoreSummary Store, (decimal Spend, decimal NetCost, decimal Revenue, int Orders, decimal? ReportedRoi, decimal? ReportedCpo, List<CampaignMetric> Campaigns, List<HourlyMetric> HourlySeries) Metrics)>();
            Exception? lastStoreError = null;

            // Request each store sequentially (one by one) and aggregate locally,
            // avoiding concurrent MCP multi-store bursts and isolating per-store failures.
            for (int i = 0; i < targetStores.Count; i++)
            {
                if (i > 0)
                    await Task.Delay(100, cancellationToken);

                try
                {
                    var storeResult = await FetchStoreMetricsAsync(adv.AdvertiserId, targetStores[i], dateStr, currentHour, cancellationToken);
                    results.Add((targetStores[i], storeResult));
                }
                catch (OperationCanceledException) { throw; }
                catch (McpUnauthorizedException) { throw; }
                catch (Exception ex) when (targetStores.Count > 1)
                {
                    lastStoreError = ex;
                }
            }

            if (results.Count == 0 && lastStoreError != null)
                throw lastStoreError;

            foreach (var (_, r) in results)
            {
                spend += r.Spend;
                netCost += r.NetCost;
                revenue += r.Revenue;
                orders += r.Orders;
            }

            if (targetStores.Count == 1 && results.Count == 1)
            {
                var r = results[0].Metrics;
                reportedRoi = r.ReportedRoi;
                reportedCpo = r.ReportedCpo;
                hourlySeries = r.HourlySeries;
                campaigns.AddRange(r.Campaigns);
            }
            else if (results.Count > 0)
            {
                if (aggregateAllStores)
                {
                    activeStoreName = results.Count < targetStores.Count
                        ? $"全部店铺 ({results.Count}/{targetStores.Count}家)"
                        : $"全部店铺 ({results.Count}家)";
                }

                // In all-stores mode, summarize cards by store instead of listing individual campaigns
                foreach (var (store, r) in results)
                {
                    int activeCampCount = r.Campaigns.Count(c => c.OperationStatus == "ENABLE");
                    decimal storeRoi = r.ReportedRoi is > 0m ? r.ReportedRoi.Value : (r.Spend > 0m ? r.Revenue / r.Spend : 0m);
                    decimal storeCpo = r.ReportedCpo is > 0m ? r.ReportedCpo.Value : (r.Orders > 0 ? r.Spend / r.Orders : 0m);
                    decimal totalDailyBudget = r.Campaigns
                        .Where(c => c.OperationStatus == "ENABLE" && c.TargetRoiBudget > 0m)
                        .Sum(c => c.TargetRoiBudget);

                    campaigns.Add(new CampaignMetric(
                        CampaignId: store.StoreId,
                        CampaignName: store.StoreName,
                        OperationStatus: activeCampCount > 0 || r.Spend > 0m ? "ENABLE" : "DISABLE",
                        Spend: r.Spend,
                        NetCost: r.NetCost,
                        Revenue: r.Revenue,
                        Roi: storeRoi,
                        Orders: r.Orders,
                        CostPerOrder: storeCpo,
                        RoasBid: 0m,
                        TargetRoiBudget: totalDailyBudget,
                        MaxDeliveryBudget: 0m,
                        StoreName: store.StoreName,
                        HourlySeries: r.HourlySeries,
                        CampaignCount: r.Campaigns.Count,
                        ActiveCampaignCount: activeCampCount));
                }

                campaigns = campaigns.OrderByDescending(c => c.Spend).Take(50).ToList();
                hourlySeries = MergeHourlySeries(results.Select(x => x.Metrics.HourlySeries));
            }
        }

        // Standard auction ads supplement
        try
        {
            var basicData = await CallToolAsync("report_integrated_get", new JsonObject
            {
                ["advertiser_id"] = adv.AdvertiserId,
                ["report_type"] = "BASIC",
                ["data_level"] = "AUCTION_ADVERTISER",
                ["dimensions"] = new JsonArray { "advertiser_id" },
                ["metrics"] = new JsonArray { "spend", "clicks", "conversion", "total_purchase_value" },
                ["start_date"] = dateStr,
                ["end_date"] = dateStr,
                ["enable_total_metrics"] = true
            }, cancellationToken);

            if (basicData.TryGetProperty("total_metrics", out var btm) && btm.ValueKind == JsonValueKind.Object)
            {
                clicks = GetInt(btm, "clicks");
                if (targetStores.Count == 0)
                {
                    spend += GetDecimal(btm, "spend");
                    revenue += GetDecimal(btm, "total_purchase_value");
                    orders += GetInt(btm, "conversion");
                }
            }

            if (targetStores.Count == 0)
            {
                var basicHourly = await CallToolAsync("report_integrated_get", new JsonObject
                {
                    ["advertiser_id"] = adv.AdvertiserId,
                    ["report_type"] = "BASIC",
                    ["data_level"] = "AUCTION_ADVERTISER",
                    ["dimensions"] = new JsonArray { "advertiser_id", "stat_time_hour" },
                    ["metrics"] = new JsonArray { "spend", "conversion", "total_purchase_value" },
                    ["start_date"] = dateStr,
                    ["end_date"] = dateStr,
                    ["page_size"] = 24
                }, cancellationToken);

                if (basicHourly.TryGetProperty("list", out var bhList) && bhList.ValueKind == JsonValueKind.Array)
                {
                    var parsed = new List<HourlyMetric>();
                    foreach (var row in bhList.EnumerateArray())
                    {
                        if (!row.TryGetProperty("dimensions", out var d) || !row.TryGetProperty("metrics", out var bm)) continue;
                        int hr = ParseStatHour(GetStr(d, "stat_time_hour"));
                        if (hr < 0) continue;
                        decimal sp = GetDecimal(bm, "spend");
                        decimal rv = GetDecimal(bm, "total_purchase_value");
                        int ord = GetInt(bm, "conversion");
                        parsed.Add(new HourlyMetric(hr, sp, sp, rv, sp > 0 ? rv / sp : 0m, ord, ord > 0 ? sp / ord : 0m));
                    }
                    hourlySeries = TrimAndSortHourly(parsed, currentHour);
                }
            }
        }
        catch { }

        return new TodayMetrics(
            Date: today,
            Spend: spend,
            Revenue: revenue,
            Orders: orders,
            ProductClicks: clicks,
            UpdatedAt: DateTimeOffset.Now,
            NetCost: netCost,
            ReportedRoi: reportedRoi,
            ReportedCpo: reportedCpo,
            Balance: adv.Balance,
            Currency: adv.Currency,
            Timezone: adv.Timezone,
            AdvertiserId: adv.AdvertiserId,
            AdvertiserName: adv.Name,
            StoreId: activeStoreId,
            StoreName: activeStoreName,
            AvailableStores: stores,
            Campaigns: campaigns,
            HourlySeries: hourlySeries);
    }

    private async Task<(bool Ok, JsonElement Data, Exception? Error)> TryCallToolAsync(
        string toolName, JsonObject? args, CancellationToken cancellationToken)
    {
        try
        {
            var data = await CallToolAsync(toolName, args, cancellationToken);
            return (true, data, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (McpUnauthorizedException) { throw; }
        catch (Exception ex)
        {
            return (false, default, ex);
        }
    }

    private async Task<(decimal Spend, decimal NetCost, decimal Revenue, int Orders, decimal? ReportedRoi, decimal? ReportedCpo, List<CampaignMetric> Campaigns, List<HourlyMetric> HourlySeries)>
        FetchStoreMetricsAsync(string advertiserId, StoreSummary store, string dateStr, int currentHour, CancellationToken cancellationToken)
    {
        var totalTask = TryCallToolAsync("gmv_max_report_get", new JsonObject
        {
            ["advertiser_id"] = advertiserId,
            ["store_ids"] = new JsonArray { store.StoreId },
            ["start_date"] = dateStr,
            ["end_date"] = dateStr,
            ["dimensions"] = new JsonArray { "advertiser_id" },
            ["metrics"] = new JsonArray { "cost", "gross_revenue", "roi", "orders", "cost_per_order", "net_cost" },
            ["enable_total_metrics"] = true
        }, cancellationToken);

        var campTask = TryCallToolAsync("gmv_max_report_get", new JsonObject
        {
            ["advertiser_id"] = advertiserId,
            ["store_ids"] = new JsonArray { store.StoreId },
            ["start_date"] = dateStr,
            ["end_date"] = dateStr,
            ["dimensions"] = new JsonArray { "campaign_id" },
            ["metrics"] = new JsonArray
            {
                "campaign_name", "operation_status", "cost", "gross_revenue", "roi",
                "orders", "cost_per_order", "net_cost", "roas_bid", "target_roi_budget", "max_delivery_budget"
            },
            ["enable_total_metrics"] = true,
            ["sort_field"] = "cost",
            ["sort_type"] = "DESC",
            ["page_size"] = 50
        }, cancellationToken);

        var hourlyTask = TryCallToolAsync("gmv_max_report_get", new JsonObject
        {
            ["advertiser_id"] = advertiserId,
            ["store_ids"] = new JsonArray { store.StoreId },
            ["start_date"] = dateStr,
            ["end_date"] = dateStr,
            ["dimensions"] = new JsonArray { "advertiser_id", "stat_time_hour" },
            ["metrics"] = new JsonArray { "cost", "gross_revenue", "roi", "orders", "cost_per_order", "net_cost" },
            ["page_size"] = 24
        }, cancellationToken);

        var campHourlyTask = TryCallToolAsync("gmv_max_report_get", new JsonObject
        {
            ["advertiser_id"] = advertiserId,
            ["store_ids"] = new JsonArray { store.StoreId },
            ["start_date"] = dateStr,
            ["end_date"] = dateStr,
            ["dimensions"] = new JsonArray { "campaign_id", "stat_time_hour" },
            ["metrics"] = new JsonArray { "cost", "gross_revenue", "roi", "orders" },
            ["page_size"] = 500
        }, cancellationToken);

        await Task.WhenAll(totalTask, campTask, hourlyTask, campHourlyTask);

        var totalRes = totalTask.Result;
        var campRes = campTask.Result;
        var hourlyRes = hourlyTask.Result;
        var campHourlyRes = campHourlyTask.Result;

        if (!totalRes.Ok && !campRes.Ok)
            throw totalRes.Error ?? campRes.Error ?? new InvalidOperationException($"店铺 {store.StoreName} 数据请求失败");

        decimal spend = 0m, netCost = 0m, revenue = 0m;
        int orders = 0;
        decimal? reportedRoi = null, reportedCpo = null;

        JsonElement? totalMetricsEl = null;
        if (totalRes.Ok)
        {
            var totalData = totalRes.Data;
            if (totalData.TryGetProperty("total_metrics", out var tm) && tm.ValueKind == JsonValueKind.Object)
                totalMetricsEl = tm;
            else if (totalData.TryGetProperty("list", out var tl) && tl.ValueKind == JsonValueKind.Array && tl.GetArrayLength() > 0 &&
                     tl[0].TryGetProperty("metrics", out var lm))
                totalMetricsEl = lm;
        }

        if (totalMetricsEl is JsonElement m)
        {
            spend = GetDecimal(m, "cost");
            netCost = GetDecimal(m, "net_cost");
            revenue = GetDecimal(m, "gross_revenue");
            orders = GetInt(m, "orders");
            reportedRoi = GetDecimal(m, "roi");
            reportedCpo = GetDecimal(m, "cost_per_order");
        }

        // Parse per-campaign hourly breakdown
        var campHourlyMap = new Dictionary<string, List<HourlyMetric>>(StringComparer.Ordinal);
        if (campHourlyRes.Ok && campHourlyRes.Data.TryGetProperty("list", out var chList) && chList.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in chList.EnumerateArray())
            {
                if (!row.TryGetProperty("dimensions", out var dims) || !row.TryGetProperty("metrics", out var cm))
                    continue;
                string cid = GetStr(dims, "campaign_id");
                int hr = ParseStatHour(GetStr(dims, "stat_time_hour"));
                if (string.IsNullOrEmpty(cid) || hr < 0) continue;

                if (!campHourlyMap.TryGetValue(cid, out var list))
                {
                    list = new List<HourlyMetric>();
                    campHourlyMap[cid] = list;
                }
                decimal cSpend = GetDecimal(cm, "cost");
                int cOrders = GetInt(cm, "orders");
                list.Add(new HourlyMetric(
                    hr, cSpend, cSpend, GetDecimal(cm, "gross_revenue"),
                    GetDecimal(cm, "roi"), cOrders, cOrders > 0 ? cSpend / cOrders : 0m));
            }
        }

        var campaigns = new List<CampaignMetric>();
        if (campRes.Ok && campRes.Data.TryGetProperty("list", out var campList) && campList.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in campList.EnumerateArray())
            {
                if (!row.TryGetProperty("dimensions", out var dims) || !row.TryGetProperty("metrics", out var cm))
                    continue;

                string cid = GetStr(dims, "campaign_id");
                IReadOnlyList<HourlyMetric>? cSeries = campHourlyMap.TryGetValue(cid, out var rawSeries)
                    ? TrimAndSortHourly(rawSeries, currentHour)
                    : null;

                campaigns.Add(new CampaignMetric(
                    CampaignId: cid,
                    CampaignName: GetStr(cm, "campaign_name", "未命名计划"),
                    OperationStatus: GetStr(cm, "operation_status", "ENABLE"),
                    Spend: GetDecimal(cm, "cost"),
                    NetCost: GetDecimal(cm, "net_cost"),
                    Revenue: GetDecimal(cm, "gross_revenue"),
                    Roi: GetDecimal(cm, "roi"),
                    Orders: GetInt(cm, "orders"),
                    CostPerOrder: GetDecimal(cm, "cost_per_order"),
                    RoasBid: GetDecimal(cm, "roas_bid"),
                    TargetRoiBudget: GetDecimal(cm, "target_roi_budget"),
                    MaxDeliveryBudget: GetDecimal(cm, "max_delivery_budget"),
                    StoreName: store.StoreName,
                    HourlySeries: cSeries));
            }
        }

        // Fallback: if total_metrics wasn't returned, aggregate from campaign rows
        if (totalMetricsEl == null && campaigns.Count > 0)
        {
            spend = campaigns.Sum(c => c.Spend);
            netCost = campaigns.Sum(c => c.NetCost);
            revenue = campaigns.Sum(c => c.Revenue);
            orders = campaigns.Sum(c => c.Orders);
            reportedRoi = spend > 0m ? revenue / spend : 0m;
            reportedCpo = orders > 0 ? spend / orders : 0m;
        }

        var hourlyRaw = new List<HourlyMetric>();
        if (hourlyRes.Ok && hourlyRes.Data.TryGetProperty("list", out var hList) && hList.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in hList.EnumerateArray())
            {
                if (!row.TryGetProperty("dimensions", out var dims) || !row.TryGetProperty("metrics", out var hm))
                    continue;
                int hr = ParseStatHour(GetStr(dims, "stat_time_hour"));
                if (hr < 0) continue;

                hourlyRaw.Add(new HourlyMetric(
                    hr,
                    GetDecimal(hm, "cost"),
                    GetDecimal(hm, "net_cost"),
                    GetDecimal(hm, "gross_revenue"),
                    GetDecimal(hm, "roi"),
                    GetInt(hm, "orders"),
                    GetDecimal(hm, "cost_per_order")));
            }
        }
        else if (campHourlyMap.Count > 0)
        {
            hourlyRaw = MergeHourlySeries(campHourlyMap.Values);
        }

        return (spend, netCost, revenue, orders, reportedRoi, reportedCpo, campaigns, TrimAndSortHourly(hourlyRaw, currentHour));
    }

    private static List<HourlyMetric> MergeHourlySeries(IEnumerable<List<HourlyMetric>> seriesList)
    {
        var byHour = new SortedDictionary<int, (decimal Spend, decimal NetCost, decimal Revenue, int Orders)>();
        foreach (var list in seriesList)
        {
            foreach (var h in list)
            {
                byHour.TryGetValue(h.Hour, out var cur);
                byHour[h.Hour] = (cur.Spend + h.Spend, cur.NetCost + h.NetCost, cur.Revenue + h.Revenue, cur.Orders + h.Orders);
            }
        }
        return byHour.Select(kv =>
        {
            var (sp, nc, rv, ord) = kv.Value;
            return new HourlyMetric(kv.Key, sp, nc, rv, sp > 0 ? rv / sp : 0m, ord, ord > 0 ? sp / ord : 0m);
        }).ToList();
    }

    private static List<HourlyMetric> TrimAndSortHourly(List<HourlyMetric> raw, int currentHour)
    {
        var sorted = raw.OrderBy(h => h.Hour).ToList();
        int maxActiveHour = sorted.Where(h => h.Spend > 0m || h.Revenue > 0m || h.Orders > 0).Select(h => h.Hour).DefaultIfEmpty(-1).Max();
        int cutoff = Math.Max(currentHour, maxActiveHour);
        return sorted.Where(h => h.Hour <= cutoff).ToList();
    }

    private static int ParseStatHour(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return -1;
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt.Hour;
        return -1;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement item, string prop)
    {
        var list = new List<string>();
        if (item.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                var s = el.GetString();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
        }
        return list;
    }

    private static DateTime GetNowInTimezone(string tzId)
    {
        if (!string.IsNullOrWhiteSpace(tzId))
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(tzId, out var tzi))
                return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tzi).DateTime;
            if (tzId.Equals("Asia/Shanghai", StringComparison.OrdinalIgnoreCase) &&
                TimeZoneInfo.TryFindSystemTimeZoneById("China Standard Time", out var cst))
                return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, cst).DateTime;
        }
        return DateTimeOffset.Now.LocalDateTime;
    }

    private static async Task WriteHtmlResponseAsync(HttpListenerResponse resp, int statusCode, string title, string bodyHtml)
    {
        try
        {
            resp.StatusCode = statusCode;
            resp.ContentType = "text/html; charset=utf-8";
            byte[] buf = Encoding.UTF8.GetBytes($"<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>{WebUtility.HtmlEncode(title)}</title><style>body{{font-family:'Segoe UI',system-ui,sans-serif;margin:0;padding:56px 24px;background:#f8fafc;color:#0f172a}}main{{max-width:560px;margin:auto;background:#fff;border:1px solid #e2e8f0;border-radius:12px;padding:32px}}h1{{margin:0 0 12px;font-size:22px}}.ok{{color:#059669}}.err{{color:#dc2626}}p{{margin:0;line-height:1.6;color:#475569}}</style></head><body><main>{bodyHtml}</main></body></html>");
            resp.ContentLength64 = buf.Length;
            await resp.OutputStream.WriteAsync(buf);
            resp.OutputStream.Close();
        }
        catch { }
    }

    private static string RenderResultHtml(bool ok, string message) =>
        $"<h1 class=\"{(ok ? "ok" : "err")}\">{(ok ? "TikTok 授权完成" : "授权未能完成")}</h1><p>{message}</p>";

    private static string GetStr(JsonElement el, string prop, string fallback = "") =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback) : fallback;

    private static decimal GetDecimal(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0m;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String &&
            decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var sd)) return sd;
        return 0m;
    }

    private static int GetInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String &&
            int.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var si)) return si;
        return 0;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    public void Dispose()
    {
        _http.Dispose();
        _tokenLock.Dispose();
        _initLock.Dispose();
        _authFlowLock.Dispose();
        _rpcGate.Dispose();
    }
}
