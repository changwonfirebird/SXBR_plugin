using System;
using System.Collections.Generic;
using System.Linq;
using LabApi.Features.Wrappers;

namespace SXBR.Bans
{
    /// <summary>The game's own ban list (BanHandler). Call only on the main thread.</summary>
    internal static class GameBans
    {
        public const string Issuer = "SXBR";

        /// <summary>Game expiry ticks at or past this year are treated as permanent.</summary>
        private static readonly long PermanentFromTicks = new DateTime(3000, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        public static bool TryMap(BanHandler.BanType banType, out BanTargetType type)
        {
            type = banType == BanHandler.BanType.IP ? BanTargetType.IP : BanTargetType.USER_ID;
            return banType == BanHandler.BanType.IP || banType == BanHandler.BanType.UserId;
        }

        public static BanHandler.BanType ToGame(BanTargetType type)
            => type == BanTargetType.IP ? BanHandler.BanType.IP : BanHandler.BanType.UserId;

        public static DateTimeOffset FromTicks(long ticks)
            => ticks <= 0 ? DateTimeOffset.UtcNow : new DateTimeOffset(new DateTime(Math.Min(ticks, DateTime.MaxValue.Ticks), DateTimeKind.Utc));

        public static DateTimeOffset? ExpiryFromTicks(long ticks)
            => ticks >= PermanentFromTicks ? (DateTimeOffset?)null : FromTicks(ticks);

        public static long ExpiryToTicks(DateTimeOffset? expires)
            => expires == null ? DateTime.MaxValue.Ticks : expires.Value.UtcTicks;

        public static BanRecord ToRecord(BanTargetType type, BanDetails d, BanScope scope, BanSource source) => new BanRecord
        {
            Source = source,
            TargetType = type,
            Target = BanTarget.Normalize(type, d.Id),
            Nickname = d.OriginalName,
            Reason = d.Reason,
            IssuedAt = FromTicks(d.IssuanceTime),
            ExpiresAt = ExpiryFromTicks(d.Expires),
            Scope = scope,
        };

        /// <summary>All active bans in the game's ban files.</summary>
        public static List<BanRecord> ReadAll(BanScope scope)
        {
            var now = DateTimeOffset.UtcNow;
            var result = new List<BanRecord>();
            foreach (var t in new[] { BanTargetType.USER_ID, BanTargetType.IP })
            {
                foreach (var d in BanHandler.GetBans(ToGame(t)) ?? new List<BanDetails>())
                {
                    if (d == null || string.IsNullOrEmpty(d.Id)) continue;
                    var r = ToRecord(t, d, scope, BanSource.Local);
                    if (r.IsActive(now)) result.Add(r);
                }
            }
            return result;
        }

        /// <summary>True if the game already holds an active ban on this target.</summary>
        public static bool IsBanned(BanTargetType type, string normalizedTarget)
        {
            var now = DateTimeOffset.UtcNow;
            return (BanHandler.GetBans(ToGame(type)) ?? new List<BanDetails>())
                .Any(d => d != null && BanTarget.Normalize(type, d.Id) == normalizedTarget && (ExpiryFromTicks(d.Expires) ?? DateTimeOffset.MaxValue) > now);
        }

        /// <summary>Writes the ban to the game's ban list with the given reason (the payload's reason, or a prefixed one).</summary>
        public static bool Issue(BanPayload p, string reason)
        {
            var details = new BanDetails
            {
                OriginalName = string.IsNullOrEmpty(p.Nickname) ? "Unknown (SXBR)" : p.Nickname,
                Id = p.Target,
                IssuanceTime = DateTime.UtcNow.Ticks,
                Expires = ExpiryToTicks(p.ExpiresAt),
                Reason = reason,
                Issuer = Issuer,
            };
            return BanHandler.IssueBan(details, ToGame(p.TargetType));
        }

        /// <summary>The game's active ban on this target, or null.</summary>
        public static BanDetails FindActive(BanTargetType type, string normalizedTarget)
        {
            var now = DateTimeOffset.UtcNow;
            return (BanHandler.GetBans(ToGame(type)) ?? new List<BanDetails>())
                .FirstOrDefault(d => d != null && BanTarget.Normalize(type, d.Id) == normalizedTarget && (ExpiryFromTicks(d.Expires) ?? DateTimeOffset.MaxValue) > now);
        }

        /// <summary>
        /// Rewrites an existing game ban with a new expiry (null = permanent). Issuing a ban for an Id that is already banned
        /// updates it in place (the game raises BanUpdating/BanUpdated), so name, reason, issuer and issue time stay.
        /// </summary>
        public static bool ChangeExpiry(BanTargetType type, BanDetails current, DateTimeOffset? expires)
        {
            var details = new BanDetails
            {
                OriginalName = current.OriginalName,
                Id = current.Id,
                IssuanceTime = current.IssuanceTime,
                Expires = ExpiryToTicks(expires),
                Reason = current.Reason,
                Issuer = current.Issuer,
            };
            return BanHandler.IssueBan(details, ToGame(type));
        }

        public static void Remove(BanTargetType type, string target) => BanHandler.RemoveBan(target, ToGame(type));

        /// <summary>Disconnects online players matching the target. Northwood staff are never kicked (CSG 7.1.1).</summary>
        public static int KickMatching(BanTargetType type, string normalizedTarget, string reason)
        {
            var kicked = 0;
            foreach (var player in Player.List.ToList())
            {
                if (player == null || !player.IsPlayer || player.IsNorthwoodStaff) continue;
                var value = type == BanTargetType.IP ? player.IpAddress : player.UserId;
                if (string.IsNullOrEmpty(value) || BanTarget.Normalize(type, value) != normalizedTarget) continue;
                player.Disconnect("You have been banned. Reason: " + reason);
                kicked++;
            }
            return kicked;
        }
    }
}
