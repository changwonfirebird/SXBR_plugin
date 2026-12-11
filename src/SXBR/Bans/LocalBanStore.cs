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
                    _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path), Json) ?? new Data();
                RebuildIndex();
            }
        }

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
}
