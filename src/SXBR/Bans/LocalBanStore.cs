using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SXBR.Bans
{
    /// <summary>
    /// The plugin's local files: bans.json (originals + hash index), outbox, pending reviews and sync state.
    /// All access goes through one lock because the report loop runs on a background thread.
    /// </summary>
    public sealed class LocalBanStore
    {
        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() },
            WriteIndented = true,
        };

        private sealed class Data
        {
            public int Schema { get; set; } = 1;
            public int? ConfigVersion { get; set; }
            public string ConfigJson { get; set; }
            public List<BanRecord> Bans { get; set; } = new List<BanRecord>();
            public List<OutgoingItem> Outbox { get; set; } = new List<OutgoingItem>();
            public List<PendingReview> PendingReviews { get; set; } = new List<PendingReview>();
        }

        private readonly object _lock = new object();
        private readonly string _path;
        private Data _data = new Data();
        private HashSet<string> _hashIndex = new HashSet<string>();

        public LocalBanStore(string directory)
        {
            Directory.CreateDirectory(directory);
            _path = Path.Combine(directory, "sxbr-data.json");
        }

        public void Load()
        {
            lock (_lock)
            {
                if (File.Exists(_path))
                {
                    try
                    {
                        _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path), Json) ?? new Data();
                    }
                    catch (Exception ex)
                    {
                        // Keep the plugin (and the game's own bans) running; set the unreadable file aside for the admin.
                        var backup = _path + ".corrupt-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        File.Move(_path, backup);
                        _data = new Data();
                        LoadError = "Could not read " + _path + " (" + ex.Message + "). It was moved to " + backup + " and an empty store was started.";
                    }
                }
                RebuildIndex();
            }
        }

        /// <summary>Set when the data file could not be read at load time.</summary>
        public string LoadError { get; private set; }

        public int? ConfigVersion { get { lock (_lock) return _data.ConfigVersion; } }
        public string ConfigJson { get { lock (_lock) return _data.ConfigJson; } }

        public void SetConfig(int version, string json)
        {
            lock (_lock)
            {
                _data.ConfigVersion = version;
                _data.ConfigJson = json;
                Save();
            }
        }

        /// <summary>Adds or replaces a local ban for the same target. Returns the stored record.</summary>
        public BanRecord UpsertLocal(BanRecord record)
        {
            lock (_lock)
            {
                var existing = _data.Bans.FirstOrDefault(b => b.Source == BanSource.Local && b.TargetHash == record.TargetHash && !b.Revoked);
                if (existing != null)
                {
                    existing.Reason = record.Reason;
                    existing.ExpiresAt = record.ExpiresAt;
                    existing.Nickname = record.Nickname ?? existing.Nickname;
                    record = existing;
                }
                else
                {
                    _data.Bans.Add(record);
                }
                RebuildIndex();
                Save();
                return record;
            }
        }

        public void AddRemote(BanRecord record)
        {
            lock (_lock)
            {
                if (record.DeliveryId != null && _data.Bans.Any(b => b.DeliveryId == record.DeliveryId)) return;
                _data.Bans.Add(record);
                RebuildIndex();
                Save();
            }
        }

        /// <summary>Marks every active ban on the target as revoked. Returns the revoked local records.</summary>
        public List<BanRecord> Revoke(string targetHash, BanSource? onlySource = null)
        {
            lock (_lock)
            {
                var hits = _data.Bans.Where(b => !b.Revoked && b.TargetHash == targetHash && (onlySource == null || b.Source == onlySource)).ToList();
                foreach (var b in hits) b.Revoked = true;
                if (hits.Count > 0) { RebuildIndex(); Save(); }
                return hits;
            }
        }

        /// <summary>True if an active ban already exists for this hash (used for overlap checks).</summary>
        public bool HasActive(string targetHash)
        {
            lock (_lock) return _hashIndex.Contains(targetHash);
        }

        /// <summary>Finds an active remote ban for a connecting player. Local bans are enforced by the game itself.</summary>
        public BanRecord FindActiveRemote(string userIdHash, string ipHash)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_lock)
            {
                return _data.Bans.FirstOrDefault(b => b.Source == BanSource.Remote && b.IsActive(now)
                                                      && (b.TargetHash == userIdHash || b.TargetHash == ipHash));
            }
        }

        public List<BanRecord> ActiveBans()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_lock) return _data.Bans.Where(b => b.IsActive(now)).ToList();
        }

        public BanStoreCounts Counts()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_lock)
            {
                var active = _data.Bans.Where(b => b.IsActive(now)).ToList();
                return new BanStoreCounts
                {
                    LocalLocal = active.Count(b => b.Source == BanSource.Local && b.Propagation == Propagation.LOCAL),
                    LocalPublic = active.Count(b => b.Source == BanSource.Local && b.Propagation == Propagation.PUBLIC),
                    Remote = active.Count(b => b.Source == BanSource.Remote),
                    Outbox = _data.Outbox.Count,
                    PendingReviews = _data.PendingReviews.Count,
                };
            }
        }

        /// <summary>Active bans matching a ban reference prefix (case-insensitive).</summary>
        public List<BanRecord> FindActiveByRef(string refPrefix)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_lock)
            {
                return _data.Bans.Where(b => b.IsActive(now) && b.BanRef.StartsWith(refPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
            }
        }

        /// <summary>
        /// Changes the propagation of a local ban. LOCAL to PUBLIC queues the ban for delivery.
        /// PUBLIC to LOCAL drops it from the outbox if not sent yet; copies partners already received stay with them,
        /// because remote sharing is delivery, not sync (a revoke is the only way to lift them).
        /// Returns false if the ban is not an active local ban or already has that propagation.
        /// </summary>
        public bool SetPropagation(string banRef, Propagation propagation, Func<BanRecord, OutgoingItem> makeBanItem)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_lock)
            {
                var ban = _data.Bans.FirstOrDefault(b => b.BanRef == banRef && b.Source == BanSource.Local && b.IsActive(now));
                if (ban == null || ban.Propagation == propagation) return false;
                ban.Propagation = propagation;
                if (propagation == Propagation.PUBLIC)
                    _data.Outbox.Add(makeBanItem(ban));
                else
                    _data.Outbox.RemoveAll(o => o.Kind == "BAN" && o.EntryHmac == ban.TargetHash);
                Save();
                return true;
            }
        }

        public void Enqueue(OutgoingItem item)
        {
            lock (_lock) { _data.Outbox.Add(item); Save(); }
        }

        public List<OutgoingItem> PeekOutbox(int max)
        {
            lock (_lock) return _data.Outbox.Take(max).ToList();
        }

        public void RemoveFromOutbox(IEnumerable<string> clientRefs)
        {
            var set = new HashSet<string>(clientRefs);
            lock (_lock)
            {
                if (_data.Outbox.RemoveAll(o => set.Contains(o.ClientRef)) > 0) Save();
            }
        }

        public void AddPendingReview(PendingReview review)
        {
            lock (_lock)
            {
                if (_data.PendingReviews.Any(p => p.DeliveryId == review.DeliveryId)) return;
                _data.PendingReviews.Add(review);
                Save();
            }
        }

        /// <summary>Recomputes every target hash, e.g. after the hash key in the server config changed.</summary>
        public void Rehash(Func<BanTargetType, string, string> hash)
        {
            lock (_lock)
            {
                foreach (var b in _data.Bans) b.TargetHash = hash(b.TargetType, b.Target);
                // Items queued before the key arrived carry the old hash; partners would not match them.
                foreach (var o in _data.Outbox)
                {
                    var p = TryReadPayload(o.Payload);
                    if (p != null) o.EntryHmac = hash(p.TargetType, p.Target);
                }
                RebuildIndex();
                Save();
            }
        }

        /// <summary>Drops expired and revoked bans older than 30 days so the file does not grow forever.</summary>
        public void Prune()
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds();
            lock (_lock)
            {
                if (_data.Bans.RemoveAll(b => b.ExpiresAt < cutoff || (b.Revoked && b.IssuedAt < cutoff)) > 0)
                {
                    RebuildIndex();
                    Save();
                }
            }
        }

        private static BanPayload TryReadPayload(string json)
        {
            try { return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<BanPayload>(json, Json); }
            catch { return null; }
        }

        private void RebuildIndex()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _hashIndex = new HashSet<string>(_data.Bans.Where(b => b.IsActive(now)).Select(b => b.TargetHash));
        }

        private void Save()
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_data, Json));
            if (File.Exists(_path)) File.Replace(tmp, _path, null);
            else File.Move(tmp, _path);
        }
    }

    public sealed class BanStoreCounts
    {
        public int LocalLocal { get; set; }
        public int LocalPublic { get; set; }
        public int Remote { get; set; }
        public int Outbox { get; set; }
        public int PendingReviews { get; set; }
    }
}
