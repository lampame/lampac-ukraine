using System;
using Shared.Models.Online.Settings;

namespace LME.Uaflix.Models
{
    public class UaflixSettings : OnlinesSettings, ICloneable
    {
        public UaflixSettings(string plugin, string host, string apihost = null, bool useproxy = false, string token = null, bool enable = true, bool streamproxy = false, bool rip = false, bool forceEncryptToken = false, string rch_access = null, string stream_access = null)
            : base(plugin, host, apihost, useproxy, token, enable, streamproxy, rip, forceEncryptToken, rch_access, stream_access)
        {
        }

        public string login { get; set; }

        public string passwd { get; set; }

        public string access_token { get; set; }

        public string refresh_token { get; set; }

        public string installation_id { get; set; }

        /// <summary>Ім'я пристрою для device-auth/логіну (за замовчуванням "Lampac TV").</summary>
        public string device_name { get; set; }

        /// <summary>
        /// Дозволити падіння на init.conf, якщо bind-сесія недійсна.
        /// За замовчуванням false: при невалідному bind показуємо помилку/вимогу переприв'язки.
        /// </summary>
        public bool allow_init_fallback { get; set; }

        public new UaflixSettings Clone()
        {
            return (UaflixSettings)MemberwiseClone();
        }

        object ICloneable.Clone()
        {
            return MemberwiseClone();
        }
    }
}
