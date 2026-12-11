using CentralAuth;
using LabApi.Events.Arguments.PlayerEvents;
using SXBR.Bans;

namespace SXBR.Handlers
{
    /// <summary>Rejects players banned by a partner host. Local bans are already enforced by the game's own ban files.</summary>
    public sealed class AuthHandler
    {
        private readonly SxbrPlugin _plugin;
        private readonly LocalBanStore _store;

        public AuthHandler(SxbrPlugin plugin, LocalBanStore store)
        {
            _plugin = plugin;
            _store = store;
        }

        public void OnPreAuthenticating(PlayerPreAuthenticatingEventArgs ev)
        {
            if (!ev.IsAllowed) return;

            // CSG 7.1.1 / 7.2.1: never block players whose central auth says bans must be ignored (e.g. Northwood staff).
            if ((ev.Flags & (CentralAuthPreauthFlags.IgnoreBans | CentralAuthPreauthFlags.NorthwoodStaff)) != 0) return;

            var userHash = string.IsNullOrEmpty(ev.UserId) ? null : BanHasher.Hash(BanTargetType.UserId, ev.UserId, _plugin.HashKey);
            var ipHash = string.IsNullOrEmpty(ev.IpAddress) ? null : BanHasher.Hash(BanTargetType.IP, ev.IpAddress, _plugin.HashKey);
            if (userHash == null && ipHash == null) return;

            var ban = _store.FindActiveRemote(userHash, ipHash);
            if (ban == null) return;

            _plugin.Debug("Rejected a connection matching remote ban " + ban.BanRef + ".");
            ev.RejectBanned(string.IsNullOrEmpty(ban.Reason) ? "Banned (SXBR)" : ban.Reason, BanEventHandlers.UnixToTicks(ban.ExpiresAt));
        }
    }
}
