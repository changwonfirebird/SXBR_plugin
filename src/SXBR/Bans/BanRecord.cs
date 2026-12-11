using System;

namespace SXBR.Bans
{
    public enum BanTargetType
    {
        UserId,
        IP,
    }

    public enum BanSource
    {
        /// <summary>Issued on this server (also kept in the game's own ban files).</summary>
        Local,
        /// <summary>Received from a partner host. Enforced by SXBR, not written to the game's ban files.</summary>
        Remote,
    }

    /// <summary>One ban kept in the plugin's local file. The ban original lives here, never on the central server.</summary>
    public sealed class BanRecord
    {
        public string BanRef { get; set; } = Guid.NewGuid().ToString("N");
        public BanSource Source { get; set; }
        public BanTargetType TargetType { get; set; }
        public string Target { get; set; }
        public string Nickname { get; set; }
        public string Reason { get; set; }
        /// <summary>Unix seconds.</summary>
        public long IssuedAt { get; set; }
        /// <summary>Unix seconds.</summary>
        public long ExpiresAt { get; set; }
        public Propagation Propagation { get; set; }
        /// <summary>Remote deliveries only.</summary>
        public long? DeliveryId { get; set; }
        /// <summary>Remote deliveries only: the sharing relation it came through.</summary>
        public long? RelationId { get; set; }
        public bool Revoked { get; set; }

        public bool IsActive(long nowUnix) => !Revoked && ExpiresAt > nowUnix;

        public bool SameTarget(BanTargetType type, string normalizedTarget) => TargetType == type && Target == normalizedTarget;
    }

    /// <summary>A PUBLIC ban or revoke waiting to be sent in a report.</summary>
    public sealed class OutgoingItem
    {
        public string ClientRef { get; set; } = Guid.NewGuid().ToString("N");
        public string Kind { get; set; }
        /// <summary>The local ban this item carries.</summary>
        public string BanRef { get; set; }
        /// <summary>BanPayload JSON. Entry HMACs are computed per sharing relation when the item is sent.</summary>
        public string Payload { get; set; }
    }

    /// <summary>A delivery on a REVIEW route, kept until an admin approves or rejects it in the dashboard.</summary>
    public sealed class PendingReview
    {
        public long DeliveryId { get; set; }
        public long? RelationId { get; set; }
        public string Kind { get; set; }
        public string EntryHmac { get; set; }
        public string Payload { get; set; }
        public long ReceivedAt { get; set; }
    }

    /// <summary>Ban content exchanged between hosts (encrypted by the central server while stored).</summary>
    public sealed class BanPayload
    {
        public BanTargetType TargetType { get; set; }
        public string Target { get; set; }
        public string Nickname { get; set; }
        public string Reason { get; set; }
        public long IssuedAt { get; set; }
        public long ExpiresAt { get; set; }
    }
}
