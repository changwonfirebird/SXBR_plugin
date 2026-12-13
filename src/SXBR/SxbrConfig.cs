using System.ComponentModel;
using SXBR.Bans;

namespace SXBR
{
    public sealed class SxbrConfig
    {
        [Description("Central API base URL.")]
        public string ApiBaseUrl { get; set; } = "https://sxbr.abmj.it.kr/api";

        [Description("Server API key issued in the SXBR dashboard. Keep this secret. The first report with a key links this server to the key's account. Empty = plugin stays idle.")]
        public string ServerKey { get; set; } = "";

        [Description("Scope for new bans until the dashboard settings arrive: LOCAL (never propagated) or PUBLIC (the dashboard may propagate it). After that the group's default scope in the dashboard is used. Change one ban with: sxbr scope <ref> LOCAL|PUBLIC")]
        public BanScope DefaultScope { get; set; } = BanScope.LOCAL;

        [Description("Mask user IDs and IP addresses in the dashboard ban list (e.g. 7656119****@steam, 203.0.*.*).")]
        public bool MaskInDashboard { get; set; } = true;

        [Description("Seconds between reports to the central server. Minimum 30.")]
        public int ReportIntervalSeconds { get; set; } = 60;

        [Description("Print debug logs.")]
        public bool Debug { get; set; } = false;
    }
}
