using System;
using System.Security.Cryptography;
using System.Text;

namespace SXBR.Bans
{
    /// <summary>
    /// Hashes a ban target so overlap can be checked without the original.
    /// With a key from the server config it is HMAC-SHA256, otherwise plain SHA-256 (until the key is configured).
    /// </summary>
    public static class BanHasher
    {
        public static string Hash(BanTargetType type, string target, byte[] key)
        {
            var data = Encoding.UTF8.GetBytes(type + "|" + Normalize(type, target));
            byte[] digest;
            if (key != null && key.Length > 0)
            {
                using (var hmac = new HMACSHA256(key))
                    digest = hmac.ComputeHash(data);
            }
            else
            {
                using (var sha = SHA256.Create())
                    digest = sha.ComputeHash(data);
            }
            return ToHex(digest);
        }

        public static string Normalize(BanTargetType type, string target)
        {
            target = (target ?? "").Trim();
            return type == BanTargetType.UserId ? target.ToLowerInvariant() : target;
        }

        /// <summary>Masks a target for display: keeps the start of a user ID and the first two octets of an IPv4 address.</summary>
        public static string Mask(BanTargetType type, string target)
        {
            if (string.IsNullOrEmpty(target)) return target;
            if (type == BanTargetType.IP)
            {
                var parts = target.Split('.');
                if (parts.Length == 4) return parts[0] + "." + parts[1] + ".*.*";
                var colon = target.IndexOf(':');
                return colon > 0 ? target.Substring(0, colon) + ":****" : "****";
            }
            var at = target.IndexOf('@');
            var id = at >= 0 ? target.Substring(0, at) : target;
            var suffix = at >= 0 ? target.Substring(at) : "";
            var keep = Math.Min(7, id.Length / 2);
            return id.Substring(0, keep) + new string('*', Math.Max(4, id.Length - keep)) + suffix;
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
