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
    /// First confirms that the central server uses the same protocol version, and only then starts local work (<see cref="SxbrPlugin.Activate"/>).
    /// Then every ReportIntervalSeconds: send the port and stats (and, on the group's main server, the ban list, requested originals
    /// and relays); apply settings and incoming items (approved deliveries on the main server, relays on the others). Network work runs on a background task; game work is handed to the main thread.
    /// A protocol mismatch on any response stops the plugin for good (<see cref="SxbrPlugin.Halt"/>).
    /// </summary>
    public sealed class ReportLoop : IDisposable
    {
        private readonly SxbrPlugin _plugin;
        private readonly LocalBanStore _store;
        private readonly RelayClient _client;
        private readonly int _port;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private List<string> _exportRequests = new List<string>();
        private string _lastBanViewSignature;
        private bool _warnedUnconfigured;

        public ReportLoop(SxbrPlugin plugin, LocalBanStore store, RelayClient client, int port)
        {
            _plugin = plugin;
            _store = store;
            _client = client;
            _port = port;
        }

        public void Start() => Task.Run(() => RunAsync(_cts.Token));

        /// <summary>Stops the loop after the current call; nothing more is sent or applied.</summary>
        public void Stop() => _cts.Cancel();

        public void Dispose()
        {
            _cts.Cancel();
            _client.Dispose();
        }

        private async Task RunAsync(CancellationToken ct)
        {
            var interval = TimeSpan.FromSeconds(Math.Max(30, _plugin.Config.ReportIntervalSeconds));
            // Give the main thread a moment to take the first stats sample.
            try { await Task.Delay(TimeSpan.FromSeconds(6), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            var started = false;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!started)
                    {
                        await _client.ProtocolAsync(ct).ConfigureAwait(false); // throws on a mismatch
                        await MainThread.Run(() => { _plugin.Activate(); return true; }).ConfigureAwait(false);
                        started = true;
                        Logger.Info("[SXBR] Protocol " + SxbrPlugin.Protocol + " confirmed. Started; reporting to " + _plugin.Config.ApiBaseUrl
                                    + " every " + interval.TotalSeconds + "s.");
                    }
                    await TickAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (ProtocolMismatchException ex)
                {
                    _plugin.Halt(ex.Message);
                    return;
                }
                catch (RelayException ex) when (ex.Status == 401)
                {
                    Logger.Error("[SXBR] Server key was rejected (" + ex.Message + "). Check ServerKey in the plugin config.");
                }
                catch (Exception ex)
                {
                    Logger.Warn("[SXBR] " + (started ? "Report failed" : "Could not reach the central server to check the protocol version (SXBR stays idle)")
                                + ", retrying next cycle: " + ex.Message);
                }

                try { await Task.Delay(interval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        private async Task TickAsync(CancellationToken ct)
        {
            _store.Prune();
            var main = _store.IsMain;

            var request = new ReportRequest
            {
                PluginVersion = SxbrPlugin.PluginVersion,
                Port = _port,
                // Settings stored by an older plugin lack the default scope: ask for them again.
                ConfigVersion = _store.NeedsScopeSettings ? null : _store.ConfigVersion,
                Stats = MainThread.Stats,
            };

            string signature = null;
            var answered = new List<string>();
            var relays = main ? _store.PeekRelays(200) : new List<RelayItem>();
            request.Relays = relays.Count > 0 ? relays.Select(x => new RelayDto { ClientRef = x.ClientRef, Kind = x.Kind, Payload = x.Payload }).ToList() : null;
            if (main)
            {
                var view = BuildBanView(out signature);
                request.BanView = signature == _lastBanViewSignature ? null : view;
                var batch = _exportRequests.Take(200).ToList(); // server limit per report; the rest are asked again
                BuildExports(batch, out var exports, out var missing);
                request.Exports = exports.Count > 0 ? exports : null;
                request.Missing = missing.Count > 0 ? missing : null;
                answered.AddRange(batch);
            }

            var response = await _client.ReportAsync(request, ct).ConfigureAwait(false);
            if (main) _lastBanViewSignature = signature;
            // The server stores relays idempotently by clientRef, so they can be dropped once the call succeeded.
            _store.RemoveRelays(relays.Select(x => x.ClientRef));
            _exportRequests = _exportRequests.Except(answered).ToList();

            if (response == null) return;
            if (!response.Configured)
            {
                if (!_warnedUnconfigured)
                    Logger.Info("[SXBR] This server is not in a group yet. Add it to a group in the dashboard (checked every cycle).");
                _warnedUnconfigured = true;
                return;
            }
            _warnedUnconfigured = false;

            if (response.Config != null)
            {
                var wasMain = _store.IsMain;
                BanScope? scope = Enum.TryParse(response.Config.DefaultScope, out BanScope parsed) ? parsed : (BanScope?)null;
                var rescoped = _store.SetConfig(response.Config.Version, response.Config.GroupId, response.Config.Main, response.Config.LocalRelay,
                    scope, response.Config.ScopeApplySeq);
                if (response.Config.Main && !wasMain) _lastBanViewSignature = null; // send the full list on the next report
                Logger.Info("[SXBR] Applied dashboard settings v" + response.Config.Version + ": group " + response.Config.GroupId
                            + (response.Config.Main ? ", main server" + (response.Config.LocalRelay ? ", local relay on" : "") : ", not the main server")
                            + (scope != null ? ", default scope " + scope : "") + ".");
                if (rescoped > 0) Logger.Info("[SXBR] Changed " + rescoped + " existing ban(s) issued here to " + scope + " as requested in the dashboard.");
            }

            // Answered on the next report; the server repeats a request until it gets an answer.
            _exportRequests = (response.ExportRequests ?? new List<string>()).Distinct().ToList();

            foreach (var item in response.Incoming ?? new List<IncomingItem>())
            {
                ct.ThrowIfCancellationRequested();
                var label = item.Type + " " + item.Id + " (" + item.Kind + ")";
                try
                {
                    var result = await HandleIncomingAsync(item).ConfigureAwait(false);
                    await _client.PostResultAsync(item.Type, item.Id, result, ct).ConfigureAwait(false);
                    _plugin.Debug(label + ": " + result + ".");
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is ProtocolMismatchException))
                {
                    Logger.Warn("[SXBR] " + label + " failed, will be offered again: " + ex.Message);
                }
            }
        }

        private async Task<string> HandleIncomingAsync(IncomingItem item)
        {
            BanSource source;
            if (item.Type == "DELIVERY") source = BanSource.Delivery;
            else if (item.Type == "RELAY") source = BanSource.Relay;
            else return "REJECTED";

            var payload = ReadPayload(item.Payload);
            if (payload == null || string.IsNullOrWhiteSpace(payload.Target)) return "REJECTED";
            payload.Target = BanTarget.Normalize(payload.TargetType, payload.Target);
            if (!BanTarget.IsValid(payload.TargetType, payload.Target)) return "REJECTED";
            payload.Nickname = BanTarget.CleanText(payload.Nickname, 100);
            payload.Reason = BanTarget.CleanText(payload.Reason, 1000);

            if (item.Kind == "REVOKE")
            {
                return await MainThread.Run(() =>
                {
                    // Only bans the plugin applied (delivery or relay) are lifted; bans issued here stay.
                    if (_store.HasActiveReceived(payload.TargetType, payload.Target))
                    {
                        GameBans.Remove(payload.TargetType, payload.Target);
                        _store.RevokeReceived(payload.TargetType, payload.Target);
                    }
                    return "APPLIED";
                }).ConfigureAwait(false);
            }

            if (item.Kind != "BAN") return "REJECTED";
            if (payload.Test == true)
            {
                // Test ban: the delivery reached this server. Answer without touching the game's ban list.
                Logger.Info("[SXBR] Test ban received (" + item.Type + " " + item.Id + ", " + BanTarget.Mask(payload.TargetType, payload.Target) + "); not applied.");
                return "REJECTED";
            }
            if (payload.ExpiresAt != null && payload.ExpiresAt <= DateTimeOffset.UtcNow) return "REJECTED";

            return await MainThread.Run(() =>
            {
                var handlers = _plugin.BanHandlers;
                if (handlers == null) throw new InvalidOperationException("SXBR is stopped.");
                if (_store.HasOrigin(source, item.Id)) return "APPLIED"; // the result was lost last time
                // Already banned (by this server, the group's own sharing, or an earlier relay): do not register twice.
                if (GameBans.IsBanned(payload.TargetType, payload.Target)) return "DUPLICATE";
                if (handlers.ApplyReceived(payload, source, item.Id) == null) return "REJECTED";
                var kicked = GameBans.KickMatching(payload.TargetType, payload.Target, string.IsNullOrEmpty(payload.Reason) ? "Banned (SXBR)" : payload.Reason);
                if (kicked > 0) _plugin.Debug("Disconnected " + kicked + " online player(s) for " + item.Type + " " + item.Id + ".");
                return "APPLIED";
            }).ConfigureAwait(false);
        }

        private void BuildExports(List<string> refs, out List<ExportDto> exports, out List<string> missing)
        {
            exports = new List<ExportDto>();
            missing = new List<string>();
            var now = DateTimeOffset.UtcNow;
            foreach (var r in refs)
            {
                var b = _store.FindByRef(r);
                if (b == null || !b.IsActive(now) || b.Scope != BanScope.PUBLIC || b.Source == BanSource.Relay)
                    missing.Add(r);
                else
                    exports.Add(new ExportDto { BanRef = b.BanRef, Payload = JsonSerializer.Serialize(BanPayload.From(b), LocalBanStore.Wire) });
            }
        }

        private List<BanViewDto> BuildBanView(out string signature)
        {
            var mask = _plugin.Config.MaskInDashboard;
            var view = new List<BanViewDto>();
            // The server accepts up to 5000 entries; keep the newest.
            foreach (var b in _store.ActiveBans().OrderByDescending(b => b.IssuedAt).Take(5000).Reverse())
            {
                // LOCAL bans are listed without content.
                var hidden = b.Scope == BanScope.LOCAL;
                view.Add(new BanViewDto
                {
                    BanRef = b.BanRef,
                    TargetType = b.TargetType.ToString(),
                    TargetDisplay = hidden ? null : mask ? BanTarget.Mask(b.TargetType, b.Target) : b.Target,
                    Reason = hidden ? null : Truncate(b.Reason, 500),
                    IssuedAt = b.IssuedAt,
                    ExpiresAt = b.ExpiresAt,
                    Scope = b.Scope.ToString(),
                    Origin = b.Source == BanSource.Delivery ? "SXBR" : "LOCAL",
                });
            }
            signature = string.Join(";", view.Select(v => v.BanRef + "|" + v.Scope + "|" + v.TargetDisplay + "|" + v.Reason + "|" + v.ExpiresAt?.ToUnixTimeSeconds()));
            return view;
        }

        private static BanPayload ReadPayload(string json)
        {
            try { return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<BanPayload>(json, LocalBanStore.Json); }
            catch (JsonException) { return null; }
        }

        private static string Truncate(string s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max);
    }
}
