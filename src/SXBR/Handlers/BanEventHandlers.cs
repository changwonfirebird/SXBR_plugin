using System.Collections.Generic;
using LabApi.Events.Arguments.ServerEvents;
using SXBR.Bans;

namespace SXBR.Handlers
{
    /// <summary>Keeps the local store in step with the game's ban list. Runs on the main thread.</summary>
    public sealed class BanEventHandlers
    {
        private readonly SxbrPlugin _plugin;
        private readonly LocalBanStore _store;

        /// <summary>Targets SXBR is writing to the game's ban list right now, so the resulting BanIssued is not taken as a local ban.</summary>
        private readonly HashSet<string> _applying = new HashSet<string>();

        public BanEventHandlers(SxbrPlugin plugin, LocalBanStore store)
        {
            _plugin = plugin;
            _store = store;
        }

        public void OnBanIssued(BanIssuedEventArgs ev) => Capture(ev.BanType, ev.BanDetails);

        public void OnBanUpdated(BanUpdatedEventArgs ev) => Capture(ev.BanType, ev.BanDetails);

        public void OnBanRevoked(BanRevokedEventArgs ev)
        {
            if (!GameBans.TryMap(ev.BanType, out var type) || ev.BanDetails == null) return;
            // Lifted in the game (by an admin or by SXBR itself): the ban is gone whatever its source.
            _store.Revoke(type, ev.BanDetails.Id);
        }

        /// <summary>Writes a received ban to the game's ban list and records it as an SXBR ban.</summary>
        internal BanRecord ApplyReceived(BanPayload payload, long deliveryId)
        {
            var key = Key(payload.TargetType, payload.Target);
            _applying.Add(key);
            try
            {
                if (!GameBans.Issue(payload)) return null;
            }
            finally
            {
                _applying.Remove(key);
            }

            var record = _store.Upsert(new BanRecord
            {
                Source = BanSource.Sxbr,
                TargetType = payload.TargetType,
                Target = payload.Target,
                Nickname = payload.Nickname,
                Reason = payload.Reason,
                IssuedAt = payload.IssuedAt,
                ExpiresAt = payload.ExpiresAt,
                Scope = BanScope.LOCAL, // received bans are never propagated again
                DeliveryId = deliveryId,
            }, fromSxbr: true);
            return record;
        }

        private void Capture(BanHandler.BanType banType, BanDetails details)
        {
            if (!GameBans.TryMap(banType, out var type) || details == null || string.IsNullOrEmpty(details.Id)) return;
            if (_applying.Contains(Key(type, details.Id))) return; // ApplyReceived records it as an SXBR ban
            var record = _store.Upsert(GameBans.ToRecord(type, details, _plugin.Config.DefaultScope, BanSource.Local), fromSxbr: false);
            _plugin.Debug("Recorded " + record.Source + " " + record.Scope + " ban " + record.BanRef + ".");
        }

        private static string Key(BanTargetType type, string target) => type + "|" + BanTarget.Normalize(type, target);
    }
}
