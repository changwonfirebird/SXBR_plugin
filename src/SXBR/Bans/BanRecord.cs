using System;

namespace SXBR.Bans
{
    public enum BanTargetType
    {
        USER_ID,
        IP,
    }

    /// <summary>Whether a ban may be propagated from the dashboard.</summary>
    public enum BanScope
    {
        /// <summary>Stays on this server. Listed in the dashboard without content; propagation requests get 403.</summary>
        LOCAL,
        /// <summary>The dashboard may propagate it to groups this group shares with.</summary>
        PUBLIC,
    }

    public enum BanSource
    {
        /// <summary>Issued on this server (or found in the game's ban list).</summary>
        Local,
        /// <summary>Received through SXBR and written to the game's ban list by the plugin. Never propagated again.</summary>
        Sxbr,
    }

    /// <summary>Metadata the plugin keeps for one ban. The game's own ban list stays the source of truth for enforcement.</summary>
    public sealed class BanRecord
    {
        public string BanRef { get; set; } = Guid.NewGuid().ToString("N");
        public BanSource Source { get; set; }
        public BanTargetType TargetType { get; set; }
        /// <summary>Normalized (see <see cref="BanTarget.Normalize"/>).</summary>
        public string Target { get; set; }
        public string Nickname { get; set; }
        public string Reason { get; set; }
        public DateTimeOffset IssuedAt { get; set; }
        /// <summary>Null = permanent.</summary>
        public DateTimeOffset? ExpiresAt { get; set; }
        public BanScope Scope { get; set; }
        /// <summary>SXBR bans only.</summary>
        public long? DeliveryId { get; set; }
        public bool Revoked { get; set; }

        public bool IsActive(DateTimeOffset now) => !Revoked && (ExpiresAt == null || ExpiresAt > now);

        public bool SameTarget(BanTargetType type, string normalizedTarget) => TargetType == type && Target == normalizedTarget;
    }

    /// <summary>Ban content exchanged between groups through the central server (encrypted while stored there).</summary>
    public sealed class BanPayload
    {
        public BanTargetType TargetType { get; set; }
        public string Target { get; set; }
        public string Nickname { get; set; }
        public string Reason { get; set; }
        public DateTimeOffset IssuedAt { get; set; }
        /// <summary>Null = permanent.</summary>
        public DateTimeOffset? ExpiresAt { get; set; }

        public static BanPayload From(BanRecord b) => new BanPayload
        {
            TargetType = b.TargetType,
            Target = b.Target,
            Nickname = b.Nickname,
            Reason = b.Reason,
            IssuedAt = b.IssuedAt,
            ExpiresAt = b.ExpiresAt,
        };
    }
}
