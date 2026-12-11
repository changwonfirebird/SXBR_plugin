using System.ComponentModel;

namespace SXBR
{
    /// <summary>How a ban issued on this server may travel.</summary>
    public enum Propagation
    {
        /// <summary>Stays on this host (127.0.0.1 group only). Never sent to the central server; the dashboard cannot share or convert it.</summary>
        LOCAL,
        /// <summary>May be delivered to partner hosts through the central server (encrypted, deleted after handling).</summary>
        PUBLIC,
    }

    public sealed class SxbrConfig
    {
        [Description("Central API base URL.")]
        public string ApiBaseUrl { get; set; } = "https://sxbr.abmj.it.kr/api";

        [Description("Server API key issued in the SXBR dashboard. Keep this secret. Empty = plugin stays idle.")]
        public string ServerKey { get; set; } = "";

        [Description("Propagation for new bans issued on this server: LOCAL or PUBLIC.")]
        public Propagation DefaultPropagation { get; set; } = Propagation.LOCAL;

        [Description("Send a summary of this server's bans to the dashboard so its admins can see them.")]
        public bool ShowBansInDashboard { get; set; } = true;

        [Description("Mask user IDs and IP addresses in the dashboard summary (e.g. 7656119****@steam, 203.0.*.*).")]
        public bool MaskInDashboard { get; set; } = true;

        [Description("Seconds between reports to the central server. Minimum 30.")]
        public int ReportIntervalSeconds { get; set; } = 60;

        [Description("Print debug logs.")]
        public bool Debug { get; set; } = false;
    }
}
