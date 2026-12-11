using System;
using System.Security.Cryptography;
using System.Text;

namespace SXBR.Bans
{
    /// <summary>
    /// Entry HMACs let two hosts check for an overlapping ban without exchanging the original.
    /// Each sharing relation has its own key (from the dashboard settings). Local matching uses plain values, no hash.
    /// </summary>
    public static class BanHasher
    {
        public static string Hmac(BanTargetType type, string target, byte[] key)
        {
            if (key == null || key.Length == 0) throw new ArgumentException("A relation key is required.", nameof(key));
            var data = Encoding.UTF8.GetBytes(type + "|" + Normalize(type, target));
            using (var hmac = new HMACSHA256(key))
                return ToHex(hmac.ComputeHash(data));
        }

        /// <summary>Canonical form used for local matching and HMAC input. Partners must normalize the same way.</summary>
        public static string Normalize(BanTargetType type, string target)
        {
            target = (target ?? "").Trim().ToLowerInvariant();
            // IPv4-mapped IPv6 (e.g. ::ffff:203.0.113.5) is the same address as the plain IPv4 form.
            if (type == BanTargetType.IP && target.StartsWith("::ffff:") && target.IndexOf('.') > 0)
                target = target.Substring(7);
            return target;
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
