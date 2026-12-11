using System;
using System.Collections.Generic;

namespace SXBR.Relay
{
    // Mirrors /api/v1/plugin on the central server. Property names are serialized in camelCase, enums as their names.

    public sealed class ReportRequest
    {
        public string PluginVersion { get; set; }
        public int Port { get; set; }
        public int? ConfigVersion { get; set; }
        public ReportStats Stats { get; set; }
        /// <summary>Main server only. null = keep the dashboard list, empty = clear it.</summary>
        public List<BanViewDto> BanView { get; set; }
        /// <summary>Main server only: originals for the previous exportRequests.</summary>
        public List<ExportDto> Exports { get; set; }
        /// <summary>Main server only: requested refs that are LOCAL, received, revoked, expired or unknown.</summary>
        public List<string> Missing { get; set; }
    }

    public sealed class ReportStats
    {
        public int PlayerCount { get; set; }
        public int? MaxPlayers { get; set; }
        public double? Tps { get; set; }
    }

    public sealed class BanViewDto
    {
        public string BanRef { get; set; }
        public string TargetType { get; set; }
        /// <summary>Null for LOCAL bans issued here (listed without content).</summary>
        public string TargetDisplay { get; set; }
        public string Reason { get; set; }
        public DateTimeOffset IssuedAt { get; set; }
        /// <summary>Null = permanent.</summary>
        public DateTimeOffset? ExpiresAt { get; set; }
        public string Scope { get; set; }
        /// <summary>LOCAL (issued here) or SXBR (received). Informational.</summary>
        public string Origin { get; set; }
    }

    public sealed class ExportDto
    {
        public string BanRef { get; set; }
        /// <summary>BanPayload JSON.</summary>
        public string Payload { get; set; }
    }

    public sealed class ReportResponse
    {
        public DateTimeOffset ServerTime { get; set; }
        public bool Configured { get; set; }
        /// <summary>Only when the version changed.</summary>
        public ConfigPayload Config { get; set; }
        public List<string> ExportRequests { get; set; }
        public List<IncomingDelivery> Incoming { get; set; }
    }

    public sealed class ConfigPayload
    {
        public int Version { get; set; }
        public long? GroupId { get; set; }
        public bool Main { get; set; }
    }

    public sealed class IncomingDelivery
    {
        public long DeliveryId { get; set; }
        /// <summary>BAN or REVOKE.</summary>
        public string Kind { get; set; }
        /// <summary>BanPayload JSON.</summary>
        public string Payload { get; set; }
    }

    public sealed class DeliveryResultRequest
    {
        /// <summary>APPLIED, DUPLICATE or REJECTED.</summary>
        public string Result { get; set; }
    }
}
