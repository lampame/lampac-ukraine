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
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LME.Uaflix
{
    /// <summary>
    /// Авторизація UAFlix API v1 (app.uafix.net/v1).
    /// Джерела сесії за пріоритетом: bind (device-auth, зашифрований файл за aesGcmKey)
    /// → init.conf token/refresh_token → init.conf login/passwd (лише якщо токенів немає; без 2FA).
    /// Легасі DLE-cookie логін видалено.
    /// </summary>
    public sealed class UaflixAuth
    {
        public const string DefaultApiBaseUrl = "https://app.uafix.net/v1";
        public const string SourceBind = "bind";
        public const string SourceInit = "init";
        public const string SourceInitLogin = "init-login";

        private const int AccessTokenMarginSeconds = 60;

        private static readonly ConcurrentDictionary<string, UaflixSession> SessionStore = new();
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> RefreshGates = new();
        private static readonly ConcurrentDictionary<string, DeviceAuthSession> DeviceAuthSessions = new();
        private static readonly SemaphoreSlim FileLock = new(1, 1);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private sealed class DeviceAuthSession
        {
            public string code;
            public string deviceSecret;
            public DateTime expiresAtUtc;
        }

        private enum RefreshStatus
        {
            Ok,
            Invalid,
            TransientError
        }

        private sealed class RefreshOutcome
        {
            public RefreshStatus status;
            public UaflixSession session;
            public string errorCode;
        }

        private enum FreshResult
        {
            Ok,
            Invalid,
            TransientError
        }

        private sealed class FreshOutcome
        {
            public FreshResult result;
            public UaflixSession session;

            public static FreshOutcome Success(UaflixSession session) => new FreshOutcome { result = FreshResult.Ok, session = session };
            public static FreshOutcome Invalid() => new FreshOutcome { result = FreshResult.Invalid };
            public static FreshOutcome Transient() => new FreshOutcome { result = FreshResult.TransientError };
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

        private static string ClientInfo => "lampac-lme-uaflix/" + ModInit.Version.ToString(CultureInfo.InvariantCulture);

        private string ApiBaseUrl => string.IsNullOrWhiteSpace(_init?.apihost)
            ? DefaultApiBaseUrl
            : _init.apihost.TrimEnd('/');

        private bool AllowInitFallback => _init?.allow_init_fallback == true;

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

        #region Ідентифікатор пристрою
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

        private string ResolveDeviceName(string deviceName)
        {
            if (!string.IsNullOrWhiteSpace(deviceName))
                return deviceName.Trim();

            if (!string.IsNullOrWhiteSpace(_init?.device_name))
                return _init.device_name.Trim();

            return "Lampac TV";
        }
        #endregion

        #region Сесія
        /// <summary>
        /// Повертає валідну сесію (з оновленим за потреби access-токеном) або null.
        /// </summary>
        public async Task<UaflixSession> GetValidSessionAsync(bool forceRefresh = false, string staleAccessToken = null)
        {
            // 1. bind (device-auth) — найвищий пріоритет
            if (_aesGcmKey != null)
            {
                var record = UaflixBindCrypto.TryLoadRecord(_aesGcmKey);
                if (record != null)
                {
                    if (record.needs_rebind || (string.IsNullOrWhiteSpace(record.access_token) && string.IsNullOrWhiteSpace(record.refresh_token)))
                    {
                        if (!AllowInitFallback)
                        {
                            _onLog?.Invoke("[lme_uaflix] Auth: bind-сесія недійсна, потрібна повторна прив'язка через /bind/uaflix");
                            return null;
                        }

                        _onLog?.Invoke("[lme_uaflix] Auth: bind-сесія недійсна, allow_init_fallback=true — використовую init.conf");
                    }
                    else
                    {
                        var bound = await EnsureFreshAsync(ToSession(record), forceRefresh, isBind: true, staleAccessToken: staleAccessToken);
                        if (bound.result == FreshResult.Ok)
                            return bound.session;

                        if (!AllowInitFallback)
                            return null;

                        _onLog?.Invoke("[lme_uaflix] Auth: bind-сесія не оновилась, allow_init_fallback=true — використовую init.conf");
                    }
                }
            }

            // 2. сесія, отримана через init (пам'ять / диск)
            var stored = LoadStoredSession();
            if (stored != null)
            {
                var managed = await EnsureFreshAsync(stored, forceRefresh, isBind: false, staleAccessToken: staleAccessToken);
                if (managed.result == FreshResult.Ok)
                    return managed.session;

                if (managed.result == FreshResult.TransientError)
                    return null;

                await ClearStoredSessionAsync();
            }

            // 3. токени з init.conf: token/access_token + refresh_token (вище за login/passwd)
            string initAccess = !string.IsNullOrWhiteSpace(_init?.access_token) ? _init.access_token : _init?.token;
            string initRefresh = _init?.refresh_token;
            if (!string.IsNullOrWhiteSpace(initAccess) || !string.IsNullOrWhiteSpace(initRefresh))
            {
                var initSession = new UaflixSession
                {
                    accessToken = initAccess,
                    refreshToken = initRefresh,
                    accessExpiresAtUtc = string.IsNullOrWhiteSpace(initAccess) ? DateTime.MinValue : DateTime.MaxValue,
                    installationId = GetOrCreateInstallationId(),
                    deviceName = ResolveDeviceName(null),
                    source = SourceInit,
                    updatedAtUtc = DateTime.UtcNow
                };

                var fromInit = await EnsureFreshAsync(initSession, forceRefresh, isBind: false, staleAccessToken: staleAccessToken);
                if (fromInit.result == FreshResult.Ok)
                    return fromInit.session;

                if (fromInit.result == FreshResult.Invalid)
                    await ClearStoredSessionAsync();

                _onLog?.Invoke("[lme_uaflix] Auth: токен з init.conf невалідний — оновіть token/refresh_token у init.conf або прив'яжіть пристрій через /bind/uaflix");
                return null;
            }

            // 4. login/passwd з init.conf — лише якщо токенів немає взагалі
            if (!string.IsNullOrWhiteSpace(_init?.login) && !string.IsNullOrWhiteSpace(_init?.passwd))
            {
                // анти-спам: не смикаємо /auth/login на кожен запит
                string throttleKey = $"lme_uaflix:login_throttle:{TokenKey}";
                if (_memoryCache != null && _memoryCache.TryGetValue(throttleKey, out _))
                    return null;

                var outcome = await LoginAsync(_init.login, _init.passwd);
                if (outcome.session != null)
                    return outcome.session;

                if (string.Equals(outcome.status, "pin_required", StringComparison.OrdinalIgnoreCase))
                {
                    _memoryCache?.Set(throttleKey, 1, TimeSpan.FromMinutes(10));
                    _onLog?.Invoke($"[lme_uaflix] Auth: акаунт захищено 2FA (email_hint={outcome.emailHint}), автоматичний вхід неможливий — використайте /bind/uaflix або задайте token/refresh_token в init.conf");
                }
                else
                {
                    _memoryCache?.Set(throttleKey, 1, TimeSpan.FromSeconds(60));
                    _onLog?.Invoke($"[lme_uaflix] Auth: вхід за login/passwd не вдався ({outcome.error})");
                }

                return null;
            }

            return null;
        }

        public async ValueTask<string> GetAccessTokenAsync(bool forceRefresh = false, string staleAccessToken = null)
        {
            var session = await GetValidSessionAsync(forceRefresh, staleAccessToken);
            return session?.accessToken;
        }

        private static bool IsAccessValid(UaflixSession session)
            => session != null
               && !string.IsNullOrWhiteSpace(session.accessToken)
               && session.accessExpiresAtUtc > DateTime.UtcNow.AddSeconds(AccessTokenMarginSeconds);

        private static bool HasAnyToken(UaflixSession session)
            => session != null
               && (!string.IsNullOrWhiteSpace(session.accessToken) || !string.IsNullOrWhiteSpace(session.refreshToken));

        /// <summary>
        /// Забезпечує свіжий access-токен. Refresh — строго single-flight на ключ конфігу,
        /// щоб не зламати ротацію refresh-токена.
        /// </summary>
        private async Task<FreshOutcome> EnsureFreshAsync(UaflixSession session, bool forceRefresh, bool isBind, string staleAccessToken = null)
        {
            if (session == null)
                return FreshOutcome.Invalid();

            if (!forceRefresh && IsAccessValid(session))
                return FreshOutcome.Success(session);

            var gate = RefreshGates.GetOrAdd(TokenKey, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                UaflixSession latest;
                if (isBind)
                {
                    var record = _aesGcmKey != null ? UaflixBindCrypto.TryLoadRecord(_aesGcmKey) : null;
                    if (record == null || record.needs_rebind)
                        return FreshOutcome.Invalid();

                    latest = ToSession(record);
                }
                else
                {
                    latest = LoadStoredSession() ?? session;
                }

                // інший потік уже ротував пару, поки ми чекали на lock
                if (!string.IsNullOrWhiteSpace(latest.refreshToken)
                    && !string.Equals(latest.refreshToken, session.refreshToken, StringComparison.Ordinal)
                    && IsAccessValid(latest))
                    return FreshOutcome.Success(latest);

                // після 401 інший потік уже оновив access-токен — не ротуємо ще раз
                if (!string.IsNullOrWhiteSpace(staleAccessToken)
                    && !string.IsNullOrWhiteSpace(latest.accessToken)
                    && !string.Equals(latest.accessToken, staleAccessToken, StringComparison.Ordinal)
                    && IsAccessValid(latest))
                    return FreshOutcome.Success(latest);

                if (!forceRefresh && IsAccessValid(latest))
                    return FreshOutcome.Success(latest);

                if (string.IsNullOrWhiteSpace(latest.refreshToken))
                {
                    if (isBind)
                    {
                        await MarkBindRebindRequiredAsync();
                        _onLog?.Invoke("[lme_uaflix] Auth: bind-сесія без refresh_token, потрібна повторна прив'язка");
                    }

                    return FreshOutcome.Invalid();
                }

                var outcome = await RefreshCoreAsync(latest.refreshToken);
                if (outcome.status == RefreshStatus.Ok)
                {
                    var refreshed = new UaflixSession
                    {
                        accessToken = outcome.session.accessToken,
                        refreshToken = outcome.session.refreshToken ?? latest.refreshToken,
                        accessExpiresAtUtc = outcome.session.accessExpiresAtUtc,
                        refreshExpiresAtUtc = outcome.session.refreshExpiresAtUtc != default ? outcome.session.refreshExpiresAtUtc : latest.refreshExpiresAtUtc,
                        installationId = latest.installationId ?? GetOrCreateInstallationId(),
                        deviceName = latest.deviceName,
                        source = latest.source,
                        updatedAtUtc = DateTime.UtcNow
                    };

                    await SaveSessionAsync(refreshed, isBind);
                    _onLog?.Invoke($"[lme_uaflix] Auth: access_token оновлено через /auth/refresh (source={refreshed.source})");
                    return FreshOutcome.Success(refreshed);
                }

                if (outcome.status == RefreshStatus.Invalid)
                {
                    if (isBind)
                        await MarkBindRebindRequiredAsync();

                    _onLog?.Invoke($"[lme_uaflix] Auth: refresh відхилено ({outcome.errorCode}) — потрібна повторна прив'язка через /bind/uaflix");
                    return FreshOutcome.Invalid();
                }

                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/refresh тимчасова помилка ({outcome.errorCode})");
                return FreshOutcome.Transient();
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task<RefreshOutcome> RefreshCoreAsync(string refreshToken)
        {
            if (string.IsNullOrWhiteSpace(refreshToken))
                return new RefreshOutcome { status = RefreshStatus.Invalid, errorCode = "missing_refresh_token" };

            try
            {
                var (status, content) = await PostJsonAsync("/auth/refresh", new { refresh_token = refreshToken });
                if (status == 0)
                    return new RefreshOutcome { status = RefreshStatus.TransientError, errorCode = "no_response" };

                if (status < 200 || status >= 300)
                {
                    var err = TryReadError(content);
                    _onLog?.Invoke($"[lme_uaflix] Auth: /auth/refresh status={status}, error={err?.code}, message={err?.message}");

                    bool invalid = status == 400 || status == 401 || status == 403 || IsInvalidRefreshCode(err?.code);
                    return new RefreshOutcome
                    {
                        status = invalid ? RefreshStatus.Invalid : RefreshStatus.TransientError,
                        errorCode = err?.code ?? $"http_{status}"
                    };
                }

                var parsed = JsonSerializer.Deserialize<UaflixTokenResponse>(content, JsonOptions);
                if (parsed == null || string.IsNullOrWhiteSpace(parsed.access_token))
                    return new RefreshOutcome { status = RefreshStatus.TransientError, errorCode = "invalid_response" };

                return new RefreshOutcome
                {
                    status = RefreshStatus.Ok,
                    session = SessionFromTokens(parsed, SourceInit, null, null)
                };
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка /auth/refresh - {ex.Message}");
                return new RefreshOutcome { status = RefreshStatus.TransientError, errorCode = "exception" };
            }
        }

        private static bool IsInvalidRefreshCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return false;

            return code.Equals("refresh_token_invalid", StringComparison.OrdinalIgnoreCase)
                || code.Equals("refresh_token_reused", StringComparison.OrdinalIgnoreCase)
                || code.Equals("refresh_token_expired", StringComparison.OrdinalIgnoreCase)
                || code.Equals("invalid_grant", StringComparison.OrdinalIgnoreCase)
                || code.Equals("session_revoked", StringComparison.OrdinalIgnoreCase)
                || code.Equals("token_revoked", StringComparison.OrdinalIgnoreCase);
        }

        private static UaflixSession SessionFromTokens(UaflixTokenPair tokens, string source, string installationId, string deviceName)
        {
            if (tokens == null || string.IsNullOrWhiteSpace(tokens.access_token))
                return null;

            return new UaflixSession
            {
                accessToken = tokens.access_token,
                refreshToken = tokens.refresh_token,
                accessExpiresAtUtc = ParseUtc(tokens.access_expires_at) ?? DateTime.UtcNow.AddMinutes(15),
                refreshExpiresAtUtc = ParseUtc(tokens.refresh_expires_at) ?? DateTime.MinValue,
                installationId = installationId,
                deviceName = deviceName,
                source = source,
                updatedAtUtc = DateTime.UtcNow
            };
        }

        private static UaflixSession ToSession(UaflixBindRecord record)
        {
            DateTime accessExpires = record.access_expires_at_utc != default
                ? record.access_expires_at_utc
                : record.expires_at_utc;

            return new UaflixSession
            {
                accessToken = record.access_token,
                refreshToken = record.refresh_token,
                accessExpiresAtUtc = NormalizeUtc(accessExpires),
                refreshExpiresAtUtc = NormalizeUtc(record.refresh_expires_at_utc),
                installationId = record.installation_id,
                deviceName = record.device_name,
                source = string.IsNullOrWhiteSpace(record.source) ? SourceBind : record.source,
                updatedAtUtc = NormalizeUtc(record.updated_at_utc)
            };
        }

        private static UaflixBindRecord ToRecord(UaflixSession session)
        {
            return new UaflixBindRecord
            {
                access_token = session.accessToken,
                refresh_token = session.refreshToken,
                installation_id = session.installationId,
                device_name = session.deviceName,
                source = session.source ?? SourceBind,
                access_expires_at_utc = session.accessExpiresAtUtc,
                refresh_expires_at_utc = session.refreshExpiresAtUtc,
                expires_at_utc = session.accessExpiresAtUtc,
                updated_at_utc = DateTime.UtcNow,
                needs_rebind = false
            };
        }

        private static DateTime NormalizeUtc(DateTime value)
        {
            if (value == default)
                return DateTime.MinValue;

            if (value.Kind == DateTimeKind.Utc)
                return value;

            if (value.Kind == DateTimeKind.Local)
                return value.ToUniversalTime();

            return DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        private async Task<bool> SaveSessionAsync(UaflixSession session, bool isBind)
        {
            if (session == null || string.IsNullOrWhiteSpace(session.accessToken))
                return false;

            session.updatedAtUtc = DateTime.UtcNow;

            if (isBind || string.Equals(session.source, SourceBind, StringComparison.Ordinal))
            {
                if (_aesGcmKey == null)
                {
                    _onLog?.Invoke("[lme_uaflix] Auth: немає aesGcmKey — bind-сесію неможливо зберегти");
                    return false;
                }

                await FileLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    bool saved = UaflixBindCrypto.SaveRecord(_aesGcmKey, ToRecord(session));
                    if (!saved)
                        _onLog?.Invoke("[lme_uaflix] Auth: не вдалося записати bind-конфіг");
                    return saved;
                }
                finally
                {
                    FileLock.Release();
                }
            }

            SessionStore[TokenKey] = session;
            await SaveStoredSessionToDiskAsync(session);
            return true;
        }

        private async Task MarkBindRebindRequiredAsync()
        {
            if (_aesGcmKey == null)
                return;

            await FileLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var record = UaflixBindCrypto.TryLoadRecord(_aesGcmKey) ?? new UaflixBindRecord();
                record.access_token = null;
                record.refresh_token = null;
                record.needs_rebind = true;
                record.updated_at_utc = DateTime.UtcNow;
                UaflixBindCrypto.SaveRecord(_aesGcmKey, record);
            }
            finally
            {
                FileLock.Release();
            }

            SessionStore.TryRemove(TokenKey, out _);
        }

        private UaflixSession LoadStoredSession()
        {
            if (SessionStore.TryGetValue(TokenKey, out var cached) && HasAnyToken(cached))
                return cached;

            try
            {
                if (!File.Exists(AuthFilePath))
                    return null;

                string json = File.ReadAllText(AuthFilePath);
                if (string.IsNullOrWhiteSpace(json))
                    return null;

                var fromDisk = JsonSerializer.Deserialize<UaflixSession>(json, JsonOptions);
                if (!HasAnyToken(fromDisk))
                    return null;

                fromDisk.accessExpiresAtUtc = NormalizeUtc(fromDisk.accessExpiresAtUtc);
                fromDisk.refreshExpiresAtUtc = NormalizeUtc(fromDisk.refreshExpiresAtUtc);
                if (string.IsNullOrWhiteSpace(fromDisk.source))
                    fromDisk.source = SourceInitLogin;

                SessionStore[TokenKey] = fromDisk;
                return fromDisk;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка читання сесії {AuthFilePath} - {ex.Message}");
                return null;
            }
        }

        private async Task SaveStoredSessionToDiskAsync(UaflixSession session)
        {
            try
            {
                await FileLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    Directory.CreateDirectory("cache");
                    string payload = JsonSerializer.Serialize(session);
                    string tmpPath = $"{AuthFilePath}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.WriteAllText(tmpPath, payload, Encoding.UTF8);
                        File.Move(tmpPath, AuthFilePath, overwrite: true);
                    }
                    finally
                    {
                        try
                        {
                            if (File.Exists(tmpPath))
                                File.Delete(tmpPath);
                        }
                        catch
                        {
                        }
                    }
                }
                finally
                {
                    FileLock.Release();
                }
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка запису сесії {AuthFilePath} - {ex.Message}");
            }
        }

        private async Task ClearStoredSessionAsync()
        {
            SessionStore.TryRemove(TokenKey, out _);

            await FileLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (File.Exists(AuthFilePath))
                    File.Delete(AuthFilePath);
            }
            catch
            {
            }
            finally
            {
                FileLock.Release();
            }
        }

        private async Task ClearLocalAuthAsync()
        {
            await ClearStoredSessionAsync();

            if (_aesGcmKey != null)
                UaflixBindCrypto.DeleteRecord(_aesGcmKey);
        }

        private string LoadCurrentRefreshToken()
        {
            if (_aesGcmKey != null)
            {
                try
                {
                    var record = UaflixBindCrypto.TryLoadRecord(_aesGcmKey);
                    if (!string.IsNullOrWhiteSpace(record?.refresh_token))
                        return record.refresh_token;
                }
                catch
                {
                }
            }

            var stored = LoadStoredSession();
            if (!string.IsNullOrWhiteSpace(stored?.refreshToken))
                return stored.refreshToken;

            if (!string.IsNullOrWhiteSpace(_init?.refresh_token))
                return _init.refresh_token;

            return null;
        }
        #endregion

        #region Логін / 2FA / Logout
        /// <summary>POST /v1/auth/login (логін/пароль + 2FA).</summary>
        public async Task<UaflixLoginOutcome> LoginAsync(string login, string password, string deviceName = null)
        {
            if (string.IsNullOrWhiteSpace(login) || string.IsNullOrWhiteSpace(password))
                return new UaflixLoginOutcome { status = "error", error = "missing_credentials" };

            string resolvedDeviceName = ResolveDeviceName(deviceName);
            string installationId = GetOrCreateInstallationId();

            var payload = new
            {
                login_or_email = login.Trim(),
                password,
                device = new
                {
                    installation_id = installationId,
                    name = resolvedDeviceName,
                    kind = "tv"
                }
            };

            var (status, content) = await PostJsonAsync("/auth/login", payload);
            if (status == 0)
            {
                _onLog?.Invoke("[lme_uaflix] Auth: /auth/login немає відповіді");
                return new UaflixLoginOutcome { status = "error", error = "no_response" };
            }

            if (status < 200 || status >= 300)
            {
                var err = TryReadError(content);
                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/login status={status}, error={err?.code}, message={err?.message}");
                return new UaflixLoginOutcome { status = "error", error = err?.code ?? $"http_{status}" };
            }

            UaflixSessionResponse resp;
            try
            {
                resp = JsonSerializer.Deserialize<UaflixSessionResponse>(content, JsonOptions);
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/login помилка розбору відповіді - {ex.Message}");
                return new UaflixLoginOutcome { status = "error", error = "invalid_response" };
            }

            if (resp == null)
                return new UaflixLoginOutcome { status = "error", error = "invalid_response" };

            if (string.Equals(resp.status, "pin_required", StringComparison.OrdinalIgnoreCase))
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/login pin_required, email_hint={resp.email_hint}, expires_in={resp.expires_in}");
                return new UaflixLoginOutcome
                {
                    status = "pin_required",
                    pendingToken = resp.pending_token,
                    emailHint = resp.email_hint,
                    expiresIn = resp.expires_in
                };
            }

            if (resp.tokens != null && !string.IsNullOrWhiteSpace(resp.tokens.access_token))
            {
                var session = SessionFromTokens(resp.tokens, SourceInitLogin, installationId, resolvedDeviceName);
                await SaveSessionAsync(session, isBind: false);
                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/login logged_in, devices.limit_reached={resp.devices?.limit_reached}, devices.signed_out={resp.devices?.signed_out}");
                return new UaflixLoginOutcome { status = "logged_in", session = session, devices = resp.devices };
            }

            _onLog?.Invoke($"[lme_uaflix] Auth: /auth/login неочікуваний status={resp.status}");
            return new UaflixLoginOutcome { status = "error", error = resp.status ?? "unexpected_status" };
        }

        /// <summary>POST /v1/auth/2fa/verify (PIN — 5 цифр).</summary>
        public async Task<UaflixLoginOutcome> VerifyPinAsync(string pendingToken, string pin, string deviceName = null)
        {
            if (string.IsNullOrWhiteSpace(pendingToken))
                return new UaflixLoginOutcome { status = "error", error = "missing_pending_token" };

            string normalizedPin = pin?.Trim();
            if (string.IsNullOrWhiteSpace(normalizedPin) || normalizedPin.Length != 5 || !normalizedPin.All(char.IsDigit))
                return new UaflixLoginOutcome { status = "error", error = "invalid_pin" };

            string resolvedDeviceName = ResolveDeviceName(deviceName);
            string installationId = GetOrCreateInstallationId();

            var payload = new
            {
                pending_token = pendingToken,
                pin = normalizedPin,
                device = new
                {
                    installation_id = installationId,
                    name = resolvedDeviceName,
                    kind = "tv"
                }
            };

            var (status, content) = await PostJsonAsync("/auth/2fa/verify", payload);
            if (status == 0)
            {
                _onLog?.Invoke("[lme_uaflix] Auth: /auth/2fa/verify немає відповіді");
                return new UaflixLoginOutcome { status = "error", error = "no_response" };
            }

            if (status < 200 || status >= 300)
            {
                var err = TryReadError(content);
                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/2fa/verify status={status}, error={err?.code}, message={err?.message}");
                return new UaflixLoginOutcome { status = "error", error = err?.code ?? $"http_{status}" };
            }

            UaflixSessionResponse resp;
            try
            {
                resp = JsonSerializer.Deserialize<UaflixSessionResponse>(content, JsonOptions);
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/2fa/verify помилка розбору відповіді - {ex.Message}");
                return new UaflixLoginOutcome { status = "error", error = "invalid_response" };
            }

            if (resp?.tokens != null && !string.IsNullOrWhiteSpace(resp.tokens.access_token))
            {
                var session = SessionFromTokens(resp.tokens, SourceInitLogin, installationId, resolvedDeviceName);
                await SaveSessionAsync(session, isBind: false);
                _onLog?.Invoke($"[lme_uaflix] Auth: /auth/2fa/verify logged_in, devices.limit_reached={resp.devices?.limit_reached}, devices.signed_out={resp.devices?.signed_out}");
                return new UaflixLoginOutcome { status = "logged_in", session = session, devices = resp.devices };
            }

            _onLog?.Invoke($"[lme_uaflix] Auth: /auth/2fa/verify не повернув токени");
            return new UaflixLoginOutcome { status = "error", error = "invalid_response" };
        }

        /// <summary>
        /// POST /v1/auth/2fa/resend. Тільки як явна дія користувача: кожен виклик інвалідує попередній PIN.
        /// </summary>
        public async Task<bool> ResendPinAsync(string pendingToken)
        {
            if (string.IsNullOrWhiteSpace(pendingToken))
                return false;

            var (status, content) = await PostJsonAsync("/auth/2fa/resend", new { pending_token = pendingToken });
            if (status >= 200 && status < 300)
            {
                _onLog?.Invoke("[lme_uaflix] Auth: /auth/2fa/resend ok");
                return true;
            }

            var err = TryReadError(content);
            _onLog?.Invoke($"[lme_uaflix] Auth: /auth/2fa/resend status={status}, error={err?.code}");
            return false;
        }

        /// <summary>
        /// POST /v1/auth/logout або /auth/logout-all. Без refreshToken — використовує поточну сесію конфігу.
        /// </summary>
        public async Task<bool> LogoutAsync(string refreshToken = null, bool all = false)
        {
            string token = !string.IsNullOrWhiteSpace(refreshToken) ? refreshToken : LoadCurrentRefreshToken();
            if (string.IsNullOrWhiteSpace(token))
            {
                _onLog?.Invoke("[lme_uaflix] Auth: /auth/logout — немає refresh_token");
                return false;
            }

            var (ok, rejected) = await SendLogoutAsync(token, all);
            if (ok || rejected)
                await ClearLocalAuthAsync();

            return ok;
        }

        private async Task<(bool ok, bool rejected)> SendLogoutAsync(string refreshToken, bool all)
        {
            if (string.IsNullOrWhiteSpace(refreshToken))
                return (false, false);

            try
            {
                string path = all ? "/auth/logout-all" : "/auth/logout";
                var (status, content) = await PostJsonAsync(path, new { refresh_token = refreshToken });
                if (status >= 200 && status < 300)
                {
                    _onLog?.Invoke($"[lme_uaflix] Auth: {path} ok");
                    return (true, false);
                }

                var err = TryReadError(content);
                _onLog?.Invoke($"[lme_uaflix] Auth: {path} status={status}, error={err?.code}");
                return (false, status == 400 || status == 401 || status == 403);
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка /auth/logout - {ex.Message}");
                return (false, false);
            }
        }
        #endregion

        #region Device-auth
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

        public async Task<UaflixDeviceStartResponse> StartDeviceAuthAsync(string deviceName = null)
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
                        name = ResolveDeviceName(deviceName),
                        kind = "tv"
                    }
                };

                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                var response = await Http.BasePost(url, content,
                    timeoutSeconds: 20,
                    headers: BuildHeaders(),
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
                var headers = BuildHeaders();
                headers.Add(new HeadersModel("X-Device-Secret", secret));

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

                string pollStatus = string.IsNullOrWhiteSpace(poll.status) ? "pending" : poll.status.Trim().ToLowerInvariant();
                if (pollStatus == "approved")
                {
                    // approved приходить один раз: токени треба зберегти атомарно й зупинити полінг
                    if (poll.tokens == null || string.IsNullOrWhiteSpace(poll.tokens.access_token))
                    {
                        DeviceAuthSessions.TryRemove(key, out _);
                        poll.status = "expired";
                        poll.error = "approved_without_tokens";
                        _onLog?.Invoke("[lme_uaflix] Auth: /auth/device/poll approved без tokens");
                        return poll;
                    }

                    var newSession = SessionFromTokens(poll.tokens, SourceBind, GetOrCreateInstallationId(), ResolveDeviceName(null));

                    // бест-ефект: відкликаємо попередню bind-сесію, якщо вона відрізняється
                    if (_aesGcmKey != null)
                    {
                        var previous = UaflixBindCrypto.TryLoadRecord(_aesGcmKey);
                        if (previous != null
                            && !string.IsNullOrWhiteSpace(previous.refresh_token)
                            && !string.Equals(previous.refresh_token, newSession.refreshToken, StringComparison.Ordinal))
                        {
                            await SendLogoutAsync(previous.refresh_token, all: false);
                        }
                    }

                    bool saved = await SaveSessionAsync(newSession, isBind: true);
                    DeviceAuthSessions.TryRemove(key, out _);

                    if (!saved)
                    {
                        poll.status = "error";
                        poll.error = "save_failed";
                        _onLog?.Invoke("[lme_uaflix] Auth: /auth/device/poll approved, але bind-сесію не збережено");
                        return poll;
                    }

                    poll.status = "approved";
                    _onLog?.Invoke($"[lme_uaflix] Auth: /auth/device/poll approved, bind-сесію збережено, access_expires_at={newSession.accessExpiresAtUtc:O}, limit_reached={poll.devices?.limit_reached}, signed_out={poll.devices?.signed_out}");
                    return poll;
                }

                if (pollStatus == "expired")
                {
                    DeviceAuthSessions.TryRemove(key, out _);
                    _onLog?.Invoke("[lme_uaflix] Auth: /auth/device/poll expired");
                }

                poll.status = pollStatus;
                return poll;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка /auth/device/poll - {ex.Message}");
                return null;
            }
        }
        #endregion

        #region HTTP
        private static List<HeadersModel> BuildHeaders()
        {
            return new List<HeadersModel>
            {
                new HeadersModel("User-Agent", "Mozilla/5.0"),
                new HeadersModel("Accept", "application/json"),
                new HeadersModel("X-Client-Info", ClientInfo)
            };
        }

        private async Task<(int status, string content)> PostJsonAsync(string path, object payload)
        {
            try
            {
                string url = $"{ApiBaseUrl}{path}";
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                var response = await Http.BasePost(url, content,
                    timeoutSeconds: 20,
                    headers: BuildHeaders(),
                    proxy: _proxyManager?.Get(),
                    statusCodeOK: false);

                if (response.response == null)
                    return (0, null);

                return ((int)response.response.StatusCode, response.content);
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"[lme_uaflix] Auth: помилка POST {path} - {ex.Message}");
                return (0, null);
            }
        }

        public void ApplyBearerHeader(List<HeadersModel> headers, string accessToken)
        {
            if (headers == null || string.IsNullOrWhiteSpace(accessToken))
                return;

            headers.RemoveAll(h => h.name.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
            headers.Add(new HeadersModel("Authorization", $"Bearer {accessToken}"));
        }
        #endregion

        #region Парсинг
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
        #endregion
    }
}
