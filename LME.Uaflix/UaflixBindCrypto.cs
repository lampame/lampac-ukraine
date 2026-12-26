using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LME.Uaflix
{
    /// <summary>
    /// Персональний bind-запис модуля (аналог Kit-конфігу в Lampac).
    /// Зберігається зашифрованим AES-GCM ключем із cookie aesgcmkey.
    /// </summary>
    public sealed class UaflixBindRecord
    {
        public string access_token { get; set; }
        public string refresh_token { get; set; }
        public string installation_id { get; set; }
        public string device_name { get; set; }
        public string source { get; set; }

        /// <summary>Дата оновлення токенів (UTC).</summary>
        public DateTime updated_at_utc { get; set; }

        /// <summary>Легасі-поле: збігається з access_expires_at_utc.</summary>
        public DateTime expires_at_utc { get; set; }

        public DateTime access_expires_at_utc { get; set; }
        public DateTime refresh_expires_at_utc { get; set; }

        /// <summary>Bind існує, але токени відкликано — потрібна повторна прив'язка.</summary>
        public bool needs_rebind { get; set; }
    }

    public static class UaflixBindCrypto
    {
        private const int NonceSize = 12;
        private const int TagSize = 16;

        public static string NormalizeKey(string aesGcmKey)
        {
            if (string.IsNullOrWhiteSpace(aesGcmKey))
                return null;

            string trimmed = aesGcmKey.Trim();
            return trimmed.Length >= 8 ? trimmed : null;
        }

        public static string ComputeKeyMd5(string normalizedKey)
        {
            byte[] bytes = MD5.HashData(Encoding.UTF8.GetBytes(normalizedKey));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        public static string GetBindFilePath(string normalizedKey)
        {
            string md5 = ComputeKeyMd5(normalizedKey);
            string bucket = md5[0].ToString();
            return Path.Combine("cache", "lme_uaflix", "kit", bucket, $"{md5}.bin");
        }

        public static string EncryptPayload(string normalizedKey, string plainText)
        {
            byte[] key = DeriveAes256Key(normalizedKey);
            byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
            byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
            byte[] cipherBytes = new byte[plainBytes.Length];
            byte[] tag = new byte[TagSize];

            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag);

            byte[] output = new byte[NonceSize + TagSize + cipherBytes.Length];
            Buffer.BlockCopy(nonce, 0, output, 0, NonceSize);
            Buffer.BlockCopy(tag, 0, output, NonceSize, TagSize);
            Buffer.BlockCopy(cipherBytes, 0, output, NonceSize + TagSize, cipherBytes.Length);

            return Convert.ToBase64String(output);
        }

        public static string DecryptPayload(string normalizedKey, string base64Payload)
        {
            if (string.IsNullOrWhiteSpace(base64Payload))
                return null;

            byte[] input = Convert.FromBase64String(base64Payload.Trim());
            if (input.Length < NonceSize + TagSize)
                return null;

            byte[] key = DeriveAes256Key(normalizedKey);
            byte[] nonce = new byte[NonceSize];
            byte[] tag = new byte[TagSize];
            byte[] cipherBytes = new byte[input.Length - NonceSize - TagSize];

            Buffer.BlockCopy(input, 0, nonce, 0, NonceSize);
            Buffer.BlockCopy(input, NonceSize, tag, 0, TagSize);
            Buffer.BlockCopy(input, NonceSize + TagSize, cipherBytes, 0, cipherBytes.Length);

            byte[] plainBytes = new byte[cipherBytes.Length];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes);

            return Encoding.UTF8.GetString(plainBytes);
        }

        /// <summary>Атомарний запис: тимчасовий файл + перейменування.</summary>
        public static bool SaveRecord(string aesGcmKey, UaflixBindRecord record)
        {
            string normalizedKey = NormalizeKey(aesGcmKey);
            if (normalizedKey == null || record == null)
                return false;

            record.updated_at_utc = DateTime.UtcNow;

            try
            {
                string json = JsonSerializer.Serialize(record);
                string encrypted = EncryptPayload(normalizedKey, json);

                string path = GetBindFilePath(normalizedKey);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tmpPath, encrypted, Encoding.UTF8);
                    File.Move(tmpPath, path, overwrite: true);
                    return true;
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
            catch
            {
                return false;
            }
        }

        public static UaflixBindRecord TryLoadRecord(string aesGcmKey)
        {
            string normalizedKey = NormalizeKey(aesGcmKey);
            if (normalizedKey == null)
                return null;

            string path = GetBindFilePath(normalizedKey);
            if (!File.Exists(path))
                return null;

            try
            {
                string encrypted = File.ReadAllText(path, Encoding.UTF8);
                string json = DecryptPayload(normalizedKey, encrypted);
                if (string.IsNullOrWhiteSpace(json))
                    return null;

                return JsonSerializer.Deserialize<UaflixBindRecord>(json);
            }
            catch
            {
                return null;
            }
        }

        public static void DeleteRecord(string aesGcmKey)
        {
            string normalizedKey = NormalizeKey(aesGcmKey);
            if (normalizedKey == null)
                return;

            try
            {
                string path = GetBindFilePath(normalizedKey);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        private static byte[] DeriveAes256Key(string normalizedKey)
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(normalizedKey));
        }
    }
}
