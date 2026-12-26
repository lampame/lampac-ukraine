using System;

namespace LME.Uaflix.Models
{
    /// <summary>
    /// Уніфікована сесія UAFlix API v1: використовується і для device-auth (bind),
    /// і для токенів/логіну з init.conf.
    /// </summary>
    public sealed class UaflixSession
    {
        public string accessToken { get; set; }
        public string refreshToken { get; set; }
        public DateTime accessExpiresAtUtc { get; set; }
        public DateTime refreshExpiresAtUtc { get; set; }
        public string installationId { get; set; }
        public string deviceName { get; set; }

        /// <summary>bind | init | init-login</summary>
        public string source { get; set; }

        public DateTime updatedAtUtc { get; set; }
    }

    public sealed class UaflixDeviceRequest
    {
        public string installation_id { get; set; }
        public string name { get; set; }
        public string kind { get; set; } = "tv";
    }

    public sealed class UaflixAccountInfo
    {
        public string id { get; set; }
        public string email { get; set; }
        public string login { get; set; }
        public string name { get; set; }
    }

    public sealed class UaflixDevicesInfo
    {
        public bool? limit_reached { get; set; }
        public int? signed_out { get; set; }
    }

    /// <summary>
    /// Відповідь /v1/auth/login, /v1/auth/2fa/verify:
    /// {"status":"logged_in","account":{...},"tokens":{...},"devices":{...}}
    /// або {"status":"pin_required","pending_token":"...","email_hint":"...","expires_in":300}.
    /// </summary>
    public sealed class UaflixSessionResponse
    {
        public string status { get; set; }
        public UaflixAccountInfo account { get; set; }
        public UaflixTokenPair tokens { get; set; }
        public UaflixDevicesInfo devices { get; set; }
        public string pending_token { get; set; }
        public string email_hint { get; set; }
        public int? expires_in { get; set; }
        public UaflixErrorBody error { get; set; }
    }

    /// <summary>Результат LoginAsync / VerifyPinAsync для викликів з коду модуля.</summary>
    public sealed class UaflixLoginOutcome
    {
        /// <summary>logged_in | pin_required | error</summary>
        public string status { get; set; }
        public UaflixSession session { get; set; }
        public string pendingToken { get; set; }
        public string emailHint { get; set; }
        public int? expiresIn { get; set; }
        public UaflixDevicesInfo devices { get; set; }
        public string error { get; set; }
    }
}
