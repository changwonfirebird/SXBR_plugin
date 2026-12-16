using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using LabApi.Features.Console;

namespace SXBR.Bans
{
    /// <summary>
    /// The plugin's local files, in the folder of this server:
    /// sxbr-settings.json (the last dashboard settings, small, rewritten when they change) and
    /// sxbr-bans.ndjson (ban metadata and the relay queue as a journal: one JSON object per line, appended on every change).
    /// A change is on disk (handed to the operating system) before the call returns, so a server that stops right after loses nothing.
    /// The journal is rewritten compactly at start and when it has grown to twice its live content.
    /// All access goes through one lock because the report loop runs on a background thread.
    /// </summary>
    public sealed class LocalBanStore
    {
        /// <summary>Format of sxbr-settings.json. (2 = the old single sxbr-data.json, migrated on first start.)</summary>
        private const int SchemaVersion = 3;
        private const int LegacySchemaVersion = 2;
        private const int CompactSlack = 2000;

        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() },
            WriteIndented = true,
        };

        /// <summary>The journal lines: compact (no indentation), see the encoder note.</summary>
        private static readonly JsonSerializerOptions Persist = new JsonSerializerOptions
        {
            // One record is one physical line: the default encoder writes line breaks, control characters, U+2028/U+2029 and all
            // non-ASCII text as escapes (\n, \u2028, \uD83D...), and reading the line turns them back into the original characters.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default,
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

        /// <summary>sxbr-settings.json.</summary>
        private sealed class Settings
        {
            public int Schema { get; set; } = SchemaVersion;
            public int? ConfigVersion { get; set; }
            public long? GroupId { get; set; }
            public bool Main { get; set; }
            public bool LocalRelay { get; set; }
            public BanScope? DefaultScope { get; set; }
            public int? ScopeApplySeq { get; set; }
            public string RelayPrefix { get; set; }
            public string ExternalPrefix { get; set; }
        }

        /// <summary>One line of the journal. T: "ban" (full record, latest line per BanRef wins), "relay" (queued), "rdel" (relay sent, by ClientRef), "del" (ban dropped, by BanRef).</summary>
        private sealed class JournalLine
        {
            public string T { get; set; }
            public BanRecord B { get; set; }
            public RelayItem R { get; set; }
            public string Ref { get; set; }
        }

        /// <summary>In-memory state; also the shape of the old single sxbr-data.json (schema 2), read once for migration.</summary>
        private sealed class Data
        {
            public int Schema { get; set; } = LegacySchemaVersion;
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
        private readonly string _settingsPath;
        private readonly string _journalPath;
        private readonly string _legacyPath;
        private Data _data = new Data();

        // Lookups. The ban list can grow to tens of thousands; every lookup the main thread makes goes through these (O(1)),
        // never through a scan of the list. Kept in step with _data.Bans by Add/Reindex; guarded by _lock.
        private readonly Dictionary<string, List<BanRecord>> _byTarget = new Dictionary<string, List<BanRecord>>();
        private readonly Dictionary<string, BanRecord> _byRef = new Dictionary<string, BanRecord>();
        private readonly Dictionary<string, BanRecord> _byOrigin = new Dictionary<string, BanRecord>();
        private long _banVersion;

        // Journal state, all guarded by _lock.
        private StreamWriter _writer;
        private int _lines;                 // lines in the journal file (live and superseded)
        private bool _compacting;
        private List<string> _compactTail;  // lines appended while a compaction runs; added to the new file before it replaces the old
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
            _settingsPath = Path.Combine(directory, "sxbr-settings.json");
            _journalPath = Path.Combine(directory, "sxbr-bans.ndjson");
            _legacyPath = Path.Combine(directory, "sxbr-data.json");
        }

        /// <summary>Set when a data file could not be used at load time.</summary>
        public string LoadError { get; private set; }

        public void Load()
        {
            lock (_lock)
            {
                var haveJournal = File.Exists(_journalPath);
                var haveSettings = File.Exists(_settingsPath);
                if (!haveJournal && !haveSettings)
                {
                    if (File.Exists(_legacyPath)) MigrateLegacy();
                    return;
                }

                if (haveSettings)
                {
                    var problem = ReadSettings();
                    if (problem != null)
                    {
                        // Keep the plugin (and the game's own bans) running; set the file aside for the admin.
                        var backup = _settingsPath + ".old-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        File.Move(_settingsPath, backup);
                        _data = new Data();
                        LoadError = "Could not use " + _settingsPath + " (" + problem + "). It was moved to " + backup + "; dashboard settings are fetched again.";
                    }
                }
                if (haveJournal) ReplayJournal();
                Reindex();
                if (haveJournal) CompactNow(); // one line per live record from here on
            }
        }

        private string ReadSettings()
        {
            try
            {
                var st = JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsPath), Json);
                if (st == null) return "empty file";
                if (st.Schema != SchemaVersion) return "data format " + st.Schema + " from another version";
                _data.ConfigVersion = st.ConfigVersion;
                _data.GroupId = st.GroupId;
                _data.Main = st.Main;
                _data.LocalRelay = st.LocalRelay;
                _data.DefaultScope = st.DefaultScope;
                _data.ScopeApplySeq = st.ScopeApplySeq;
                _data.RelayPrefix = st.RelayPrefix;
                _data.ExternalPrefix = st.ExternalPrefix;
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        private void ReplayJournal()
        {
            var bans = new List<BanRecord>();
            var position = new Dictionary<string, int>();
            var relays = new List<RelayItem>();
            var bad = 0;
            foreach (var line in File.ReadLines(_journalPath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JournalLine entry;
                try { entry = JsonSerializer.Deserialize<JournalLine>(line, Persist); }
                catch (JsonException) { bad++; continue; } // normally only the last line, cut off by a stop
                if (entry == null) { bad++; continue; }
                switch (entry.T)
                {
                    case "ban" when entry.B?.BanRef != null:
                        if (position.TryGetValue(entry.B.BanRef, out var at)) bans[at] = entry.B;
                        else { position[entry.B.BanRef] = bans.Count; bans.Add(entry.B); }
                        break;
                    case "del" when entry.Ref != null:
                        if (position.TryGetValue(entry.Ref, out var gone)) { bans[gone] = null; position.Remove(entry.Ref); }
                        break;
                    case "relay" when entry.R?.ClientRef != null:
                        relays.Add(entry.R);
                        break;
                    case "rdel" when entry.Ref != null:
                        relays.RemoveAll(r => r.ClientRef == entry.Ref);
                        break;
                    default:
                        bad++;
                        break;
                }
            }
            _data.Bans = bans.Where(b => b != null).ToList();
            _data.Relays = relays;
            if (bad > 1) Logger.Warn("[SXBR] Skipped " + bad + " unreadable line(s) in " + _journalPath + ".");
        }

        /// <summary>First start after the update: the old single file is split into settings and journal, then set aside.</summary>
        private void MigrateLegacy()
        {
            string problem = null;
            try
            {
                var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_legacyPath), Json);
                if (data == null) problem = "empty file";
                else if (data.Schema != LegacySchemaVersion) problem = "data format " + data.Schema + " from an older version";
                else _data = data;
            }
            catch (Exception ex)
            {
                problem = ex.Message;
            }

            if (problem != null)
            {
                var backup = _legacyPath + ".old-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                File.Move(_legacyPath, backup);
                _data = new Data();
                Reindex();
                LoadError = "Could not use " + _legacyPath + " (" + problem + "). It was moved to " + backup + "; bans are re-read from the game's ban list.";
                return;
            }

            Reindex();
            SaveSettings();
            CompactNow();
            File.Move(_legacyPath, _legacyPath + ".migrated-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Logger.Info("[SXBR] Moved the data from " + _legacyPath + " to " + _settingsPath + " and " + _journalPath + ".");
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
                var dropped = !main ? _data.Relays.ToList()
                    : !localRelay ? _data.Relays.Where(r => r.Kind == "BAN" || r.Kind == "REVOKE").ToList() : new List<RelayItem>();
                if (dropped.Count > 0)
                {
                    _data.Relays.RemoveAll(r => dropped.Contains(r));
                    foreach (var r in dropped) LogRelayRemoved(r.ClientRef);
                }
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
                            LogBan(b);
                            changed++;
                        }
                    }
                    if (scopeApplySeq != null) _data.ScopeApplySeq = scopeApplySeq;
                }
                if (changed > 0) _banVersion++;
                SaveSettings();
                return changed;
            }
        }

        public void EnqueueRelay(RelayItem item)
        {
            lock (_lock) { _data.Relays.Add(item); LogRelay(item); }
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
                var removed = _data.Relays.Where(r => set.Contains(r.ClientRef)).Select(r => r.ClientRef).ToList();
                if (removed.Count == 0) return;
                _data.Relays.RemoveAll(r => set.Contains(r.ClientRef));
                foreach (var r in removed) LogRelayRemoved(r);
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
                LogBan(record);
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
                    LogBan(g);
                    added++;
                }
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
                if (hits.Count > 0) { _banVersion++; foreach (var b in hits) LogBan(b); }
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
                if (hits.Count > 0) { _banVersion++; foreach (var b in hits) LogBan(b); }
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
                LogBan(ban);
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
                LogBan(ban);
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
                LogBan(ban);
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
                var old = _data.Bans.Where(b => (b.ExpiresAt != null && b.ExpiresAt < cutoff) || (b.Revoked && b.IssuedAt < cutoff)).ToList();
                if (old.Count == 0) return;
                var set = new HashSet<BanRecord>(old);
                _data.Bans.RemoveAll(set.Contains);
                Reindex();
                _banVersion++;
                foreach (var b in old) LogBanRemoved(b.BanRef);
            }
        }

        // ---- persistence. Callers hold _lock.

        private void SaveSettings()
        {
            try
            {
                var st = new Settings
                {
                    ConfigVersion = _data.ConfigVersion, GroupId = _data.GroupId, Main = _data.Main, LocalRelay = _data.LocalRelay,
                    DefaultScope = _data.DefaultScope, ScopeApplySeq = _data.ScopeApplySeq,
                    RelayPrefix = _data.RelayPrefix, ExternalPrefix = _data.ExternalPrefix,
                };
                var tmp = _settingsPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(st, Json));
                if (File.Exists(_settingsPath)) File.Replace(tmp, _settingsPath, null);
                else File.Move(tmp, _settingsPath);
            }
            catch (Exception ex)
            {
                Logger.Warn("[SXBR] Could not write " + _settingsPath + " (" + ex.Message + ").");
            }
        }

        private void LogBan(BanRecord b) => Append(new JournalLine { T = "ban", B = b });
        private void LogBanRemoved(string banRef) => Append(new JournalLine { T = "del", Ref = banRef });
        private void LogRelay(RelayItem r) => Append(new JournalLine { T = "relay", R = r });
        private void LogRelayRemoved(string clientRef) => Append(new JournalLine { T = "rdel", Ref = clientRef });

        /// <summary>Adds one line to the journal and hands it to the operating system (a few hundred bytes, independent of the list size).</summary>
        private void Append(JournalLine entry)
        {
            var text = JsonSerializer.Serialize(entry, Persist);
            _compactTail?.Add(text);
            try
            {
                OpenWriter();
                _writer.WriteLine(text);
                _lines++;
            }
            catch (Exception ex)
            {
                Logger.Warn("[SXBR] Could not append to " + _journalPath + " (" + ex.Message + "); the change is kept in memory only until the next rewrite.");
                CloseWriter();
            }
            if (!_compacting && _lines > 2 * (_data.Bans.Count + _data.Relays.Count) + CompactSlack) StartCompact();
        }

        private void OpenWriter()
        {
            if (_writer != null) return;
            var fs = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            // A stop in the middle of a line leaves it without a line break; start on a fresh line.
            if (fs.Length > 0)
            {
                using (var probe = new FileStream(_journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    probe.Seek(-1, SeekOrigin.End);
                    if (probe.ReadByte() != '\n') fs.WriteByte((byte)'\n');
                }
            }
            _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        }

        private void CloseWriter()
        {
            try { _writer?.Dispose(); } catch { /* already broken */ }
            _writer = null;
        }

        /// <summary>Rewrites the journal with one line per live record. Start of the plugin only (nothing else is running yet).</summary>
        private void CompactNow()
        {
            CloseWriter();
            var tmp = _journalPath + ".tmp";
            WriteSnapshot(tmp, _data.Bans, _data.Relays);
            if (File.Exists(_journalPath)) File.Replace(tmp, _journalPath, null);
            else File.Move(tmp, _journalPath);
            _lines = _data.Bans.Count + _data.Relays.Count;
        }

        private static void WriteSnapshot(string path, List<BanRecord> bans, List<RelayItem> relays)
        {
            using (var w = new StreamWriter(path, false, new UTF8Encoding(false)) { NewLine = "\n" })
            {
                foreach (var b in bans) w.WriteLine(JsonSerializer.Serialize(new JournalLine { T = "ban", B = b }, Persist));
                foreach (var r in relays) w.WriteLine(JsonSerializer.Serialize(new JournalLine { T = "relay", R = r }, Persist));
            }
        }

        /// <summary>
        /// The journal holds many superseded lines: write the live ones to a new file on another thread, then (briefly under the lock)
        /// add what was appended meanwhile and swap the files. The caller holds _lock; only the copy of the list happens here.
        /// </summary>
        private void StartCompact()
        {
            _compacting = true;
            _compactTail = new List<string>();
            var bans = _data.Bans.Select(b => b.Clone()).ToList();
            var relays = _data.Relays.ToList();
            ThreadPool.QueueUserWorkItem(_ => FinishCompact(bans, relays));
        }

        private void FinishCompact(List<BanRecord> bans, List<RelayItem> relays)
        {
            var tmp = _journalPath + ".tmp";
            try
            {
                WriteSnapshot(tmp, bans, relays);
                lock (_lock)
                {
                    if (_compactTail.Count > 0) File.AppendAllText(tmp, string.Join("\n", _compactTail) + "\n", new UTF8Encoding(false));
                    CloseWriter();
                    File.Replace(tmp, _journalPath, null);
                    _lines = bans.Count + relays.Count + _compactTail.Count;
                    _compacting = false;
                    _compactTail = null;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("[SXBR] Could not compact " + _journalPath + " (" + ex.Message + ").");
                lock (_lock) { _compacting = false; _compactTail = null; }
                try { File.Delete(tmp); } catch { /* leave it */ }
            }
        }

        /// <summary>Appends are already handed to the operating system; kept so callers can state the order (write, then tell the server).</summary>
        public void Flush()
        {
            lock (_lock)
            {
                try { _writer?.Flush(); } catch { /* reported by the next append */ }
            }
        }

        /// <summary>Closes the journal on plugin shutdown (a later change reopens it).</summary>
        public void Close()
        {
            lock (_lock) CloseWriter();
        }
    }
}
