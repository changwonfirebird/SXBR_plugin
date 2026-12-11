using System;
using System.Collections.Generic;

namespace SXBR.Relay
{
    // Mirrors /api/v1/plugin on the central server. Property names are serialized in camelCase.

    public sealed class ReportRequest
    {
        public string PluginVersion { get; set; }
        public int? ConfigVersion { get; set; }
        public ReportStats Stats { get; set; }
        public List<OutgoingDto> Outgoing { get; set; }
        /// <summary>null = keep the dashboard summary, empty = clear it.</summary>
        public List<BanViewDto> BanView { get; set; }
    }

    public sealed class ReportStats
    {
        public int PlayerCount { get; set; }
        public int? MaxPlayers { get; set; }
        public double? Tps { get; set; }
    }

    public sealed class OutgoingDto
    {
        public string ClientRef { get; set; }
        public string Kind { get; set; }
        public string EntryHmac { get; set; }
        public string Payload { get; set; }
    }

    public sealed class BanViewDto
    {
        public string BanRef { get; set; }
        public string TargetDisplay { get; set; }
        public string Reason { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public string Propagation { get; set; }
    }

    public sealed class ReportResponse
    {
        public DateTimeOffset ServerTime { get; set; }
        public bool Configured { get; set; }
        public ConfigPayload Config { get; set; }
        public List<IncomingDelivery> Incoming { get; set; }
    }

    public sealed class ConfigPayload
    {
        public int Version { get; set; }
        public string Json { get; set; }
    }

    public sealed class IncomingDelivery
    {
        public long DeliveryId { get; set; }
        public string Kind { get; set; }
        public string EntryHmac { get; set; }
        public string Mode { get; set; }
        public string State { get; set; }
        public string Payload { get; set; }
    }

    public sealed class DeliveryPayloadResponse
    {
        public long DeliveryId { get; set; }
        public string Kind { get; set; }
        public string Payload { get; set; }
    }

    public sealed class DeliveryResultRequest
    {
        public string Result { get; set; }
    }

    /// <summary>Fields the plugin reads from the server config JSON (managed in the dashboard).</summary>
    public sealed class ServerConfigJson
    {
        /// <summary>Base64 key for target hashes, shared by hosts that deliver to each other.</summary>
        public string HashKey { get; set; }
    }
}
