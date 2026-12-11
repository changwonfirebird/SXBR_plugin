using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SXBR.Bans
{
    /// <summary>
    /// The plugin's local file: ban originals, outbox, pending reviews and dashboard settings.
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
        private int _revision;
        private readonly Dictionary<string, HmacSet> _hmacCache = new Dictionary<string, HmacSet>();

        private sealed class HmacSet
        {
            public int Revision;
            public long Bucket;
            public HashSet<string> Set;
        }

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
                var existing = _data.Bans.FirstOrDefault(b => b.Source == BanSource.Local && !b.Revoked && b.SameTarget(record.TargetType, record.Target));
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

        /// <summary>Marks every active ban on the target as revoked. Returns the revoked records.</summary>
        public List<BanRecord> Revoke(BanTargetType type, string target, BanSource? onlySource = null)
        {
            var normalized = BanHasher.Normalize(type, target);
            lock (_lock)
            {
                var hits = _data.Bans.Where(b => !b.Revoked && b.SameTarget(type, normalized) && (onlySource == null || b.Source == onlySource)).ToList();
                foreach (var b in hits) b.Revoked = true;
                if (hits.Count > 0) { RebuildIndex(); Save(); }
                return hits;
            }
        }

        /// <summary>
        /// True if an active ban (any source) has this entry HMAC under the given relation key.
        /// The HMAC set is built on demand per key and reused until the bans change (or a minute passes, for expiries).
        /// </summary>
        public bool HasActiveHmac(byte[] relationKey, string entryHmac)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var cacheKey = Convert.ToBase64String(relationKey);
            lock (_lock)
            {
                if (!_hmacCache.TryGetValue(cacheKey, out var cached) || cached.Revision != _revision || cached.Bucket != now / 60)
                {
                    var set = new HashSet<string>(_data.Bans.Where(b => b.IsActive(now)).Select(b => BanHasher.Hmac(b.TargetType, b.Target, relationKey)));
                    cached = new HmacSet { Revision = _revision, Bucket = now / 60, Set = set };
                    _hmacCache[cacheKey] = cached;
                }
                return cached.Set.Contains(entryHmac);
            }
        }

        /// <summary>Finds an active remote ban for a connecting player. Local bans are enforced by the game itself.</summary>
        public BanRecord FindActiveRemote(string userId, string ip)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var u = string.IsNullOrEmpty(userId) ? null : BanHasher.Normalize(BanTargetType.UserId, userId);
            var i = string.IsNullOrEmpty(ip) ? null : BanHasher.Normalize(BanTargetType.IP, ip);
            lock (_lock)
            {
                return _data.Bans.FirstOrDefault(b => b.Source == BanSource.Remote && b.IsActive(now)
                                                      && ((u != null && b.SameTarget(BanTargetType.UserId, u)) || (i != null && b.SameTarget(BanTargetType.IP, i))));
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
                {
                    _data.Outbox.RemoveAll(o => o.Kind == "BAN" && o.BanRef == ban.BanRef);
                    _data.Outbox.Add(makeBanItem(ban));
                }
                else
                    _data.Outbox.RemoveAll(o => o.Kind == "BAN" && o.BanRef == ban.BanRef);
                Save();
                return true;
            }
        }

        /// <summary>
        /// Queues an item, folding it into unsent items for the same ban: a newer BAN replaces an unsent BAN,
        /// and a REVOKE cancels an unsent BAN outright (partners never saw it, so there is nothing to lift).
        /// </summary>
        public void Enqueue(OutgoingItem item)
        {
            lock (_lock)
            {
                var hadUnsentBan = item.BanRef != null && _data.Outbox.RemoveAll(o => o.BanRef == item.BanRef && o.Kind == "BAN") > 0;
                if (!(item.Kind == "REVOKE" && hadUnsentBan))
                    _data.Outbox.Add(item);
                Save();
            }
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

        /// <summary>Call after any change to the ban list so cached HMAC sets are rebuilt.</summary>
        private void RebuildIndex()
        {
            _revision++;
            _hmacCache.Clear();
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
