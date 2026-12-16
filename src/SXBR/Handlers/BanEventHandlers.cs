using System;
using System.Collections.Generic;
using System.Text.Json;
using LabApi.Events.Arguments.ServerEvents;
using SXBR.Bans;

namespace SXBR.Handlers
{
    /// <summary>
    /// Keeps the local store in step with the game's ban list, and on the main server with local relay on,
    /// queues ban events for the rest of the group. Runs on the main thread.
    /// </summary>
    public sealed class BanEventHandlers
    {
        private readonly SxbrPlugin _plugin;
        private readonly LocalBanStore _store;

        /// <summary>Collection guard: targets SXBR is writing to the game's ban list right now.</summary>
        private readonly HashSet<string> _applying = new HashSet<string>();

        public BanEventHandlers(SxbrPlugin plugin, LocalBanStore store)
        {
            _plugin = plugin;
            _store = store;
        }

        /// <summary>
        /// Targets the game is updating right now, with the time the update began. For an existing target the game's
        /// BanHandler.IssueBan raises BanUpdating, then (inside the same call, on the main thread) BanRevoked, BanIssued and
        /// BanUpdated. Only BanUpdated is the change; the Revoked and Issued in between are bookkeeping and are skipped.
        /// An update the game cancels never reaches BanUpdated, so an entry older than UpdateWindow is stale and ignored.
        /// </summary>
        private readonly Dictionary<string, DateTime> _updating = new Dictionary<string, DateTime>();

        private static readonly TimeSpan UpdateWindow = TimeSpan.FromSeconds(2);

        private bool IsUpdating(string key)
        {
            if (!_updating.TryGetValue(key, out var since)) return false;
            if (DateTime.UtcNow - since <= UpdateWindow) return true;
            _updating.Remove(key);
            return false;
        }

        public void OnBanUpdating(BanUpdatingEventArgs ev)
        {
            if (!GameBans.TryMap(ev.BanType, out var type) || ev.BanDetails == null || string.IsNullOrEmpty(ev.BanDetails.Id)) return;
            _updating[Key(type, ev.BanDetails.Id)] = DateTime.UtcNow;
        }

        public void OnBanIssued(BanIssuedEventArgs ev)
        {
            if (GameBans.TryMap(ev.BanType, out var type) && ev.BanDetails != null && !string.IsNullOrEmpty(ev.BanDetails.Id)
                && IsUpdating(Key(type, ev.BanDetails.Id))) return; // the new half of an update; BanUpdated follows
            Capture(ev.BanType, ev.BanDetails);
        }

        public void OnBanUpdated(BanUpdatedEventArgs ev)
        {
            if (GameBans.TryMap(ev.BanType, out var type) && ev.BanDetails != null && !string.IsNullOrEmpty(ev.BanDetails.Id))
                _updating.Remove(Key(type, ev.BanDetails.Id));
            Capture(ev.BanType, ev.BanDetails);
        }

        public void OnBanRevoked(BanRevokedEventArgs ev)
        {
            if (!GameBans.TryMap(ev.BanType, out var type) || ev.BanDetails == null || string.IsNullOrEmpty(ev.BanDetails.Id)) return;
            if (_applying.Contains(Key(type, ev.BanDetails.Id))) return; // SXBR is rewriting this ban (duration change or lift)
            if (IsUpdating(Key(type, ev.BanDetails.Id))) return; // the old half of an update; BanUpdated carries the change
            // The game removes an expired ban when someone connects (BanHandler.CheckExpiration). That is not a lift: the other
            // servers expire the same ban on their own, so there is nothing to revoke or relay.
            if (ev.BanDetails.Expires <= DateTime.UtcNow.Ticks)
            {
                _store.Revoke(type, ev.BanDetails.Id);
                return;
            }
            // Lifted in the game (by an admin or by SXBR itself): the ban is gone whatever its source.
            // Relay the stored record so the REVOKE carries the same content as the BAN it lifts.
            var stored = _store.FindActive(type, BanTarget.Normalize(type, ev.BanDetails.Id));
            _store.Revoke(type, ev.BanDetails.Id);
            Relay("REVOKE", stored ?? GameBans.ToRecord(type, ev.BanDetails, BanScope.LOCAL, BanSource.Local));
        }

        /// <summary>
        /// Writes a received ban (approved delivery or group relay) to the game's ban list under the collection guard,
        /// and records it with its origin so it is never collected as this server's own ban.
        /// </summary>
        internal BanRecord ApplyReceived(BanPayload payload, BanSource source, long originId)
        {
            var key = Key(payload.TargetType, payload.Target);
            _applying.Add(key);
            try
            {
                if (!GameBans.Issue(payload, GameReason(payload, source))) return null;
            }
            finally
            {
                _applying.Remove(key);
            }

            var record = _store.Upsert(new BanRecord
            {
                Source = source,
                TargetType = payload.TargetType,
                Target = payload.Target,
                Nickname = payload.Nickname,
                Reason = payload.Reason,
                IssuedAt = payload.IssuedAt,
                ExpiresAt = payload.ExpiresAt,
                // Issued and external bans may be propagated from the dashboard (external ones are not preselected there); relayed ones stay put.
                Scope = source == BanSource.Relay ? BanScope.LOCAL : BanScope.PUBLIC,
                OriginId = originId,
            }, fromSxbr: true);

            // A delivery applied on the main server is a ban that happened there, so local relay forwards it too.
            if (source != BanSource.Relay) Relay("BAN", record);
            return record;
        }

