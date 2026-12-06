// The phone's key for the TV's LAN API (docs/phone-api.md, section 2): an id and a secret, nothing else.
// The owner's build embeds it at build time (-p:PhoneKeyPath, see Direct.Phone.csproj); a build without it has none and
// shows "Not paired". Platform-neutral (C# 8): compiled by the phone app and by tests/.
using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using Ru7100.Core.Api;

namespace Direct.Phone.Client
{
    public sealed class PhoneKey
    {
        public const string ResourceName = "Direct.Phone.phone-key.json";

        public PhoneKey(string id, byte[] secret)
        {
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("Key id is required", nameof(id));
            if (secret == null || secret.Length < 32) throw new ArgumentException("Key secret must be at least 32 bytes", nameof(secret));
            Id = id;
            Secret = (byte[])secret.Clone();
        }

        public string Id { get; }
        public byte[] Secret { get; }

        /// {"id": "phone-owner", "secret": "<base64>"}; null when the text is not such a key.
        public static PhoneKey Parse(string json)
        {
            try
            {
                var root = ApiJson.Parse(json ?? "") as JObject;
                var id = (string)root?["id"];
                var secret = Convert.FromBase64String((string)root?["secret"] ?? "");
                return string.IsNullOrEmpty(id) || secret.Length < 32 ? null : new PhoneKey(id, secret);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// The key embedded in the app at build time, or null for a build without one.
        public static PhoneKey FromAssembly(Assembly assembly)
        {
            using (var stream = assembly?.GetManifestResourceStream(ResourceName))
            {
                if (stream == null) return null;
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return Parse(reader.ReadToEnd());
            }
        }
    }

    /// Signs one request exactly as the TV checks it (core/Api/ApiAuth.cs): a fresh time and nonce per attempt.
    public static class RequestSigner
    {
        private const string NonceAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

        public sealed class SignedHeaders
        {
            public string Key { get; set; }
            public string Time { get; set; }
            public string Nonce { get; set; }
            public string Signature { get; set; }
        }

        public static SignedHeaders Sign(PhoneKey key, string method, string path, byte[] body, DateTimeOffset now, string nonce = null)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            var time = now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            nonce = nonce ?? NewNonce();
            return new SignedHeaders
            {
                Key = key.Id,
                Time = time,
                Nonce = nonce,
                Signature = ApiAuthenticator.Sign(key.Secret, method, path, time, nonce, body ?? new byte[0]),
            };
        }

        /// 24 characters from [A-Za-z0-9] (the TV accepts 16-64 of [A-Za-z0-9_-]).
        public static string NewNonce()
        {
            var bytes = new byte[24];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            var chars = new char[bytes.Length];
            for (var i = 0; i < bytes.Length; i++) chars[i] = NonceAlphabet[bytes[i] % NonceAlphabet.Length];
            return new string(chars);
        }
    }
}
