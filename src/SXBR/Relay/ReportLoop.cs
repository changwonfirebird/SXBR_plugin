using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LabApi.Features.Console;
using SXBR.Bans;

namespace SXBR.Relay
{
    /// <summary>
    /// Every ReportIntervalSeconds: send stats, queued PUBLIC bans and the dashboard summary; apply config and incoming deliveries.
    /// Runs on a background task so the game thread never waits on the network.
    /// </summary>
    public sealed class ReportLoop : IDisposable
    {
        private readonly SxbrPlugin _plugin;
        private readonly LocalBanStore _store;
        private readonly RelayClient _client;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private string _lastBanViewSignature;
        private bool _warnedUnconfigured;

        public ReportLoop(SxbrPlugin plugin, LocalBanStore store, RelayClient client)
        {
            _plugin = plugin;
            _store = store;
            _client = client;
        }

        public void Start() => Task.Run(() => RunAsync(_cts.Token));

        public void Dispose()
        {
            _cts.Cancel();
            _client.Dispose();
        }

        private async Task RunAsync(CancellationToken ct)
        {
            var interval = TimeSpan.FromSeconds(Math.Max(30, _plugin.Config.ReportIntervalSeconds));
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (RelayException ex) when (ex.Status == 401)
                {
                    Logger.Error("[SXBR] Server key was rejected (401). Check ServerKey in the plugin config.");
                }
                catch (Exception ex)
                {
                    Logger.Warn("[SXBR] Report failed, retrying next cycle: " + ex.Message);
                }

                try { await Task.Delay(interval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        private async Task TickAsync(CancellationToken ct)
        {
            _store.Prune();
            var keys = _plugin.RelationKeys;
            // Without a sharing relation there is nobody to deliver to; keep the outbox until one exists.
            var outbox = keys.Count == 0 ? new List<OutgoingItem>() : _store.PeekOutbox(200);
            var outgoing = new List<OutgoingDto>();
            foreach (var o in outbox)
            {
                var p = ReadPayload(o.Payload);
                if (p == null || string.IsNullOrEmpty(p.Target)) continue; // unreadable item: dropped below with the rest
                outgoing.Add(new OutgoingDto
                {
                    ClientRef = o.ClientRef,
                    Kind = o.Kind,
                    EntryHmacs = keys.ToDictionary(k => k.Key.ToString(), k => BanHasher.Hmac(p.TargetType, p.Target, k.Value)),
                    Payload = o.Payload,
                });
            }
            var banView = BuildBanView(out var signature);

            var request = new ReportRequest
            {
                PluginVersion = SxbrPlugin.PluginVersion,
                ConfigVersion = _store.ConfigVersion,
                Stats = MainThreadSampler.Latest,
                Outgoing = outgoing,
                BanView = signature == _lastBanViewSignature ? null : banView,
            };

            var response = await _client.ReportAsync(request, ct).ConfigureAwait(false);

            // The server stores outgoing items idempotently by clientRef, so they can be dropped once the call succeeded.
            _store.RemoveFromOutbox(outbox.Select(o => o.ClientRef));
            _lastBanViewSignature = signature;

            if (response == null) return;
            if (!response.Configured)
            {
                if (!_warnedUnconfigured)
                    Logger.Info("[SXBR] This server has no settings in the dashboard yet. Waiting (checked every cycle).");
                _warnedUnconfigured = true;
                return;
            }
            _warnedUnconfigured = false;

            if (response.Config != null)
                ApplyConfig(response.Config);

            foreach (var delivery in response.Incoming ?? new List<IncomingDelivery>())
            {
                try
                {
                    await HandleIncomingAsync(delivery, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Warn("[SXBR] Delivery " + delivery.DeliveryId + " failed, will be offered again: " + ex.Message);
                }
            }
        }

        private void ApplyConfig(ConfigPayload config)
        {
            _store.SetConfig(config.Version, config.Json);
            _plugin.ReloadRelationKeys();
            Logger.Info("[SXBR] Applied dashboard settings v" + config.Version + ".");
        }

        private async Task HandleIncomingAsync(IncomingDelivery delivery, CancellationToken ct)
        {
            if (delivery.State == "PENDING_REVIEW")
            {
                // Confirm-before-apply route: keep it until an admin decides in the dashboard.
                _store.AddPendingReview(new PendingReview
                {
                    DeliveryId = delivery.DeliveryId,
                    RelationId = delivery.RelationId,
                    Kind = delivery.Kind,
                    EntryHmac = delivery.EntryHmac,
                    Payload = delivery.Payload,
                    ReceivedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                });
                _plugin.Debug("Delivery " + delivery.DeliveryId + " is waiting for review.");
                return;
            }

            if (delivery.RelationId == null || !_plugin.RelationKeys.TryGetValue(delivery.RelationId.Value, out var key))
            {
                // Settings may be one cycle behind the relation; it will be offered again.
                Logger.Warn("[SXBR] Delivery " + delivery.DeliveryId + " uses relation " + delivery.RelationId + ", which is not in this server's settings yet. Skipping for now.");
                return;
            }

            var overlaps = _store.HasActiveHmac(key, delivery.EntryHmac);

            if (delivery.Kind == "BAN" && overlaps)
            {
                // We already hold a ban for this target: let an admin compare instead of applying blindly.
                await _client.PostResultAsync(delivery.DeliveryId, "CONFLICT", ct).ConfigureAwait(false);
                return;
            }

            if (delivery.Kind == "REVOKE" && !overlaps)
            {
                await _client.PostResultAsync(delivery.DeliveryId, "APPLIED", ct).ConfigureAwait(false);
                return;
            }

            var full = await _client.GetDeliveryAsync(delivery.DeliveryId, ct).ConfigureAwait(false);
            var payload = ReadPayload(full?.Payload);
            if (payload == null || string.IsNullOrEmpty(payload.Target)
                || BanHasher.Hmac(payload.TargetType, payload.Target, key) != delivery.EntryHmac)
            {
                await _client.PostResultAsync(delivery.DeliveryId, "REJECTED", ct).ConfigureAwait(false);
                return;
            }

            if (delivery.Kind == "REVOKE")
            {
                _store.Revoke(payload.TargetType, payload.Target, BanSource.Remote);
            }
            else
            {
                _store.AddRemote(new BanRecord
                {
                    Source = BanSource.Remote,
                    TargetType = payload.TargetType,
                    Target = BanHasher.Normalize(payload.TargetType, payload.Target),
                    Nickname = payload.Nickname,
                    Reason = payload.Reason,
                    IssuedAt = payload.IssuedAt,
                    ExpiresAt = payload.ExpiresAt,
                    Propagation = Propagation.LOCAL, // received bans are never forwarded again
                    DeliveryId = delivery.DeliveryId,
                    RelationId = delivery.RelationId,
                });
            }
            await _client.PostResultAsync(delivery.DeliveryId, "APPLIED", ct).ConfigureAwait(false);
        }

        private List<BanViewDto> BuildBanView(out string signature)
        {
            var config = _plugin.Config;
            var view = new List<BanViewDto>();
            if (config.ShowBansInDashboard)
            {
                foreach (var b in _store.ActiveBans())
                {
                    var isLocal = b.Propagation == Propagation.LOCAL;
                    view.Add(new BanViewDto
                    {
                        BanRef = b.BanRef,
                        // LOCAL bans are listed without their content so the dashboard cannot read or share them.
                        TargetDisplay = isLocal ? null : config.MaskInDashboard ? BanHasher.Mask(b.TargetType, b.Target) : b.Target,
                        Reason = isLocal ? null : Truncate(b.Reason, 500),
                        ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(Math.Min(b.ExpiresAt, 253402300799)),
                        Propagation = b.Propagation.ToString(),
                    });
                }
            }
            signature = string.Join(";", view.Select(v => v.BanRef + "|" + v.TargetDisplay + "|" + v.ExpiresAt?.ToUnixTimeSeconds()));
            return view;
        }

        private static string Truncate(string s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max);

        private static BanPayload ReadPayload(string json)
        {
            try { return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<BanPayload>(json, LocalBanStore.Json); }
            catch (JsonException) { return null; }
        }
    }
}
