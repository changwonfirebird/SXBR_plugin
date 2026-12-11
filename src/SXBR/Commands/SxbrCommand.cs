using System;
using System.Linq;
using System.Text;
using CommandSystem;
using LabApi.Features.Permissions;
using SXBR.Bans;
using SXBR.Handlers;

namespace SXBR.Commands
{
    /// <summary>
    /// <c>sxbr</c> in the Remote Admin console or the server console.
    /// <list type="bullet">
    /// <item><c>sxbr status</c>: connection and store summary (permission <c>sxbr.view</c>)</item>
    /// <item><c>sxbr list [local|remote] [page]</c>: active bans, targets masked (permission <c>sxbr.view</c>)</item>
    /// <item><c>sxbr propagate &lt;ref&gt; &lt;LOCAL|PUBLIC&gt;</c>: change how a ban issued here may travel (permission <c>sxbr.manage</c>)</item>
    /// </list>
    /// </summary>
    [CommandHandler(typeof(RemoteAdminCommandHandler))]
    [CommandHandler(typeof(GameConsoleCommandHandler))]
    public sealed class SxbrCommand : ICommand
    {
        public const string ViewPermission = "sxbr.view";
        public const string ManagePermission = "sxbr.manage";
        private const int PageSize = 15;
        private const string Usage = "Usage: sxbr status | sxbr list [local|remote] [page] | sxbr propagate <ref> <LOCAL|PUBLIC>";

        public string Command => "sxbr";
        public string[] Aliases => Array.Empty<string>();
        public string Description => "SXBR ban relay: status, ban list, per-ban propagation.";

        public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
        {
            var plugin = SxbrPlugin.Instance;
            if (plugin?.Store == null)
            {
                response = "SXBR is not enabled.";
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
                case "propagate":
                    if (!Allowed(sender, ManagePermission, out response)) return false;
                    return Propagate(plugin, args, out response);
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
            var c = plugin.Store.Counts();
            var sb = new StringBuilder();
            sb.AppendLine("SXBR " + SxbrPlugin.PluginVersion);
            sb.AppendLine("Server key: " + (string.IsNullOrWhiteSpace(plugin.Config.ServerKey) ? "not set (recording locally only)" : "set"));
            sb.AppendLine("Dashboard settings: " + (plugin.Store.ConfigVersion is int v ? "v" + v : "none yet"));
            sb.AppendLine("Sharing relations: " + plugin.RelationKeys.Count + (plugin.RelationKeys.Count == 0 ? " (PUBLIC bans wait until a relation exists)" : ""));
            sb.AppendLine("Default propagation: " + plugin.Config.DefaultPropagation);
            sb.AppendLine("Active bans: " + c.LocalLocal + " local LOCAL, " + c.LocalPublic + " local PUBLIC, " + c.Remote + " received");
            sb.Append("Waiting to send: " + c.Outbox + ", waiting for review: " + c.PendingReviews);
            return sb.ToString();
        }

        private static bool List(LocalBanStore store, string[] args, out string response)
        {
            BanSource? source = null;
            var page = 1;
            foreach (var a in args.Skip(1))
            {
                if (a.Equals("local", StringComparison.OrdinalIgnoreCase)) source = BanSource.Local;
                else if (a.Equals("remote", StringComparison.OrdinalIgnoreCase)) source = BanSource.Remote;
                else if (!int.TryParse(a, out page) || page < 1)
                {
                    response = Usage;
                    return false;
                }
            }

            var bans = store.ActiveBans()
                .Where(b => source == null || b.Source == source)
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
                    b.Source == BanSource.Local ? b.Propagation.ToString() : "RECEIVED",
                    BanHasher.Mask(b.TargetType, b.Target),
                    string.IsNullOrEmpty(b.Nickname) ? "-" : b.Nickname,
                    "until " + FormatExpiry(b.ExpiresAt),
                    Truncate(b.Reason, 60)));
            }
            response = sb.ToString().TrimEnd();
            return true;
        }

        private static bool Propagate(SxbrPlugin plugin, string[] args, out string response)
        {
            if (args.Length != 3 || args[1].Length < 4 || !Enum.TryParse(args[2], true, out Propagation target))
            {
                response = "Usage: sxbr propagate <ref (first 4+ characters from sxbr list)> <LOCAL|PUBLIC>";
                return false;
            }

            var matches = plugin.Store.FindActiveByRef(args[1]);
            if (matches.Count == 0)
            {
                response = "No active ban starts with " + args[1] + ".";
                return false;
            }
            if (matches.Count > 1)
            {
                response = "More than one ban starts with " + args[1] + ". Use more characters.";
                return false;
            }

            var ban = matches[0];
            if (ban.Source == BanSource.Remote)
            {
                response = "Received bans are never forwarded, so their propagation cannot be changed.";
                return false;
            }
            if (ban.Propagation == target)
            {
                response = "Ban " + ban.BanRef.Substring(0, 8) + " is already " + target + ".";
                return false;
            }

            if (!plugin.Store.SetPropagation(ban.BanRef, target, b => BanEventHandlers.MakeOutgoing("BAN", b)))
            {
                response = "Ban " + ban.BanRef.Substring(0, 8) + " could not be changed (it may have just expired or been revoked).";
                return false;
            }

            var canSend = !string.IsNullOrWhiteSpace(plugin.Config.ServerKey) && plugin.RelationKeys.Count > 0;
            response = target == Propagation.PUBLIC
                ? "Ban " + ban.BanRef.Substring(0, 8) + " is now PUBLIC. " + (canSend
                    ? "It will be sent to partner hosts in the next report."
                    : "It waits in the outbox until this server has a key and a sharing relation.")
                : "Ban " + ban.BanRef.Substring(0, 8) + " is now LOCAL. If it was already sent, partner hosts keep their copy until you revoke the ban.";
            return true;
        }

        private static string FormatExpiry(long unix)
            => unix >= 253402300799 ? "permanent" : DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd HH:mm") + " UTC";

        private static string Truncate(string s, int max)
            => string.IsNullOrEmpty(s) ? "-" : s.Length <= max ? s : s.Substring(0, max - 3) + "...";
    }
}
