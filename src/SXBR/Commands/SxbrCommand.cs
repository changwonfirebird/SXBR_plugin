using System;
using System.Linq;
using System.Text;
using CommandSystem;
using LabApi.Features.Permissions;
using SXBR.Bans;

namespace SXBR.Commands
{
    /// <summary>
    /// <c>sxbr</c> in the Remote Admin console or the server console.
    /// <list type="bullet">
    /// <item><c>sxbr status</c>: connection and store summary (permission <c>sxbr.view</c>)</item>
    /// <item><c>sxbr list [local|received] [page]</c>: active bans, targets masked (permission <c>sxbr.view</c>)</item>
    /// <item><c>sxbr scope &lt;ref&gt; &lt;LOCAL|PUBLIC&gt;</c>: whether the dashboard may propagate a ban issued here (permission <c>sxbr.manage</c>)</item>
    /// </list>
    /// </summary>
    [CommandHandler(typeof(RemoteAdminCommandHandler))]
    [CommandHandler(typeof(GameConsoleCommandHandler))]
    public sealed class SxbrCommand : ICommand
    {
        public const string ViewPermission = "sxbr.view";
        public const string ManagePermission = "sxbr.manage";
        private const int PageSize = 15;
        private const string Usage = "Usage: sxbr status | sxbr list [local|received] [page] | sxbr scope <ref> <LOCAL|PUBLIC>";

        public string Command => "sxbr";
        public string[] Aliases => Array.Empty<string>();
        public string Description => "SXBR ban relay: status, ban list, per-ban scope.";

        public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
        {
            var plugin = SxbrPlugin.Instance;
            if (plugin?.Store == null)
            {
                response = "SXBR is not enabled.";
                return false;
            }

            if (plugin.Halted != null)
            {
                response = "SXBR " + SxbrPlugin.PluginVersion + " is STOPPED: " + plugin.Halted
                           + " Install the plugin build that matches the central server and restart the server.";
                return false;
            }

            var args = arguments.ToArray();
            var sub = args.Length == 0 ? "status" : args[0].ToLowerInvariant();
            switch (sub)
            {
                case "status":
                    if (!Allowed(sender, ViewPermission, out response)) return false;
                    response = Status(plugin);
                    return true;
                case "list":
                    if (!Allowed(sender, ViewPermission, out response)) return false;
                    return List(plugin.Store, args, out response);
                case "scope":
                    if (!Allowed(sender, ManagePermission, out response)) return false;
                    return SetScope(plugin.Store, args, out response);
                default:
                    response = Usage;
                    return false;
            }
        }

        private static bool Allowed(ICommandSender sender, string permission, out string response)
        {
            // sxbr.manage implies sxbr.view.
            if (sender.HasAnyPermission(permission, ManagePermission))
            {
                response = null;
                return true;
            }
            response = "You need the " + permission + " permission.";
            return false;
        }

        private static string Status(SxbrPlugin plugin)
        {
            var bans = plugin.Store.ActiveBans();
            var store = plugin.Store;
            var sb = new StringBuilder();
            sb.AppendLine("SXBR " + SxbrPlugin.PluginVersion);
            sb.AppendLine("Server key: " + (string.IsNullOrWhiteSpace(plugin.Config.ServerKey) ? "not set (recording locally only)"
                : plugin.BanHandlers == null ? "set, waiting for the protocol check (protocol " + SxbrPlugin.Protocol + "); nothing runs until it passes"
                : "set"));
            sb.AppendLine("Dashboard settings: " + (store.ConfigVersion is int v
                ? "v" + v + ", group " + store.GroupId + (store.IsMain ? ", main server" : ", not the main server (sends nothing, applies relays)")
                : "none yet (add this server to a group in the dashboard)"));
            sb.AppendLine("Default scope for new bans: " + plugin.EffectiveDefaultScope
                          + (store.DefaultScope != null ? " (group setting in the dashboard)" : " (plugin config, until the dashboard settings arrive)"));
            sb.Append("Active bans: "
                      + bans.Count(b => b.Source == BanSource.Local && b.Scope == BanScope.LOCAL) + " LOCAL, "
                      + bans.Count(b => b.Source == BanSource.Local && b.Scope == BanScope.PUBLIC) + " PUBLIC, "
                      + bans.Count(b => b.Source == BanSource.Issued) + " issued from the dashboard/Discord, "
                      + bans.Count(b => b.Source == BanSource.Delivery) + " from other groups, "
                      + bans.Count(b => b.Source == BanSource.Relay) + " relayed from the main server");
            if (store.RelaysOwnBans) sb.Append("\nLocal relay: on, " + store.RelayCount + " event(s) waiting to send");
            return sb.ToString();
        }

