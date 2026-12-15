using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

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
        private readonly string _path;
        private Data _data = new Data();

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
                Save();
                return changed;
            }
        }

        public void EnqueueRelay(RelayItem item)
        {
            lock (_lock) { _data.Relays.Add(item); Save(); }
        }

        /// <summary>
        /// Removes a REVOKE for the target that was queued a moment ago and returns the ban it lifted, or null. The game reports
        /// a duration change as a revoke followed by a new ban; the caller turns the pair into one EXPIRY or LIFT.
        /// </summary>
        public BanPayload TakePendingRevoke(BanTargetType type, string target, TimeSpan window)
        {
            var normalized = BanTarget.Normalize(type, target);
            var cutoff = DateTimeOffset.UtcNow - window;
            lock (_lock)
            {
                for (var i = _data.Relays.Count - 1; i >= 0; i--)
                {
                    var item = _data.Relays[i];
                    if (item.Kind != "REVOKE" || item.QueuedAt < cutoff) continue;
                    BanPayload payload;
                    try { payload = JsonSerializer.Deserialize<BanPayload>(item.Payload, Json); }
                    catch (JsonException) { continue; }
                    if (payload == null || payload.TargetType != type || BanTarget.Normalize(type, payload.Target) != normalized) continue;
                    _data.Relays.RemoveAt(i);
                    Save();
                    return payload;
                }
                return null;
            }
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
                if (_data.Relays.RemoveAll(r => set.Contains(r.ClientRef)) > 0) Save();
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
                var existing = _data.Bans.FirstOrDefault(b => b.IsActive(now) && b.SameTarget(record.TargetType, record.Target));
                if (existing != null)
                {
                    existing.Reason = record.Reason;
                    existing.ExpiresAt = record.ExpiresAt;
                    existing.Nickname = record.Nickname ?? existing.Nickname;
                    if (!fromSxbr && existing.IsReceived)
                    {
                        existing.Source = BanSource.Local;
                        existing.OriginId = null;
                        existing.Scope = record.Scope;
                    }
                    record = existing;
                }
                else
                {
                    _data.Bans.Add(record);
                }
                Save();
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
                    if (_data.Bans.Any(b => b.IsActive(now) && b.SameTarget(g.TargetType, g.Target))) continue;
                    _data.Bans.Add(g);
                    added++;
                }
                if (added > 0) Save();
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
                var hits = _data.Bans.Where(b => b.IsActive(now) && b.SameTarget(type, normalized) && (onlySource == null || b.Source == onlySource)).ToList();
                foreach (var b in hits) b.Revoked = true;
                if (hits.Count > 0) Save();
                return hits;
            }
        }

        public BanRecord FindActive(BanTargetType type, string normalizedTarget, BanSource? onlySource = null)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
                return _data.Bans.FirstOrDefault(b => b.IsActive(now) && b.SameTarget(type, normalizedTarget) && (onlySource == null || b.Source == onlySource));
        }

        /// <summary>True if a delivery or relay with this id was already applied.</summary>
        public bool HasOrigin(BanSource source, long id)
        {
            lock (_lock) return _data.Bans.Any(b => b.Source == source && b.OriginId == id);
        }

        /// <summary>Active bans on the target that the plugin applied (delivery or relay).</summary>
        public bool HasActiveReceived(BanTargetType type, string normalizedTarget)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock) return _data.Bans.Any(b => b.IsActive(now) && b.IsReceived && b.SameTarget(type, normalizedTarget));
        }

        /// <summary>Revokes the active received bans on the target. Returns how many.</summary>
        public int RevokeReceived(BanTargetType type, string normalizedTarget)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                var hits = _data.Bans.Where(b => b.IsActive(now) && b.IsReceived && b.SameTarget(type, normalizedTarget)).ToList();
                foreach (var b in hits) b.Revoked = true;
                if (hits.Count > 0) Save();
                return hits.Count;
            }
        }

        public BanRecord FindByRef(string banRef)
        {
            lock (_lock) return _data.Bans.FirstOrDefault(b => b.BanRef == banRef);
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
                var ban = _data.Bans.FirstOrDefault(b => b.BanRef == banRef && b.IsActive(now));
                if (ban == null) return false;
                ban.ExpiresAt = expiresAt;
                Save();
                return true;
            }
        }

        /// <summary>Soft lift: sets the expiry to the issue time, so the record stays but the ban is over. False if the ban is unknown or revoked.</summary>
        public bool Lift(string banRef)
        {
            lock (_lock)
            {
                var ban = _data.Bans.FirstOrDefault(b => b.BanRef == banRef && !b.Revoked);
                if (ban == null) return false;
                ban.ExpiresAt = ban.IssuedAt;
                Save();
                return true;
            }
        }

        /// <summary>The active ban on the target that the plugin applied (delivery, issued or relay), or null.</summary>
        public BanRecord FindActiveReceived(BanTargetType type, string normalizedTarget)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock) return _data.Bans.FirstOrDefault(b => b.IsActive(now) && b.IsReceived && b.SameTarget(type, normalizedTarget));
        }

        /// <summary>Changes the scope of an active ban. Returns false if there is none or it already has that scope.</summary>
        public bool SetScope(string banRef, BanScope scope)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                var ban = _data.Bans.FirstOrDefault(b => b.BanRef == banRef && b.IsActive(now));
                if (ban == null || ban.Scope == scope) return false;
                ban.Scope = scope;
                Save();
                return true;
            }
        }

        /// <summary>Drops expired and revoked bans older than 30 days so the file does not grow forever.</summary>
        public void Prune()
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
            lock (_lock)
            {
                if (_data.Bans.RemoveAll(b => (b.ExpiresAt != null && b.ExpiresAt < cutoff) || (b.Revoked && b.IssuedAt < cutoff)) > 0)
                    Save();
            }
        }

        private void Save()
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_data, Json));
            if (File.Exists(_path)) File.Replace(tmp, _path, null);
            else File.Move(tmp, _path);
        }
    }
}
