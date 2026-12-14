using System;
using System.Collections.Generic;

namespace SXBR.Relay
{
    // Mirrors /api/v1/plugin on the central server. Property names are serialized in camelCase, enums as their names.

    public sealed class ProtocolResponse
    {
        public int ProtocolVersion { get; set; }
    }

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
        /// <summary>Main server only: requested refs that are LOCAL, revoked, expired or unknown.</summary>
        public List<string> Missing { get; set; }
        /// <summary>Main server with local relay on: this server's ban events for the rest of the group.</summary>
        public List<RelayDto> Relays { get; set; }
    }

    public sealed class RelayDto
    {
        public string ClientRef { get; set; }
        public string Kind { get; set; }
        public string Payload { get; set; }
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
        /// <summary>LOCAL (issued in the game), ISSUED (this group's ban from the dashboard or Discord) or SXBR (received from another group).</summary>
        public string Origin { get; set; }
    }

    public sealed class ExportDto
    {
        public string BanRef { get; set; }
        /// <summary>BanPayload JSON.</summary>
        public string Payload { get; set; }
    }

    /// <summary>Results of the incoming items of one report, sent in one call.</summary>
    public sealed class ResultsRequest
    {
        public List<ResultItem> Results { get; set; }
    }

    public sealed class ResultItem
    {
        /// <summary>DELIVERY or RELAY.</summary>
        public string Type { get; set; }
        public long Id { get; set; }
        /// <summary>APPLIED, DUPLICATE or REJECTED.</summary>
        public string Result { get; set; }
        /// <summary>Response only: the stored state, or null when the item was not accepted.</summary>
        public string State { get; set; }
        /// <summary>Response only: error code for an item that was not accepted (it is offered again).</summary>
        public string Error { get; set; }
    }

    public sealed class ResultsResponse
    {
        public List<ResultItem> Results { get; set; }
    }

    public sealed class ReportResponse
    {
        public DateTimeOffset ServerTime { get; set; }
        public bool Configured { get; set; }
        /// <summary>Only when the version changed.</summary>
        public ConfigPayload Config { get; set; }
        public List<string> ExportRequests { get; set; }
        public List<IncomingItem> Incoming { get; set; }
    }

    public sealed class ConfigPayload
    {
        public int Version { get; set; }
        public long? GroupId { get; set; }
        public bool Main { get; set; }
        public bool LocalRelay { get; set; }
        /// <summary>Group's scope for new bans and first-time imports (LOCAL or PUBLIC). Null from older servers.</summary>
        public string DefaultScope { get; set; }
        /// <summary>Raised when the dashboard asks to apply DefaultScope to existing bans issued here. Null from older servers.</summary>
        public int? ScopeApplySeq { get; set; }
        /// <summary>Text put before the reason of a ban received through the local relay. Empty = none. Null from older servers.</summary>
        public string RelayPrefix { get; set; }
        /// <summary>Text put before the reason of a ban received as an external share. Empty = none. Null from older servers.</summary>
        public string ExternalPrefix { get; set; }
    }

    public sealed class IncomingItem
    {
        /// <summary>DELIVERY (approved external share, main server) or RELAY (from the group's main server, other servers).</summary>
        public string Type { get; set; }
        public long Id { get; set; }
        /// <summary>BAN or REVOKE.</summary>
        public string Kind { get; set; }
        /// <summary>BanPayload JSON.</summary>
        public string Payload { get; set; }
        /// <summary>DELIVERY only: ISSUED (this group's own ban from the dashboard or Discord) or SXBR (another group's ban). Null on older central servers.</summary>
        public string Origin { get; set; }
    }

    public sealed class DeliveryResultRequest
    {
        /// <summary>APPLIED, DUPLICATE or REJECTED.</summary>
        public string Result { get; set; }
    }
}