        private static bool List(LocalBanStore store, string[] args, out string response)
        {
            bool? received = null;
            var page = 1;
            foreach (var a in args.Skip(1))
            {
                if (a.Equals("local", StringComparison.OrdinalIgnoreCase)) received = false;
                else if (a.Equals("received", StringComparison.OrdinalIgnoreCase)) received = true;
                else if (!int.TryParse(a, out page) || page < 1)
                {
                    response = Usage;
                    return false;
                }
            }

            var bans = store.ActiveBans()
                .Where(b => received == null || b.IsReceived == received)
                .OrderByDescending(b => b.IssuedAt)
                .ToList();
            var pages = Math.Max(1, (bans.Count + PageSize - 1) / PageSize);
            page = Math.Min(page, pages);

            var sb = new StringBuilder();
            sb.AppendLine("Active bans: " + bans.Count + " (page " + page + "/" + pages + ")");
            foreach (var b in bans.Skip((page - 1) * PageSize).Take(PageSize))
            {
                sb.AppendLine(string.Join("  ",
                    b.BanRef.Substring(0, 8),
                    b.Scope.ToString(),
                    b.Source == BanSource.Local ? "here" : b.Source == BanSource.Issued ? "issued" : b.Source == BanSource.Delivery ? "other group" : "relay",
                    BanTarget.Mask(b.TargetType, b.Target),
                    string.IsNullOrEmpty(b.Nickname) ? "-" : b.Nickname,
                    "until " + FormatExpiry(b.ExpiresAt),
                    Truncate(b.Reason, 60)));
            }
            response = sb.ToString().TrimEnd();
            return true;
        }

        private static bool SetScope(LocalBanStore store, string[] args, out string response)
        {
            if (args.Length != 3 || args[1].Length < 4 || !Enum.TryParse(args[2], true, out BanScope target))
            {
                response = "Usage: sxbr scope <ref (first 4+ characters from sxbr list)> <LOCAL|PUBLIC>";
                return false;
            }

            var matches = store.FindActiveByRef(args[1]);
            if (matches.Count != 1)
            {
                response = matches.Count == 0 ? "No active ban starts with " + args[1] + "." : "More than one ban starts with " + args[1] + ". Use more characters.";
                return false;
            }

            var ban = matches[0];
            var shortRef = ban.BanRef.Substring(0, 8);
            if (ban.Source == BanSource.Relay)
            {
                response = "Relayed bans are propagated from the group's main server, so their scope cannot be changed here.";
                return false;
            }
            if (ban.Scope == target)
            {
                response = "Ban " + shortRef + " is already " + target + ".";
                return false;
            }
            if (!store.SetScope(ban.BanRef, target))
            {
                response = "Ban " + shortRef + " could not be changed (it may have just expired or been revoked).";
                return false;
            }

            response = target == BanScope.PUBLIC
                ? "Ban " + shortRef + " is now PUBLIC. The dashboard can propagate it once the group's main server reports it."
                : "Ban " + shortRef + " is now LOCAL. Groups that already received it keep it until a revoke is propagated.";
            return true;
        }

        private static string FormatExpiry(DateTimeOffset? expires)
            => expires == null ? "permanent" : expires.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm") + " UTC";

        private static string Truncate(string s, int max)
            => string.IsNullOrEmpty(s) ? "-" : s.Length <= max ? s : s.Substring(0, max - 3) + "...";
    }
}
