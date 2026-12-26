using Shared.Engine;
using Shared.Models;
using LME.Uaflix.Models;
using Microsoft.Extensions.Caching.Memory;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LME.Uaflix
{
    public sealed class UaflixAuth
    {
        public const string DefaultApiBaseUrl = "https://app.uafix.net" + "/v1";

        private static readonly ConcurrentDictionary<string, CookieContainer> CookieContainers = new();
        private static readonly ConcurrentDictionary<string, string> CookieHeaders = new();
        private static readonly ConcurrentDictionary<string, (string accessToken, string refreshToken, DateTime expiresAtUtc)> TokenStore = new();
        private static readonly SemaphoreSlim AuthFileLock = new(1, 1);

        private static readonly ConcurrentDictionary<string, DeviceAuthSession> DeviceAuthSessions = new();

        private sealed class DeviceAuthSession
        {
            public string code;
            public string deviceSecret;
            public DateTime expiresAtUtc;
        }

        private readonly UaflixSettings _init;
        private readonly IMemoryCache _memoryCache;
        private readonly Action<string> _onLog;
        private readonly ProxyManager _proxyManager;
        private readonly string _aesGcmKey;

        public UaflixAuth(UaflixSettings init, IMemoryCache memoryCache, Action<string> onLog, ProxyManager proxyManager, string aesGcmKey = null)
        {
            _init = init;
            _memoryCache = memoryCache;
            _onLog = onLog;
            _proxyManager = proxyManager;
            _aesGcmKey = UaflixBindCrypto.NormalizeKey(aesGcmKey);
        }

        public bool CanUseCredentials => !string.IsNullOrWhiteSpace(_init?.login) && !string.IsNullOrWhiteSpace(_init?.passwd);

        private string ApiBaseUrl => string.IsNullOrWhiteSpace(_init?.apihost)
            ? DefaultApiBaseUrl
            : _init.apihost.TrimEnd('/');

        private string TokenKey
        {
            get
            {
                string scope = _aesGcmKey != null
                    ? $"kit:{UaflixBindCrypto.ComputeKeyMd5(_aesGcmKey)}"
                    : (_init?.installation_id ?? "default");
                return $"{ApiBaseUrl}|{scope}";
            }
        }

        private string GetCacheKeyHash()
        {
            byte[] bytes = MD5.HashData(Encoding.UTF8.GetBytes(TokenKey));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        private string InstallFilePath => Path.Combine("cache", $"lme_uaflix-{GetCacheKeyHash()}.install");

        private string AuthFilePath => Path.Combine("cache", $"lme_uaflix-{GetCacheKeyHash()}.auth");

        public string GetOrCreateInstallationId()
        {
            if (!string.IsNullOrWhiteSpace(_init?.installation_id))
                return _init.installation_id;

            string key = $"lme_uaflix:install_id:{ApiBaseUrl}";
            if (_memoryCache != null && _memoryCache.TryGetValue(key, out string cached) && !string.IsNullOrWhiteSpace(cached))
                return cached;

            try
            {
                if (File.Exists(InstallFilePath))
                {
                    string fromFile = File.ReadAllText(InstallFilePath)?.Trim();
                    if (!string.IsNullOrWhiteSpace(fromFile))
                    {
                        _memoryCache?.Set(key, fromFile, TimeSpan.FromDays(365));
                        return fromFile;
                    }
                }
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка читання {InstallFilePath} - {ex.Message}");
            }

            string generated = Guid.NewGuid().ToString("D");
            try
            {
                Directory.CreateDirectory("cache");
                File.WriteAllText(InstallFilePath, generated);
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка запису {InstallFilePath} - {ex.Message}");
            }

            _memoryCache?.Set(key, generated, TimeSpan.FromDays(365));
            return generated;
        }

        public async ValueTask<string> GetAccessTokenAsync(bool forceRefresh = false)
        {
            if (TokenStore.TryGetValue(TokenKey, out var cached) && !string.IsNullOrWhiteSpace(cached.accessToken))
            {
                if (!forceRefresh && cached.expiresAtUtc > DateTime.UtcNow.AddMinutes(1))
                    return cached.accessToken;

                if (!string.IsNullOrWhiteSpace(cached.refreshToken))
                {
                    var refreshed = await RefreshTokenAsync(cached.refreshToken);
                    if (!string.IsNullOrWhiteSpace(refreshed))
                        return refreshed;
                }
            }

            if (_aesGcmKey != null)
            {
                var bound = UaflixBindCrypto.TryLoadRecord(_aesGcmKey);
                if (bound != null && (!string.IsNullOrWhiteSpace(bound.access_token) || !string.IsNullOrWhiteSpace(bound.refresh_token)))
                {
                    DateTime exp = bound.expires_at_utc == default ? DateTime.MinValue : bound.expires_at_utc.ToUniversalTime();
                    TokenStore[TokenKey] = (bound.access_token, bound.refresh_token, exp);
                    if (!forceRefresh && !string.IsNullOrWhiteSpace(bound.access_token) && exp > DateTime.UtcNow.AddMinutes(1))
                        return bound.access_token;

                    if (!string.IsNullOrWhiteSpace(bound.refresh_token))
                    {
                        var refreshed = await RefreshTokenAsync(bound.refresh_token);
                        if (!string.IsNullOrWhiteSpace(refreshed))
                            return refreshed;
                    }
                }
            }

            if (TryLoadTokensFromDisk(out var diskAccess, out var diskRefresh, out var diskExpires))
            {
                TokenStore[TokenKey] = (diskAccess, diskRefresh, diskExpires);
                if (!forceRefresh && !string.IsNullOrWhiteSpace(diskAccess) && diskExpires > DateTime.UtcNow.AddMinutes(1))
                    return diskAccess;

                if (!string.IsNullOrWhiteSpace(diskRefresh))
                {
                    var refreshed = await RefreshTokenAsync(diskRefresh);
                    if (!string.IsNullOrWhiteSpace(refreshed))
                        return refreshed;
                }
            }

            if (!string.IsNullOrWhiteSpace(_init?.access_token))
            {
                if (!forceRefresh)
                    return _init.access_token;

                if (!string.IsNullOrWhiteSpace(_init?.refresh_token))
                {
                    var refreshed = await RefreshTokenAsync(_init.refresh_token);
                    if (!string.IsNullOrWhiteSpace(refreshed))
                        return refreshed;
                }
            }

            if (!string.IsNullOrWhiteSpace(_init?.refresh_token))
                return await RefreshTokenAsync(_init.refresh_token);

            return null;
        }

        public void SaveTokens(string accessToken, string refreshToken, int? expiresInSeconds = null, DateTime? expiresAtUtc = null)
        {
            if (string.IsNullOrWhiteSpace(accessToken))
                return;

            DateTime expires = expiresAtUtc.HasValue && expiresAtUtc.Value > DateTime.UtcNow
                ? expiresAtUtc.Value
                : DateTime.UtcNow.AddSeconds(expiresInSeconds.HasValue && expiresInSeconds.Value > 60 ? expiresInSeconds.Value : 3600);

            TokenStore[TokenKey] = (accessToken, refreshToken, expires);

            if (_init != null)
            {
                _init.access_token = accessToken;
                if (!string.IsNullOrWhiteSpace(refreshToken))
                    _init.refresh_token = refreshToken;
            }

            SaveTokensToDisk(accessToken, refreshToken, expires);

            if (_aesGcmKey != null)
            {
                try
                {
                    AuthFileLock.Wait();
                    UaflixBindCrypto.SaveRecord(_aesGcmKey, new UaflixBindRecord
                    {
                        access_token = accessToken,
                        refresh_token = refreshToken,
                        installation_id = _init?.installation_id,
                        expires_at_utc = expires
                    });
                }
                catch (Exception ex)
                {
                    _onLog?.Invoke($"[lme_uaflix] Auth: помилка запису aesGcmKey bind - {ex.Message}");
                }
                finally
                {
                    AuthFileLock.Release();
                }
            }
        }

        private bool TryLoadTokensFromDisk(out string accessToken, out string refreshToken, out DateTime expiresAtUtc)
        {
            accessToken = null;
            refreshToken = null;
            expiresAtUtc = DateTime.MinValue;

            try
            {
                if (!File.Exists(AuthFilePath))
                    return false;

                string json = File.ReadAllText(AuthFilePath);
                if (string.IsNullOrWhiteSpace(json))
                    return false;

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("access_token", out var at))
                    accessToken = at.GetString();
                if (root.TryGetProperty("refresh_token", out var rt))
                    refreshToken = rt.GetString();
                if (root.TryGetProperty("expires_at_utc", out var exp) && DateTime.TryParse(exp.GetString(), out var parsedExp))
                    expiresAtUtc = parsedExp.ToUniversalTime();

                return !string.IsNullOrWhiteSpace(accessToken) || !string.IsNullOrWhiteSpace(refreshToken);
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка читання {AuthFilePath} - {ex.Message}");
                return false;
            }
        }

        private void SaveTokensToDisk(string accessToken, string refreshToken, DateTime expiresAtUtc)
        {
            try
            {
                AuthFileLock.Wait();
                Directory.CreateDirectory("cache");
                string payload = JsonSerializer.Serialize(new
                {
                    access_token = accessToken,
                    refresh_token = refreshToken,
                    expires_at_utc = expiresAtUtc.ToString("O")
                });
                File.WriteAllText(AuthFilePath, payload);
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка запису {AuthFilePath} - {ex.Message}");
            }
            finally
            {
                AuthFileLock.Release();
            }
        }

        private void DeleteTokensFromDisk()
        {
            try
            {
                if (File.Exists(AuthFilePath))
                    File.Delete(AuthFilePath);
            }
            catch
            {
            }
        }

        public void ApplyBearerHeader(List<HeadersModel> headers, string accessToken)
        {
            if (headers == null || string.IsNullOrWhiteSpace(accessToken))
                return;

            headers.RemoveAll(h => h.name.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
            headers.Add(new HeadersModel("Authorization", $"Bearer {accessToken}"));
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static string SessionKey(string code)
            => string.IsNullOrWhiteSpace(code) ? string.Empty : code.Trim().ToUpperInvariant();

        private static void PruneDeviceAuthSessions()
        {
            DateTime now = DateTime.UtcNow;
            foreach (var pair in DeviceAuthSessions)
            {
                if (pair.Value == null || pair.Value.expiresAtUtc <= now)
                    DeviceAuthSessions.TryRemove(pair.Key, out _);
            }
        }

        private static DateTime? ParseUtc(string iso)
        {
            if (string.IsNullOrWhiteSpace(iso))
                return null;

            return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed.UtcDateTime
                : null;
        }

        private static UaflixErrorBody TryReadError(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return null;

            try
            {
                return JsonSerializer.Deserialize<UaflixErrorResponse>(content, JsonOptions)?.error;
            }
            catch
            {
                return null;
            }
        }

        public async Task<UaflixDeviceStartResponse> StartDeviceAuthAsync(string deviceName = "Lampac TV")
        {
            try
            {
                PruneDeviceAuthSessions();

                string url = $"{ApiBaseUrl}/auth/device/start";
                var payload = new
                {
                    device = new
                    {
                        installation_id = GetOrCreateInstallationId(),
                        name = string.IsNullOrWhiteSpace(deviceName) ? "Lampac TV" : deviceName,
                        kind = "tv"
                    }
                };

                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                var headers = new List<HeadersModel>
                {
                    new HeadersModel("User-Agent", "Mozilla/5.0"),
                    new HeadersModel("Accept", "application/json"),
                    new HeadersModel("X-Client-Info", "lampac-lme-uaflix/6.2")
                };

                var response = await Http.BasePost(url, content,
                    timeoutSeconds: 20,
                    headers: headers,
                    proxy: _proxyManager?.Get(),
                    statusCodeOK: false);

                if (response.response == null || string.IsNullOrWhiteSpace(response.content))
                {
                    _onLog?.Invoke("[lme_uaflix] Auth: /auth/device/start повернув порожню відповідь");
                    return null;
                }

                int statusCode = (int)response.response.StatusCode;
                if (!response.response.IsSuccessStatusCode)
                {
                    var err = TryReadError(response.content);
                    _onLog?.Invoke($"[lme_uaflix] Auth: /auth/device/start status={statusCode}, error={err?.code}, message={err?.message}");
                    return null;
                }

                var start = JsonSerializer.Deserialize<UaflixDeviceStartResponse>(response.content, JsonOptions);
                if (start == null || string.IsNullOrWhiteSpace(start.code) || string.IsNullOrWhiteSpace(start.device_secret))
                {
                    _onLog?.Invoke($"[lme_uaflix] Auth: /auth/device/start status={statusCode}, некоректна відповідь");
                    return null;
                }

                int ttl = start.expires_in.HasValue && start.expires_in.Value > 0 ? start.expires_in.Value : 600;
                DeviceAuthSessions[SessionKey(start.code)] = new DeviceAuthSession
                {
                    code = start.code,
                    deviceSecret = start.device_secret,
                    expiresAtUtc = DateTime.UtcNow.AddSeconds(ttl)
                };

                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/device/start status={statusCode}, code={start.code}, expires_in={ttl}, poll_interval={start.poll_interval_seconds}");
                return start;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка /auth/device/start - {ex.Message}");
                return null;
            }
        }

        public async Task<UaflixDevicePollResponse> PollDeviceAuthAsync(string deviceCode, string fallbackDeviceSecret = null)
        {
            if (string.IsNullOrWhiteSpace(deviceCode))
                return null;

            string key = SessionKey(deviceCode);
            DeviceAuthSessions.TryGetValue(key, out var session);

            string secret = session?.deviceSecret;
            if (string.IsNullOrWhiteSpace(secret))
                secret = fallbackDeviceSecret;

            if (string.IsNullOrWhiteSpace(secret))
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/device/poll - невідомий код {deviceCode}");
                return new UaflixDevicePollResponse { status = "expired", error = "device_code_unknown" };
            }

            if (session != null && session.expiresAtUtc <= DateTime.UtcNow)
            {
                DeviceAuthSessions.TryRemove(key, out _);
                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/device/poll - код {deviceCode} прострочено");
                return new UaflixDevicePollResponse { status = "expired", error = "device_code_expired" };
            }

            try
            {
                string url = $"{ApiBaseUrl}/auth/device/poll";
                var headers = new List<HeadersModel>
                {
                    new HeadersModel("User-Agent", "Mozilla/5.0"),
                    new HeadersModel("Accept", "application/json"),
                    new HeadersModel("X-Device-Secret", secret),
                    new HeadersModel("X-Client-Info", "lampac-lme-uaflix/6.2")
                };

                var response = await Http.BaseGet(url,
                    headers: headers,
                    timeoutSeconds: 20,
                    proxy: _proxyManager?.Get(),
                    statusCodeOK: false);

                if (response.response == null || string.IsNullOrWhiteSpace(response.content))
                    return null;

                int statusCode = (int)response.response.StatusCode;
                if (!response.response.IsSuccessStatusCode)
                {
                    var err = TryReadError(response.content);
                    _onLog?.Invoke($"[lme_uaflix] Auth: /auth/device/poll status={statusCode}, error={err?.code}, message={err?.message}");
                    if (statusCode == 400 || statusCode == 404 || statusCode == 410 || statusCode == 422)
                    {
                        DeviceAuthSessions.TryRemove(key, out _);
                        return new UaflixDevicePollResponse { status = "expired", error = err?.code ?? "device_poll_rejected" };
                    }

                    return null;
                }

                var poll = JsonSerializer.Deserialize<UaflixDevicePollResponse>(response.content, JsonOptions);
                if (poll == null)
                    return null;

                string pollStatus = poll.status ?? "pending";
                if (string.Equals(pollStatus, "approved", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(poll.access_token))
                    {
                        DateTime? accessExpiresAt = ParseUtc(poll.tokens?.access_expires_at);
                        SaveTokens(poll.access_token, poll.refresh_token, expiresAtUtc: accessExpiresAt);
                        DeviceAuthSessions.TryRemove(key, out _);
                        _onLog?.Invoke($"[lme_uaflix] Auth: /auth/device/poll approved, токен збережено, access_expires_at={accessExpiresAt:O}");
                    }
                    else
                    {
                        DeviceAuthSessions.TryRemove(key, out _);
                        poll.status = "expired";
                        poll.error = "approved_without_tokens";
                        _onLog?.Invoke("[lme_uaflix] Auth: /auth/device/poll approved без tokens");
                    }
                }
                else if (string.Equals(pollStatus, "expired", StringComparison.OrdinalIgnoreCase))
                {
                    DeviceAuthSessions.TryRemove(key, out _);
                    _onLog?.Invoke("[lme_uaflix] Auth: /auth/device/poll expired");
                }

                return poll;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка /auth/device/poll - {ex.Message}");
                return null;
            }
        }

        private void ClearLocalAuth()
        {
            TokenStore.TryRemove(TokenKey, out _);
            DeleteTokensFromDisk();
            if (_aesGcmKey != null)
                UaflixBindCrypto.DeleteRecord(_aesGcmKey);
            if (_init != null)
            {
                _init.access_token = null;
                _init.refresh_token = null;
            }
        }

        public async Task<string> RefreshTokenAsync(string refreshToken = null)
        {
            string tokenToUse = !string.IsNullOrWhiteSpace(refreshToken) ? refreshToken : _init?.refresh_token;
            if (string.IsNullOrWhiteSpace(tokenToUse))
                return null;

            try
            {
                string url = $"{ApiBaseUrl}/auth/refresh";
                var payload = new
                {
                    refresh_token = tokenToUse
                };

                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                var headers = new List<HeadersModel>
                {
                    new HeadersModel("User-Agent", "Mozilla/5.0"),
                    new HeadersModel("Accept", "application/json"),
                    new HeadersModel("X-Client-Info", "lampac-lme-uaflix/6.2")
                };

                var response = await Http.BasePost(url, content,
                    timeoutSeconds: 20,
                    headers: headers,
                    proxy: _proxyManager?.Get(),
                    statusCodeOK: false);

                if (response.response == null || string.IsNullOrWhiteSpace(response.content))
                    return null;

                if (!response.response.IsSuccessStatusCode)
                {
                    int statusCode = (int)response.response.StatusCode;
                    var err = TryReadError(response.content);
                    _onLog?.Invoke($"[lme_uaflix] Auth: /auth/refresh status={statusCode}, error={err?.code}, message={err?.message}");

                    if (statusCode == 400 || statusCode == 401 || statusCode == 403
                        || string.Equals(err?.code, "refresh_token_invalid", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(err?.code, "refresh_token_reused", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(err?.code, "refresh_token_expired", StringComparison.OrdinalIgnoreCase))
                    {
                        _onLog?.Invoke("[lme_uaflix] Auth: refresh недійсний, потрібна повторна прив'язка через /bind/uaflix");
                        ClearLocalAuth();
                    }

                    return null;
                }

                var parsed = JsonSerializer.Deserialize<UaflixTokenResponse>(response.content, JsonOptions);
                if (parsed == null || string.IsNullOrWhiteSpace(parsed.access_token))
                    return null;

                SaveTokens(parsed.access_token, parsed.refresh_token, expiresAtUtc: ParseUtc(parsed.access_expires_at));
                _onLog?.Invoke("[lme_uaflix] Auth: access_token оновлено через /auth/refresh");
                return parsed.access_token;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка /auth/refresh - {ex.Message}");
                return null;
            }
        }

        public async ValueTask<string> GetCookieHeaderAsync(bool forceRefresh = false)
        {
            if (_init == null || string.IsNullOrWhiteSpace(_init.host))
                return null;

            Uri hostUri;
            try
            {
                hostUri = new Uri(EnsureTrailingSlash(_init.host));
            }
            catch
            {
                _onLog("lme_uaflix: Auth: некоректний host у конфігурації");
                return null;
            }

            string key = BuildAuthKey();

            if (forceRefresh)
            {
                CookieHeaders.TryRemove(key, out _);
                CookieContainers.TryRemove(key, out _);
            }

            if (CookieHeaders.TryGetValue(key, out string cachedCookie) && !string.IsNullOrWhiteSpace(cachedCookie))
                return cachedCookie;

            if (CookieContainers.TryGetValue(key, out CookieContainer cachedContainer))
            {
                string cookieFromContainer = BuildCookieHeader(cachedContainer, hostUri);
                if (!string.IsNullOrWhiteSpace(cookieFromContainer))
                {
                    CookieHeaders[key] = cookieFromContainer;
                    return cookieFromContainer;
                }
            }

            if (!string.IsNullOrWhiteSpace(_init.cookie))
            {
                string normalized = NormalizeCookie(_init.cookie);
                if (string.IsNullOrWhiteSpace(normalized))
                    return null;

                var manualContainer = CreateContainerFromCookie(normalized);
                CacheAuthState(key, normalized, manualContainer);
                return normalized;
            }

            if (!CanUseCredentials)
                return null;

            string loginThrottleKey = $"lme_uaflix:login:{_init.host}:{_init.login}";
            if (!forceRefresh && _memoryCache.TryGetValue(loginThrottleKey, out _))
                return null;

            _memoryCache.Set(loginThrottleKey, 0, TimeSpan.FromSeconds(20));

            var authResult = await LoginByCredentials();
            if (!authResult.success || string.IsNullOrWhiteSpace(authResult.cookie))
                return null;

            CacheAuthState(key, authResult.cookie, authResult.container);
            return authResult.cookie;
        }

        public void ApplyCookieHeader(List<HeadersModel> headers, string cookie)
        {
            if (headers == null || string.IsNullOrWhiteSpace(cookie))
                return;

            headers.RemoveAll(h => h.name.Equals("Cookie", StringComparison.OrdinalIgnoreCase));
            headers.Add(new HeadersModel("Cookie", cookie));
        }

        private async Task<(bool success, string cookie, CookieContainer container)> LoginByCredentials()
        {
            try
            {
                string host = EnsureTrailingSlash(_init.host);
                var hostUri = new Uri(host);
                var container = new CookieContainer();

                var headers = new List<HeadersModel>
                {
                    new HeadersModel("User-Agent", "Mozilla/5.0"),
                    new HeadersModel("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8"),
                    new HeadersModel("Referer", host),
                    new HeadersModel("Origin", _init.host),
                    new HeadersModel("Accept-Language", "uk-UA,uk;q=0.9")
                };

                var postParams = new Dictionary<string, string>
                {
                    ["login_name"] = _init.login,
                    ["login_password"] = _init.passwd,
                    ["login"] = "submit",
                    ["login_not_save"] = "1"
                };

                using var postData = new FormUrlEncodedContent(postParams);
                var response = await Http.BasePost(host, postData,
                    timeoutSeconds: 20,
                    headers: headers,
                    proxy: _proxyManager?.Get(),
                    cookieContainer: container,
                    statusCodeOK: false);

                if (response.response == null)
                {
                    _onLog("lme_uaflix: Auth: логін не вдався, немає HTTP-відповіді");
                    return (false, null, null);
                }

                string body = response.content ?? string.Empty;
                bool hasAuthError = body.Contains("Помилка авторизації", StringComparison.OrdinalIgnoreCase)
                    || body.Contains("Вхід на сайт не був проведений", StringComparison.OrdinalIgnoreCase);

                string cookie = BuildCookieHeader(container, hostUri) ?? string.Empty;
                bool hasSession = cookie.Contains("PHPSESSID=", StringComparison.OrdinalIgnoreCase);
                bool hasDleAuthCookie = cookie.Contains("dle_newpm=", StringComparison.OrdinalIgnoreCase)
                    || cookie.Contains("dle_user_id=", StringComparison.OrdinalIgnoreCase)
                    || cookie.Contains("dle_password=", StringComparison.OrdinalIgnoreCase)
                    || cookie.Contains("dle_hash=", StringComparison.OrdinalIgnoreCase);

                if (response.response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string> setCookies))
                {
                    foreach (string line in setCookies)
                    {
                        if (string.IsNullOrWhiteSpace(line) || IsDeletedCookie(line))
                            continue;

                        TrySetCookie(container, hostUri, line);
                    }

                    cookie = BuildCookieHeader(container, hostUri) ?? string.Empty;
                    hasSession = cookie.Contains("PHPSESSID=", StringComparison.OrdinalIgnoreCase);
                    hasDleAuthCookie = cookie.Contains("dle_newpm=", StringComparison.OrdinalIgnoreCase)
                        || cookie.Contains("dle_user_id=", StringComparison.OrdinalIgnoreCase)
                        || cookie.Contains("dle_password=", StringComparison.OrdinalIgnoreCase)
                        || cookie.Contains("dle_hash=", StringComparison.OrdinalIgnoreCase);
                }

                if (hasAuthError || !hasSession || !hasDleAuthCookie)
                {
                    _onLog($"lme_uaflix: Auth: авторизація неуспішна, status={(int)response.response.StatusCode}");
                    return (false, null, null);
                }

                _onLog("lme_uaflix: Auth: авторизація успішна");
                return (true, cookie, container);
            }
            catch (Exception ex)
            {
                _onLog($"lme_uaflix: Auth: помилка авторизації - {ex.Message}");
                return (false, null, null);
            }
        }

        private string BuildAuthKey()
        {
            string login = _init.login ?? string.Empty;
            string manualCookie = _init.cookie ?? string.Empty;
            return $"{_init.host}|{login}|{manualCookie}";
        }

        private void CacheAuthState(string key, string cookie, CookieContainer container)
        {
            if (!string.IsNullOrWhiteSpace(cookie))
                CookieHeaders[key] = cookie;

            if (container != null)
                CookieContainers[key] = container;
        }

        private CookieContainer CreateContainerFromCookie(string cookie)
        {
            var container = new CookieContainer();

            if (string.IsNullOrWhiteSpace(cookie))
                return container;

            Uri hostUri = new Uri(EnsureTrailingSlash(_init.host));
            foreach (string part in cookie.Split(';'))
            {
                string row = part.Trim();
                if (string.IsNullOrWhiteSpace(row) || !row.Contains('='))
                    continue;

                string name = row[..row.IndexOf('=')].Trim();
                string value = row[(row.IndexOf('=') + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                TryAddCookie(container, hostUri.Host, name, value);
            }

            return container;
        }

        private static void TrySetCookie(CookieContainer container, Uri uri, string setCookieLine)
        {
            try
            {
                container.SetCookies(uri, setCookieLine);
            }
            catch
            {
                string raw = setCookieLine.Split(';')[0].Trim();
                int eq = raw.IndexOf('=');
                if (eq <= 0)
                    return;

                string name = raw[..eq].Trim();
                string value = raw[(eq + 1)..].Trim();
                TryAddCookie(container, uri.Host, name, value);
            }
        }

        private static void TryAddCookie(CookieContainer container, string host, string name, string value)
        {
            try
            {
                var cookie = new Cookie(name, value, "/", host)
                {
                    HttpOnly = true,
                    Expires = name.Equals("PHPSESSID", StringComparison.OrdinalIgnoreCase)
                        ? default(DateTime)
                        : DateTime.UtcNow.AddMonths(6)
                };

                container.Add(cookie);
            }
            catch
            {
            }
        }

        private static string BuildCookieHeader(CookieContainer container, Uri hostUri)
        {
            if (container == null)
                return null;

            var cookies = container.GetCookies(hostUri)
                .Cast<Cookie>()
                .Where(c => !string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.Value))
                .Select(c => $"{c.Name}={c.Value}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return cookies.Count == 0 ? null : string.Join("; ", cookies);
        }

        private static bool IsDeletedCookie(string line)
        {
            return line.Contains("=deleted;", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Max-Age=0", StringComparison.OrdinalIgnoreCase)
                || line.Contains("expires=Thu, 01-Jan-1970", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeCookie(string cookie)
        {
            if (string.IsNullOrWhiteSpace(cookie))
                return null;

            var pairs = new List<string>();
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string part in cookie.Split(';'))
            {
                string row = part.Trim();
                if (string.IsNullOrWhiteSpace(row) || !row.Contains('='))
                    continue;

                int eq = row.IndexOf('=');
                if (eq <= 0)
                    continue;

                string name = row[..eq].Trim();
                string value = row[(eq + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                map[name] = value;
            }

            foreach (var kv in map)
                pairs.Add($"{kv.Key}={kv.Value}");

            return pairs.Count == 0 ? null : string.Join("; ", pairs);
        }

        private static string EnsureTrailingSlash(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return url;

            return url.EndsWith('/') ? url : $"{url}/";
        }
    }
}
