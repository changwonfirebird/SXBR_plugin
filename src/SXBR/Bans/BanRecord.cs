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
        /// <summary>Received from another group (approved external delivery) and written to the game's ban list by the plugin.</summary>
        Delivery,
        /// <summary>Relayed from this group's main server and written to the game's ban list by the plugin.</summary>
        Relay,
        /// <summary>Issued for this group from the dashboard or the Discord /sxbr ban command, and written to the game's ban list by the plugin.</summary>
        Issued,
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
        /// <summary>Delivery or relay id for bans the plugin applied.</summary>
        public long? OriginId { get; set; }
        public bool Revoked { get; set; }

        /// <summary>True for bans the plugin applied (delivery, issued or relay); only these are lifted by a received revoke.</summary>
        public bool IsReceived => Source != BanSource.Local;

        public bool IsActive(DateTimeOffset now) => !Revoked && (ExpiresAt == null || ExpiresAt > now);

        /// <summary>Lifted softly from the dashboard: the record stays, with the expiry set to the issue time.</summary>
        public bool IsLifted => !Revoked && ExpiresAt != null && ExpiresAt == IssuedAt;

        public BanRecord Clone() => (BanRecord)MemberwiseClone();

        public bool SameTarget(BanTargetType type, string normalizedTarget) => TargetType == type && Target == normalizedTarget;
    }

    /// <summary>A ban event the main server relays to the rest of its group (local relay on).</summary>
    public sealed class RelayItem
    {
        public string ClientRef { get; set; } = Guid.NewGuid().ToString("N");
        /// <summary>When the item was queued. Used to merge the REVOKE and BAN the game emits for one duration change.</summary>
        public DateTimeOffset QueuedAt { get; set; } = DateTimeOffset.UtcNow;
        /// <summary>BAN or REVOKE; EXPIRY or LIFT for a dashboard edit sent to the group's other servers.</summary>
        public string Kind { get; set; }
        /// <summary>BanPayload JSON.</summary>
        public string Payload { get; set; }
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
        /// <summary>
        /// True for a test ban made from the dashboard or Discord (sent with a zero duration to check delivery).
        /// It is answered but never written to the game's ban list. Null (omitted) for real bans.
        /// </summary>
        public bool? Test { get; set; }

        public static BanPayload From(BanRecord b) => new BanPayload
        {
            TargetType = b.TargetType,
            Target = b.Target,
            Nickname = b.Nickname,
            Reason = b.Reason == null || b.Reason.Length <= 1000 ? b.Reason : b.Reason.Substring(0, 1000),
            IssuedAt = b.IssuedAt,
            ExpiresAt = b.ExpiresAt,
        };
    }
}