        /// <summary>
        /// The reason written to the game's ban list. A ban received through the relay or as an external share gets the
        /// configured prefix before its reason ("prefix reason"); other bans keep their reason. The stored record keeps the
        /// original reason, so exports and the dashboard never see the prefix.
        /// </summary>
        internal string GameReason(BanPayload payload, BanSource source)
        {
            var reason = string.IsNullOrEmpty(payload.Reason) ? "Banned (SXBR)" : payload.Reason;
            var prefix = _store.ReceivedPrefix(source)?.Trim();
            if (string.IsNullOrEmpty(prefix)) return reason;
            var text = prefix + " " + reason;
            return text.Length > MaxReasonLength ? text.Substring(0, MaxReasonLength) : text;
        }

        private const int MaxReasonLength = 1000;

        /// <summary>
        /// Changes the expiry of a ban this server holds (dashboard "change duration", or a received EXPIRY). The game update
        /// runs under the collection guard so the ban keeps its source (an issued or external ban is not turned into a local one).
        /// </summary>
        internal bool ChangeExpiry(BanRecord record, DateTimeOffset? expiresAt)
        {
            var current = GameBans.FindActive(record.TargetType, BanTarget.Normalize(record.TargetType, record.Target));
            if (current == null) return false;
            if (!RewriteGame(record, current, expiresAt)) return false;
            return _store.SetExpiry(record.BanRef, expiresAt);
        }

        /// <summary>
        /// Soft lift (dashboard "lift", or a received LIFT): the game's ban is rewritten with its expiry equal to its issue time,
        /// and the record keeps the ban with ExpiresAt = IssuedAt. Nothing is deleted; the ban is simply over.
        /// </summary>
        internal bool Lift(BanRecord record)
        {
            var current = GameBans.FindActive(record.TargetType, BanTarget.Normalize(record.TargetType, record.Target));
            if (current == null) return false;
            if (!RewriteGame(record, current, GameBans.FromTicks(current.IssuanceTime))) return false;
            return _store.Lift(record.BanRef);
        }

        /// <summary>
        /// Sends a dashboard edit (EXPIRY or LIFT) to the rest of the group with the record as it is now. Unlike ban events it
        /// does not depend on the group's local relay setting: the dashboard asked for it. Main server only.
        /// </summary>
        internal void RelayEdit(string kind, BanRecord record)
        {
            if (!_store.IsMain) return;
            _store.EnqueueRelay(new RelayItem
            {
                Kind = kind,
                Payload = JsonSerializer.Serialize(BanPayload.From(record), LocalBanStore.Wire),
            });
        }

        /// <summary>Queues an edit received from another group for the rest of this group, like a received ban (local relay on).</summary>
        internal void RelayReceivedEdit(string kind, BanRecord record) => Relay(kind, record);

        private bool RewriteGame(BanRecord record, BanDetails current, DateTimeOffset? expiresAt)
        {
            var key = Key(record.TargetType, record.Target);
            _applying.Add(key);
            try
            {
                return GameBans.ChangeExpiry(record.TargetType, current, expiresAt);
            }
            finally
            {
                _applying.Remove(key);
            }
        }

        private void Capture(BanHandler.BanType banType, BanDetails details)
        {
            if (!GameBans.TryMap(banType, out var type) || details == null || string.IsNullOrEmpty(details.Id)) return;
            if (_applying.Contains(Key(type, details.Id))) return; // ApplyReceived records it with its origin
            // What the game reports is a change when the store already holds an active ban on the target; take its expiry first.
            var before = _store.FindActive(type, BanTarget.Normalize(type, details.Id));
            var hadBan = before != null;
            var beforeExpiry = before?.ExpiresAt;
            var record = _store.Upsert(GameBans.ToRecord(type, details, _plugin.EffectiveDefaultScope, BanSource.Local), fromSxbr: false);
            _plugin.Debug("Recorded " + record.Scope + " ban " + record.BanRef + ".");

            if (!hadBan) RelayNewBan(record);
            else if (beforeExpiry != record.ExpiresAt) Relay(ChangeKind(record), record);
            // Same expiry on a known ban: a reason-only change (kept locally, nothing to send).
        }

        /// <summary>A ban the store did not know: relayed as a new BAN (the main server with local relay on), unless it is already over.</summary>
        private void RelayNewBan(BanRecord record)
        {
            if (!_store.RelaysOwnBans) return;
            // A ban that is already over (the game's duration 0 over an existing ban) is a lift, sent by the event before; not a new BAN.
            if (record.ExpiresAt != null && record.ExpiresAt <= DateTimeOffset.UtcNow) return;
            Relay("BAN", record);
        }

        /// <summary>LIFT when the new expiry is not after the issue time (the ban is over), otherwise EXPIRY (null expiry = permanent).</summary>
        private static string ChangeKind(BanRecord record)
            => record.ExpiresAt != null && record.ExpiresAt <= record.IssuedAt ? "LIFT" : "EXPIRY";

        /// <summary>Queues the event for the rest of the group when this is the main server and local relay is on.</summary>
        private void Relay(string kind, BanRecord record)
        {
            if (!_store.RelaysOwnBans) return;
            _store.EnqueueRelay(new RelayItem
            {
                Kind = kind,
                Payload = JsonSerializer.Serialize(BanPayload.From(record), LocalBanStore.Wire),
            });
        }

        private static string Key(BanTargetType type, string target) => type + "|" + BanTarget.Normalize(type, target);
    }
}
