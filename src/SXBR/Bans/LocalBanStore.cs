using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using LabApi.Features.Console;

namespace SXBR.Bans
{
    /// <summary>
    /// The plugin's local file: ban metadata (scope, source) and the last dashboard settings.
    /// All access goes through one lock because the report loop runs on a background thread.
    /// </summary>
    public sealed class LocalBanStore
    {
        private const int SchemaVersion = 2;

        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() },
            WriteIndented = true,
        };

        /// <summary>The data file: compact, it is rewritten often and nobody edits it by hand.</summary>
        private static readonly JsonSerializerOptions Persist = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() },
        };

        /// <summary>Compact form for payloads and API bodies (the server caps payload size).</summary>
        public static readonly JsonSerializerOptions Wire = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() },
        };

        private sealed class Data
        {
            public int Schema { get; set; } = SchemaVersion;
            public int? ConfigVersion { get; set; }
            public long? GroupId { get; set; }
            public bool Main { get; set; }
            public bool LocalRelay { get; set; }
            /// <summary>Default scope from the dashboard. Null until the first settings with it arrive.</summary>
            public BanScope? DefaultScope { get; set; }
            /// <summary>Last bulk scope change seen from the dashboard.</summary>
            public int? ScopeApplySeq { get; set; }
            /// <summary>Prefix for bans received through the local relay (empty = none). Null until the dashboard sent it.</summary>
            public string RelayPrefix { get; set; }
            /// <summary>Prefix for bans received as external shares (empty = none). Null until the dashboard sent it.</summary>
            public string ExternalPrefix { get; set; }
            public List<BanRecord> Bans { get; set; } = new List<BanRecord>();
            public List<RelayItem> Relays { get; set; } = new List<RelayItem>();
        }

        private readonly object _lock = new object();
        private readonly object _ioLock = new object();
        private readonly string _path;
        private Data _data = new Data();

        // Lookups. The ban list can grow to tens of thousands; every lookup the main thread makes goes through these (O(1)),
        // never through a scan of the list. Kept in step with _data.Bans by Add/Reindex; guarded by _lock.
        private readonly Dictionary<string, List<BanRecord>> _byTarget = new Dictionary<string, List<BanRecord>>();
        private readonly Dictionary<string, BanRecord> _byRef = new Dictionary<string, BanRecord>();
        private readonly Dictionary<string, BanRecord> _byOrigin = new Dictionary<string, BanRecord>();
        private long _banVersion;

        // The data file is written by a timer thread a moment after the last change (and on Close). The delay is short on purpose: LocalAdmin's exit ends the process without any Unity or CLR callback (measured), so the quit hooks cannot be relied on; only a change made in the last ~100 ms before an exit is lost, and the game's own ban file still holds the ban, never on the caller's thread.
        private const int FlushDelayMs = 100;
        private bool _dirty;
        private bool _flushScheduled;
        private bool _closed;
        private Timer _timer;
        private DateTimeOffset _nextPrune = DateTimeOffset.MinValue;

        private static string TargetKey(BanTargetType type, string normalizedTarget) => (int)type + "|" + normalizedTarget;
        private static string OriginKey(BanSource source, long id) => (int)source + "|" + id;

        /// <summary>Counts every change to the ban list (add, expiry, scope, revoke). Lets the report loop skip rebuilding an unchanged view.</summary>
        public long BanVersion { get { lock (_lock) return _banVersion; } }

        private void AddBan(BanRecord b)
        {
            _data.Bans.Add(b);
            IndexBan(b);
            _banVersion++;
        }

        private void IndexBan(BanRecord b)
        {
            var key = TargetKey(b.TargetType, BanTarget.Normalize(b.TargetType, b.Target));
            if (!_byTarget.TryGetValue(key, out var list)) _byTarget[key] = list = new List<BanRecord>(1);
            list.Add(b);
            if (b.BanRef != null) _byRef[b.BanRef] = b;
            if (b.OriginId != null && !_byOrigin.ContainsKey(OriginKey(b.Source, b.OriginId.Value))) _byOrigin[OriginKey(b.Source, b.OriginId.Value)] = b;
        }

        private void Reindex()
        {
            _byTarget.Clear();
            _byRef.Clear();
            _byOrigin.Clear();
            foreach (var b in _data.Bans) IndexBan(b);
        }

        /// <summary>Records for the target (any state). Caller holds _lock.</summary>
        private List<BanRecord> ForTarget(BanTargetType type, string normalizedTarget)
            => _byTarget.TryGetValue(TargetKey(type, BanTarget.Normalize(type, normalizedTarget)), out var l) ? l : null;

        private BanRecord FirstActive(BanTargetType type, string normalizedTarget, DateTimeOffset now, Func<BanRecord, bool> filter = null)
        {
            var list = ForTarget(type, normalizedTarget);
            if (list == null) return null;
            foreach (var b in list)
                if (b.IsActive(now) && (filter == null || filter(b))) return b;
            return null;
        }

        private List<BanRecord> AllActive(BanTargetType type, string normalizedTarget, DateTimeOffset now, Func<BanRecord, bool> filter = null)
        {
            var hits = new List<BanRecord>();
            var list = ForTarget(type, normalizedTarget);
            if (list == null) return hits;
            foreach (var b in list)
                if (b.IsActive(now) && (filter == null || filter(b))) hits.Add(b);
            return hits;
        }

        public LocalBanStore(string directory)
        {
            Directory.CreateDirectory(directory);
            _path = Path.Combine(directory, "sxbr-data.json");
        }

        /// <summary>Set when the data file could not be used at load time.</summary>
        public string LoadError { get; private set; }

        public void Load()
        {
            lock (_lock)
            {
                if (!File.Exists(_path)) return;
                string problem = null;
                try
                {
                    var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path), Json);
                    if (data == null) problem = "empty file";
                    else if (data.Schema != SchemaVersion) problem = "data format " + data.Schema + " from an older version";
                    else _data = data;
                    Reindex();
                }
                catch (Exception ex)
                {
                    problem = ex.Message;
                }

                if (problem != null)
                {
                    // Keep the plugin (and the game's own bans) running; set the file aside for the admin.
                    var backup = _path + ".old-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    File.Move(_path, backup);
                    _data = new Data();
                    Reindex();
                    LoadError = "Could not use " + _path + " (" + problem + "). It was moved to " + backup + "; bans are re-read from the game's ban list.";
                }
            }
        }

        public int? ConfigVersion { get { lock (_lock) return _data.ConfigVersion; } }
        public long? GroupId { get { lock (_lock) return _data.GroupId; } }
        /// <summary>True when this server is its group's main server.</summary>
        public bool IsMain { get { lock (_lock) return _data.Main; } }
        /// <summary>True when this server is the main server and the group relays its bans to the other servers.</summary>
        public bool RelaysOwnBans { get { lock (_lock) return _data.Main && _data.LocalRelay; } }

        /// <summary>
        /// Text put before the reason of a ban received from this source: the relay prefix for Relay, the external prefix for
        /// Delivery. Null for other sources and before the dashboard sent it; an empty string means none.
        /// </summary>
        public string ReceivedPrefix(BanSource source)
        {
            lock (_lock)
            {
                if (source == BanSource.Relay) return _data.RelayPrefix;
                if (source == BanSource.Delivery) return _data.ExternalPrefix;
                return null;
            }
        }

        /// <summary>The dashboard's default scope, or null before it arrived (the plugin config's DefaultScope applies then).</summary>
        public BanScope? DefaultScope { get { lock (_lock) return _data.DefaultScope; } }

        /// <summary>
        /// True when settings must be fetched again: the server has a default scope this file has not seen yet
        /// (settings stored by a plugin version without it).
        /// </summary>
        public bool NeedsScopeSettings { get { lock (_lock) return _data.ConfigVersion != null && _data.DefaultScope == null; } }

        /// <summary>
        /// Stores the dashboard settings. When <paramref name="scopeApplySeq"/> is higher than the last one seen,
        /// every active ban issued here gets <paramref name="defaultScope"/> (received bans keep theirs).
        /// The first value seen is only stored, so joining a group never changes existing bans.
        /// Returns how many bans changed scope.
        /// </summary>
        public int SetConfig(int version, long? groupId, bool main, bool localRelay, BanScope? defaultScope, int? scopeApplySeq,
                             string relayPrefix, string externalPrefix)
        {
            lock (_lock)
            {
                _data.ConfigVersion = version;
                _data.RelayPrefix = relayPrefix;
                _data.ExternalPrefix = externalPrefix;
                _data.GroupId = groupId;
                _data.Main = main;
                _data.LocalRelay = localRelay;
                // Only the main server sends relays: BAN/REVOKE with local relay on, EXPIRY/LIFT whenever a dashboard edit asked for it.
                if (!main) _data.Relays.Clear();
                else if (!localRelay) _data.Relays.RemoveAll(r => r.Kind == "BAN" || r.Kind == "REVOKE");
                var changed = 0;
                if (defaultScope != null)
                {
                    _data.DefaultScope = defaultScope;
                    if (scopeApplySeq != null && _data.ScopeApplySeq != null && scopeApplySeq > _data.ScopeApplySeq)
                    {
                        var now = DateTimeOffset.UtcNow;
                        foreach (var b in _data.Bans.Where(b => b.IsActive(now) && b.Source == BanSource.Local && b.Scope != defaultScope))
                        {
                            b.Scope = defaultScope.Value;
                            changed++;
                        }
                    }
                    if (scopeApplySeq != null) _data.ScopeApplySeq = scopeApplySeq;
                }
                if (changed > 0) _banVersion++;
                MarkDirty();
                return changed;
            }
        }

        public void EnqueueRelay(RelayItem item)
        {
            lock (_lock) { _data.Relays.Add(item); MarkDirty(); }
        }

        public List<RelayItem> PeekRelays(int max)
        {
            lock (_lock) return _data.Relays.Take(max).ToList();
        }

        public void RemoveRelays(IEnumerable<string> clientRefs)
        {
            var set = new HashSet<string>(clientRefs);
            lock (_lock)
            {
                if (_data.Relays.RemoveAll(r => set.Contains(r.ClientRef)) > 0) MarkDirty();
            }
        }

        public int RelayCount { get { lock (_lock) return _data.Relays.Count; } }

        /// <summary>
        /// Records a ban seen in the game. An active record for the same target is updated in place;
        /// an SXBR record becomes Local unless <paramref name="fromSxbr"/> (an admin re-banned it, so it is theirs now).
        /// </summary>
        public BanRecord Upsert(BanRecord record, bool fromSxbr)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                var existing = FirstActive(record.TargetType, record.Target, now);
                if (existing != null)
                {
                    existing.Reason = record.Reason;
                    existing.ExpiresAt = record.ExpiresAt;
                    existing.Nickname = record.Nickname ?? existing.Nickname;
                    if (!fromSxbr && existing.IsReceived)
                    {
                        if (existing.OriginId != null && _byOrigin.TryGetValue(OriginKey(existing.Source, existing.OriginId.Value), out var o) && ReferenceEquals(o, existing))
                            _byOrigin.Remove(OriginKey(existing.Source, existing.OriginId.Value));
                        existing.Source = BanSource.Local;
                        existing.OriginId = null;
                        existing.Scope = record.Scope;
                    }
                    record = existing;
                    _banVersion++;
                }
                else
                {
                    AddBan(record);
                }
                MarkDirty();
                return record;
            }
        }

        /// <summary>Adds bans from the game's ban list that the store does not know yet. Returns how many were added.</summary>
        public int Import(IEnumerable<BanRecord> gameBans)
        {
            var now = DateTimeOffset.UtcNow;
            var added = 0;
            lock (_lock)
            {
                foreach (var g in gameBans)
                {
                    if (FirstActive(g.TargetType, g.Target, now) != null) continue;
                    AddBan(g);
                    added++;
                }
                if (added > 0) MarkDirty();
            }
            return added;
        }

        /// <summary>Marks every active ban on the target as revoked. Returns the revoked records.</summary>
        public List<BanRecord> Revoke(BanTargetType type, string target, BanSource? onlySource = null)
        {
            var normalized = BanTarget.Normalize(type, target);
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                var hits = AllActive(type, normalized, now, b => onlySource == null || b.Source == onlySource);
                foreach (var b in hits) b.Revoked = true;
                if (hits.Count > 0) { _banVersion++; MarkDirty(); }
                return hits;
            }
        }

        public BanRecord FindActive(BanTargetType type, string normalizedTarget, BanSource? onlySource = null)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock) return FirstActive(type, normalizedTarget, now, b => onlySource == null || b.Source == onlySource);
        }

        /// <summary>True if a delivery or relay with this id was already applied.</summary>
        public bool HasOrigin(BanSource source, long id)
        {
            lock (_lock) return _byOrigin.ContainsKey(OriginKey(source, id));
        }

        /// <summary>Active bans on the target that the plugin applied (delivery or relay).</summary>
        public bool HasActiveReceived(BanTargetType type, string normalizedTarget)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock) return FirstActive(type, normalizedTarget, now, b => b.IsReceived) != null;
        }

        /// <summary>Revokes the active received bans on the target. Returns how many.</summary>
        public int RevokeReceived(BanTargetType type, string normalizedTarget)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                var hits = AllActive(type, normalizedTarget, now, b => b.IsReceived);
                foreach (var b in hits) b.Revoked = true;
                if (hits.Count > 0) { _banVersion++; MarkDirty(); }
                return hits.Count;
            }
        }

        public BanRecord FindByRef(string banRef)
        {
            if (banRef == null) return null;
            lock (_lock) return _byRef.TryGetValue(banRef, out var b) ? b : null;
        }

        public List<BanRecord> ActiveBans()
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock) return _data.Bans.Where(b => b.IsActive(now)).ToList();
        }

        /// <summary>Active bans whose reference starts with the prefix (case-insensitive).</summary>
        public List<BanRecord> FindActiveByRef(string refPrefix)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
                return _data.Bans.Where(b => b.IsActive(now) && b.BanRef.StartsWith(refPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        /// <summary>Sets a new expiry (null = permanent) on an active ban. Returns false if there is none.</summary>
        public bool SetExpiry(string banRef, DateTimeOffset? expiresAt)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                if (banRef == null || !_byRef.TryGetValue(banRef, out var ban) || !ban.IsActive(now)) return false;
                ban.ExpiresAt = expiresAt;
                _banVersion++;
                MarkDirty();
                return true;
            }
        }

        /// <summary>Soft lift: sets the expiry to the issue time, so the record stays but the ban is over. False if the ban is unknown or revoked.</summary>
        public bool Lift(string banRef)
        {
            lock (_lock)
            {
                if (banRef == null || !_byRef.TryGetValue(banRef, out var ban) || ban.Revoked) return false;
                ban.ExpiresAt = ban.IssuedAt;
                _banVersion++;
                MarkDirty();
                return true;
            }
        }

        /// <summary>The active ban on the target that the plugin applied (delivery, issued or relay), or null.</summary>
        public BanRecord FindActiveReceived(BanTargetType type, string normalizedTarget)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock) return FirstActive(type, normalizedTarget, now, b => b.IsReceived);
        }

        /// <summary>Changes the scope of an active ban. Returns false if there is none or it already has that scope.</summary>
        public bool SetScope(string banRef, BanScope scope)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                if (banRef == null || !_byRef.TryGetValue(banRef, out var ban) || !ban.IsActive(now) || ban.Scope == scope) return false;
                ban.Scope = scope;
                _banVersion++;
                MarkDirty();
                return true;
            }
        }

        /// <summary>
        /// Drops expired and revoked bans older than 30 days so the file does not grow forever. Scans the whole list, so it runs
        /// at most every ten minutes however often it is called.
        /// </summary>
        public void Prune()
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                if (now < _nextPrune) return;
                _nextPrune = now.AddMinutes(10);
                var cutoff = now.AddDays(-30);
                if (_data.Bans.RemoveAll(b => (b.ExpiresAt != null && b.ExpiresAt < cutoff) || (b.Revoked && b.IssuedAt < cutoff)) > 0)
                {
                    Reindex();
                    _banVersion++;
                    MarkDirty();
                }
            }
        }

        /// <summary>Marks the data changed and schedules one write a moment later, so a burst of changes is one write. Caller holds _lock.</summary>
        private void MarkDirty()
        {
            _dirty = true;
            if (_flushScheduled || _closed) return;
            _flushScheduled = true;
            _timer?.Dispose();
            _timer = new Timer(_ => Flush(), null, FlushDelayMs, Timeout.Infinite);
        }

        /// <summary>Writes pending changes now (called by the timer thread, and on shutdown).</summary>
        public void Flush()
        {
            lock (_ioLock)
            {
                Data snapshot;
                lock (_lock)
                {
                    _flushScheduled = false;
                    if (!_dirty) return;
                    _dirty = false;
                    snapshot = Snapshot();
                }
                try
                {
                    var json = JsonSerializer.Serialize(snapshot, Persist);
                    var tmp = _path + ".tmp";
                    File.WriteAllText(tmp, json);
                    if (File.Exists(_path)) File.Replace(tmp, _path, null);
                    else File.Move(tmp, _path);
                }
                catch (Exception ex)
                {
                    Logger.Warn("[SXBR] Could not write " + _path + " (" + ex.Message + "); will retry.");
                    lock (_lock) MarkDirty();
                }
            }
        }

        /// <summary>Final write on plugin shutdown; later changes are only written by another Flush.</summary>
        public void Close()
        {
            lock (_lock)
            {
                _closed = true;
                _timer?.Dispose();
                _timer = null;
            }
            Flush();
        }

        /// <summary>A copy to serialize outside the lock (records are mutable). Caller holds _lock.</summary>
        private Data Snapshot() => new Data
        {
            Schema = _data.Schema,
            ConfigVersion = _data.ConfigVersion,
            GroupId = _data.GroupId,
            Main = _data.Main,
            LocalRelay = _data.LocalRelay,
            DefaultScope = _data.DefaultScope,
            ScopeApplySeq = _data.ScopeApplySeq,
            RelayPrefix = _data.RelayPrefix,
            ExternalPrefix = _data.ExternalPrefix,
            Bans = _data.Bans.Select(b => b.Clone()).ToList(),
            Relays = _data.Relays.ToList(),
        };
    }
}
