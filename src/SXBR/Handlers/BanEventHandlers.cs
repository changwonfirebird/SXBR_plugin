using System;
using System.Text.Json;
using LabApi.Events.Arguments.ServerEvents;
using SXBR.Bans;

namespace SXBR.Handlers
{
    /// <summary>Records bans issued on this server and queues PUBLIC ones for delivery.</summary>
    public sealed class BanEventHandlers
    {
        private readonly SxbrPlugin _plugin;
        private readonly LocalBanStore _store;

        public BanEventHandlers(SxbrPlugin plugin, LocalBanStore store)
        {
            _plugin = plugin;
            _store = store;
        }

        public void OnBanIssued(BanIssuedEventArgs ev) => Capture(ev.BanType, ev.BanDetails);

        public void OnBanUpdated(BanUpdatedEventArgs ev) => Capture(ev.BanType, ev.BanDetails);

        public void OnBanRevoked(BanRevokedEventArgs ev)
        {
            if (!TryMap(ev.BanType, out var type) || ev.BanDetails == null) return;
            var hash = BanHasher.Hash(type, ev.BanDetails.Id, _plugin.HashKey);
            foreach (var revoked in _store.Revoke(hash, BanSource.Local))
            {
                if (revoked.Propagation == Propagation.PUBLIC)
                    Queue("REVOKE", revoked);
            }
        }

        private void Capture(BanHandler.BanType banType, BanDetails details)
        {
            if (!TryMap(banType, out var type) || details == null || string.IsNullOrEmpty(details.Id)) return;

            var record = _store.UpsertLocal(new BanRecord
            {
                Source = BanSource.Local,
                TargetType = type,
                Target = BanHasher.Normalize(type, details.Id),
                Nickname = details.OriginalName,
                Reason = details.Reason,
                IssuedAt = TicksToUnix(details.IssuanceTime),
                ExpiresAt = TicksToUnix(details.Expires),
                Propagation = _plugin.Config.DefaultPropagation,
                TargetHash = BanHasher.Hash(type, details.Id, _plugin.HashKey),
            });

            _plugin.Debug("Recorded " + record.Propagation + " ban " + record.BanRef + ".");
            if (record.Propagation == Propagation.PUBLIC)
                Queue("BAN", record);
        }

        private void Queue(string kind, BanRecord record) => _store.Enqueue(MakeOutgoing(kind, record));

        /// <summary>Builds a delivery item carrying the ban content for partner hosts.</summary>
        internal static OutgoingItem MakeOutgoing(string kind, BanRecord record)
        {
            var payload = new BanPayload
            {
                TargetType = record.TargetType,
                Target = record.Target,
                Nickname = record.Nickname,
                Reason = record.Reason,
                IssuedAt = record.IssuedAt,
                ExpiresAt = record.ExpiresAt,
            };
            return new OutgoingItem
            {
                Kind = kind,
                EntryHmac = record.TargetHash,
                Payload = JsonSerializer.Serialize(payload, LocalBanStore.Json),
            };
        }

        private static bool TryMap(BanHandler.BanType banType, out BanTargetType type)
        {
            type = banType == BanHandler.BanType.IP ? BanTargetType.IP : BanTargetType.UserId;
            return banType == BanHandler.BanType.IP || banType == BanHandler.BanType.UserId;
        }

        /// <summary>The game stores ban times as DateTime ticks (UTC).</summary>
        internal static long TicksToUnix(long ticks)
        {
            if (ticks <= 0) return 0;
            if (ticks >= DateTime.MaxValue.Ticks) return DateTimeOffset.MaxValue.ToUnixTimeSeconds();
            return new DateTimeOffset(new DateTime(ticks, DateTimeKind.Utc)).ToUnixTimeSeconds();
        }

        internal static long UnixToTicks(long unix)
        {
            if (unix >= DateTimeOffset.MaxValue.ToUnixTimeSeconds()) return DateTime.MaxValue.Ticks;
            return DateTimeOffset.FromUnixTimeSeconds(unix).UtcTicks;
        }
    }
}
