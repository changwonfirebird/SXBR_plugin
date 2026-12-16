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
        private long _lastViewVersion = -1;
        private DateTimeOffset _lastViewBuilt = DateTimeOffset.MinValue;
        /// <summary>Longest an unchanged ban list goes without a rebuild; bans that expired meanwhile leave the view then.</summary>
        private static readonly TimeSpan ViewRefresh = TimeSpan.FromMinutes(2);
        private bool _warnedUnconfigured;
        private bool _batchResults = true;
        private readonly HashSet<string> _testItems = new HashSet<string>();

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
            var viewVersion = _lastViewVersion;
            var viewBuilt = false;
            var answered = new List<string>();
            var relays = main ? _store.PeekRelays(200) : new List<RelayItem>();
            request.Relays = relays.Count > 0 ? relays.Select(x => new RelayDto { ClientRef = x.ClientRef, Kind = x.Kind, Payload = x.Payload }).ToList() : null;
            if (main)
            {
                // Nothing changed in the ban list since the last view: skip building it (a scan and sort of every ban).
                var version = _store.BanVersion;
                viewVersion = _lastViewVersion;
                if (version == _lastViewVersion && DateTimeOffset.UtcNow - _lastViewBuilt < ViewRefresh)
                {
                    signature = _lastBanViewSignature;
                }
                else
                {
                    var view = BuildBanView(out signature);
                    request.BanView = signature == _lastBanViewSignature ? null : view;
                    viewVersion = version;
                    viewBuilt = true;
                }
                var batch = _exportRequests.Take(200).ToList(); // server limit per report; the rest are asked again
                BuildExports(batch, out var exports, out var missing);
                request.Exports = exports.Count > 0 ? exports : null;
                request.Missing = missing.Count > 0 ? missing : null;
                answered.AddRange(batch);
            }

            var response = await _client.ReportAsync(request, ct).ConfigureAwait(false);
            if (main)
            {
                // Remembered only now: a report that failed must send the view again.
                _lastBanViewSignature = signature;
                if (viewBuilt) { _lastViewVersion = viewVersion; _lastViewBuilt = DateTimeOffset.UtcNow; }
            }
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
                    scope, response.Config.ScopeApplySeq, response.Config.RelayPrefix, response.Config.ExternalPrefix);
                if (response.Config.Main && !wasMain) { _lastBanViewSignature = null; _lastViewVersion = -1; } // send the full list on the next report
                Logger.Info("[SXBR] Applied dashboard settings v" + response.Config.Version + ": group " + response.Config.GroupId
                            + (response.Config.Main ? ", main server" + (response.Config.LocalRelay ? ", local relay on" : "") : ", not the main server")
                            + (scope != null ? ", default scope " + scope : "") + ".");
                if (rescoped > 0) Logger.Info("[SXBR] Changed " + rescoped + " existing ban(s) issued here to " + scope + " as requested in the dashboard.");
            }

            // Answered on the next report; the server repeats a request until it gets an answer.
            _exportRequests = (response.ExportRequests ?? new List<string>()).Distinct().ToList();

            var results = new List<ResultItem>();
            _testItems.Clear();
            foreach (var item in response.Incoming ?? new List<IncomingItem>())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var result = await HandleIncomingAsync(item).ConfigureAwait(false);
                    results.Add(new ResultItem { Type = item.Type, Id = item.Id, Result = result });
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is ProtocolMismatchException))
                {
                    Logger.Warn("[SXBR] " + Label(item) + " failed, will be offered again: " + ex.Message);
                }
            }
            if (results.Count > 0)
            {
                // The applied items are written to the data file before the central server hears about them. If the server stops
                // before this write, no result was sent and the item is offered again; once it was sent, the record is on disk.
                _store.Flush();
                await SendResultsAsync(response.Incoming, results, ct).ConfigureAwait(false);
            }
        }

        private static string Label(IncomingItem item) => item.Type + " " + item.Id + " (" + item.Kind + ")";

        /// <summary>
        /// Sends every result of this report in one call. Posting each result separately right after the report made bursts
        /// that a rate limit in front of the central server (Cloudflare 429, error 1015) rejected. Central servers without the
        /// batch call (404/405) get the old one call per result. Results that do not arrive are offered again next cycle,
        /// and applying the same item twice is safe (the plugin finds the ban it already applied).
        /// </summary>
        private async Task SendResultsAsync(List<IncomingItem> items, List<ResultItem> results, CancellationToken ct)
        {
            var byKey = new Dictionary<string, string>();
            foreach (var i in items) byKey[i.Type + ":" + i.Id] = Label(i);
            if (_batchResults)
            {
                try
                {
                    var res = await _client.PostResultsAsync(results, ct).ConfigureAwait(false);
                    var answers = new Dictionary<string, ResultItem>();
                    foreach (var a in res?.Results ?? new List<ResultItem>()) answers[a.Type + ":" + a.Id] = a;
                    foreach (var r in results)
                    {
                        var label = byKey.TryGetValue(r.Type + ":" + r.Id, out var l) ? l : r.Type + " " + r.Id;
                        if (answers.TryGetValue(r.Type + ":" + r.Id, out var a) && a.Error != null)
                            Logger.Warn("[SXBR] " + label + " result " + r.Result + " was not accepted (" + a.Error + "); it will be offered again.");
                        else
                            _plugin.Debug(label + ": " + DescribeResult(r) + ".");
                    }
                    return;
                }
                catch (RelayException ex) when (ex.Status == 404 || ex.Status == 405)
                {
                    _batchResults = false; // older central server
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is ProtocolMismatchException))
                {
                    Logger.Warn("[SXBR] Sending " + results.Count + " result(s) failed, the items will be offered again: " + ex.Message);
                    return;
                }
            }

            foreach (var r in results)
            {
                var label = byKey.TryGetValue(r.Type + ":" + r.Id, out var l) ? l : r.Type + " " + r.Id;
                try
                {
                    await _client.PostResultAsync(r.Type, r.Id, r.Result, ct).ConfigureAwait(false);
                    _plugin.Debug(label + ": " + DescribeResult(r) + ".");
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is ProtocolMismatchException))
                {
                    Logger.Warn("[SXBR] " + label + " failed, will be offered again: " + ex.Message);
                }
            }
        }

        private string DescribeResult(ResultItem r)
            => _testItems.Remove(r.Type + ":" + r.Id) ? "test received (answered " + r.Result + ", not applied by design)" : r.Result;

        private async Task<string> HandleIncomingAsync(IncomingItem item)
        {
            if (item.Type == "EDIT") return await HandleEditAsync(item).ConfigureAwait(false);

            BanSource source;
            // Older central servers send no origin: treat the delivery as external, as before.
            if (item.Type == "DELIVERY") source = item.Origin == "ISSUED" ? BanSource.Issued : BanSource.Delivery;
            else if (item.Type == "RELAY") source = BanSource.Relay;
            else return "REJECTED";

            var payload = ReadPayload(item.Payload);
            if (payload == null || string.IsNullOrWhiteSpace(payload.Target)) return "REJECTED";
            payload.Target = BanTarget.Normalize(payload.TargetType, payload.Target);
            if (!BanTarget.IsValid(payload.TargetType, payload.Target)) return "REJECTED";
            payload.Nickname = BanTarget.CleanText(payload.Nickname, 100);
            payload.Reason = BanTarget.CleanText(payload.Reason, 1000);

            if (item.Kind == "EXPIRY" || item.Kind == "LIFT")
                return await MainThread.Run(() => ApplyReceivedEdit(item, payload, source)).ConfigureAwait(false);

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
                // REJECTED is the agreed answer for a test (the dashboard shows it as "received"); it is not an error.
                Logger.Info("[SXBR] Test ban received (" + item.Type + " " + item.Id + ", " + item.Kind + " " + payload.TargetType + " "
                            + BanTarget.Mask(payload.TargetType, payload.Target) + "): delivery works; not added to the game's ban list (test).");
                _testItems.Add(item.Type + ":" + item.Id);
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
                var kicked = GameBans.KickMatching(payload.TargetType, payload.Target, handlers.GameReason(payload, source));
                if (kicked > 0) _plugin.Debug("Disconnected " + kicked + " online player(s) for " + item.Type + " " + item.Id + ".");
                return "APPLIED";
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// A duration change or lift sent by another group (DELIVERY) or by this group's main server (RELAY). Payload is the
        /// ban as it is after the change. Only the ban this server received for the same target is changed (bans issued here
        /// stay, like REVOKE); without one the answer is APPLIED and nothing changes.
        /// </summary>
        private string ApplyReceivedEdit(IncomingItem item, BanPayload payload, BanSource source)
        {
            var handlers = _plugin.BanHandlers;
            if (handlers == null) throw new InvalidOperationException("SXBR is stopped.");
            var record = _store.FindActiveReceived(payload.TargetType, payload.Target);
            if (record == null)
            {
                _plugin.Debug(Label(item) + ": no received ban on " + BanTarget.Mask(payload.TargetType, payload.Target) + ", nothing to change.");
                return "APPLIED";
            }
            var lift = item.Kind == "LIFT" || (payload.ExpiresAt != null && payload.ExpiresAt <= DateTimeOffset.UtcNow);
            if (!lift && record.ExpiresAt == payload.ExpiresAt) return "APPLIED";
            if (!(lift ? handlers.Lift(record) : handlers.ChangeExpiry(record, payload.ExpiresAt))) return "REJECTED";
            Logger.Info("[SXBR] Ban " + record.BanRef + (lift ? " lifted" : " now expires " + (payload.ExpiresAt?.ToString("u") ?? "never"))
                        + " (" + Label(item) + ").");
            // A change received on the main server is passed on like a received ban (local relay on).
            if (source != BanSource.Relay) handlers.RelayReceivedEdit(lift ? "LIFT" : "EXPIRY", _store.FindByRef(record.BanRef) ?? record);
            return "APPLIED";
        }

        /// <summary>
        /// Dashboard edit of a ban held here (main server only). Payload {banRef, expiresAt, relayLocal}.
        /// EXPIRY: new expiry, null = permanent. LIFT: soft lift, the expiry becomes the issue time.
        /// APPLIED when the game's ban was changed, REJECTED when the ban is gone, was relayed here, or the request is unknown.
        /// With relayLocal the changed ban is relayed (same kind) so the group's other servers change their copies too.
        /// </summary>
        private async Task<string> HandleEditAsync(IncomingItem item)
        {
            if (item.Kind != "EXPIRY" && item.Kind != "LIFT") return "REJECTED";
            var lift = item.Kind == "LIFT";
            EditPayload edit;
            try { edit = string.IsNullOrEmpty(item.Payload) ? null : JsonSerializer.Deserialize<EditPayload>(item.Payload, LocalBanStore.Json); }
            catch (JsonException) { edit = null; }
            if (edit == null || string.IsNullOrWhiteSpace(edit.BanRef)) return "REJECTED";
            if (!lift && edit.ExpiresAt != null && edit.ExpiresAt <= DateTimeOffset.UtcNow) return "REJECTED";

            return await MainThread.Run(() =>
            {
                var handlers = _plugin.BanHandlers;
                if (handlers == null) throw new InvalidOperationException("SXBR is stopped.");
                if (!_store.IsMain) return "REJECTED";
                var record = _store.FindByRef(edit.BanRef);
                if (record == null || record.Source == BanSource.Relay) return "REJECTED";
                // Already done: the result was lost last time (the relay, if asked for, was queued then).
                if (lift ? record.IsLifted : record.IsActive(DateTimeOffset.UtcNow) && record.ExpiresAt == edit.ExpiresAt) return "APPLIED";
                if (!record.IsActive(DateTimeOffset.UtcNow)) return "REJECTED";
                if (!(lift ? handlers.Lift(record) : handlers.ChangeExpiry(record, edit.ExpiresAt))) return "REJECTED";
                Logger.Info("[SXBR] Ban " + record.BanRef + (lift ? " lifted (expiry set to its issue time)" : " now expires " + (edit.ExpiresAt?.ToString("u") ?? "never"))
                            + " (dashboard edit " + item.Id + (edit.RelayLocal ? ", sent to the group's other servers" : "") + ").");
                if (edit.RelayLocal) handlers.RelayEdit(item.Kind, _store.FindByRef(record.BanRef) ?? record);
                return "APPLIED";
            }).ConfigureAwait(false);
        }

        private sealed class EditPayload
        {
            public string BanRef { get; set; }
            /// <summary>EXPIRY only. Null = permanent.</summary>
            public DateTimeOffset? ExpiresAt { get; set; }
            /// <summary>Also change the copies on the group's other servers (relay).</summary>
            public bool RelayLocal { get; set; }
        }

        private void BuildExports(List<string> refs, out List<ExportDto> exports, out List<string> missing)
        {
            exports = new List<ExportDto>();
            missing = new List<string>();
            var now = DateTimeOffset.UtcNow;
            foreach (var r in refs)
            {
                var b = _store.FindByRef(r);
                // A softly lifted ban is still exported: the dashboard sends the lift to shared groups with its content.
                if (b == null || !(b.IsActive(now) || b.IsLifted) || b.Scope != BanScope.PUBLIC || b.Source == BanSource.Relay)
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
                    Origin = b.Source == BanSource.Delivery ? "SXBR" : b.Source == BanSource.Issued ? "ISSUED" : "LOCAL",
                });
            }
            // A 64-bit hash of the view's content stands in for the old concatenated string (megabytes at thousands of bans).
            var h = 14695981039346656037UL;
            foreach (var v in view)
            {
                h = Mix(h, v.BanRef); h = Mix(h, v.Scope); h = Mix(h, v.Origin); h = Mix(h, v.TargetDisplay); h = Mix(h, v.Reason);
                h = Mix(h, v.ExpiresAt?.ToUnixTimeSeconds().ToString());
                h = Mix(h, ";");
            }
            signature = view.Count + ":" + h.ToString("x");
            return view;
        }

        /// <summary>FNV-1a over the characters of <paramref name="s"/> (null counts as a separator), folded into <paramref name="h"/>.</summary>
        private static ulong Mix(ulong h, string s)
        {
            if (s != null)
                foreach (var c in s) { h ^= c; h *= 1099511628211UL; }
            h ^= 0x1F; h *= 1099511628211UL;
            return h;
        }

        private static BanPayload ReadPayload(string json)
        {
            try { return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<BanPayload>(json, LocalBanStore.Json); }
            catch (JsonException) { return null; }
        }

        private static string Truncate(string s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max);
    }
}
