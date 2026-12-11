using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using LabApi.Events.Handlers;
using LabApi.Features.Console;
using LabApi.Features.Wrappers;
using LabApi.Loader.Features.Paths;
using LabApi.Loader.Features.Plugins;
using LabApi.Loader.Features.Plugins.Enums;
using SXBR.Bans;
using SXBR.Handlers;
using SXBR.Relay;

namespace SXBR
{
    /// <summary>
    /// SXBR (SCP:SL Cross-server Ban Relay) plugin.
    /// Keeps ban originals locally, sends PUBLIC bans to partner hosts through the central server,
    /// and enforces bans received from them. Player join/leave is not collected.
    /// </summary>
    public sealed class SxbrPlugin : Plugin<SxbrConfig>
    {
        public const string PluginVersion = "0.2.0";

        /// <summary>The enabled plugin, for commands. Null while disabled.</summary>
        public static SxbrPlugin Instance { get; private set; }

        public override string Name => "SXBR";
        public override string Description => "Relays bans between SCP:SL servers that agreed to share them.";
        public override string Author => "changwonfirebird";
        public override Version Version => new Version(PluginVersion);
        public override Version RequiredApiVersion => new Version(1, 2, 0);
        public override LoadPriority Priority => LoadPriority.Medium;

        /// <summary>HMAC key per sharing relation id, from the dashboard settings. Empty until configured.</summary>
        public IReadOnlyDictionary<long, byte[]> RelationKeys { get; private set; } = new Dictionary<long, byte[]>();

        /// <summary>The local ban store, for commands.</summary>
        internal LocalBanStore Store => _store;

        private LocalBanStore _store;
        private UnityEngine.GameObject _sampler;
        private BanEventHandlers _banHandlers;
        private AuthHandler _authHandler;
        private ReportLoop _loop;

        public override void Enable()
        {
            var dataDir = Path.Combine(PathManager.Configs.FullName, Server.Port.ToString(), "SXBR-data");
            _store = new LocalBanStore(dataDir);
            _store.Load();
            if (_store.LoadError != null) Logger.Error("[SXBR] " + _store.LoadError);
            ReloadRelationKeys();
            Instance = this;
            _sampler = MainThreadSampler.Create();

            _banHandlers = new BanEventHandlers(this, _store);
            _authHandler = new AuthHandler(this, _store);
            ServerEvents.BanIssued.Add(_banHandlers.OnBanIssued, LoadPriority.Medium);
            ServerEvents.BanUpdated.Add(_banHandlers.OnBanUpdated, LoadPriority.Medium);
            ServerEvents.BanRevoked.Add(_banHandlers.OnBanRevoked, LoadPriority.Medium);
            PlayerEvents.PreAuthenticating.Add(_authHandler.OnPreAuthenticating, LoadPriority.Medium);

            if (string.IsNullOrWhiteSpace(Config.ServerKey))
            {
                Logger.Warn("[SXBR] ServerKey is empty. Bans are recorded locally, but nothing is sent or received until you add a key from the dashboard.");
                return;
            }

            _loop = new ReportLoop(this, _store, new RelayClient(Config.ApiBaseUrl, Config.ServerKey));
            _loop.Start();
            Logger.Info("[SXBR] Started. Reporting to " + Config.ApiBaseUrl + " every " + Math.Max(30, Config.ReportIntervalSeconds) + "s.");
        }

        public override void Disable()
        {
            if (_banHandlers != null)
            {
                ServerEvents.BanIssued.Remove(_banHandlers.OnBanIssued);
                ServerEvents.BanUpdated.Remove(_banHandlers.OnBanUpdated);
                ServerEvents.BanRevoked.Remove(_banHandlers.OnBanRevoked);
            }
            if (_authHandler != null)
                PlayerEvents.PreAuthenticating.Remove(_authHandler.OnPreAuthenticating);

            _loop?.Dispose();
            _loop = null;

            if (_sampler != null) UnityEngine.Object.Destroy(_sampler);
            _sampler = null;
            Instance = null;
        }

        internal void ReloadRelationKeys()
        {
            var keys = new Dictionary<long, byte[]>();
            var json = _store?.ConfigJson;
            if (!string.IsNullOrEmpty(json))
            {
                try
                {
                    var cfg = JsonSerializer.Deserialize<ServerConfigJson>(json, LocalBanStore.Json);
                    foreach (var r in cfg?.Relations ?? new List<RelationKeyJson>())
                    {
                        if (string.IsNullOrEmpty(r.HashKey)) continue;
                        var key = Convert.FromBase64String(r.HashKey);
                        if (key.Length > 0) keys[r.Id] = key;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn("[SXBR] Could not read relation keys from dashboard settings: " + ex.Message);
                }
            }
            RelationKeys = keys;
        }

        internal void Debug(string message)
        {
            if (Config?.Debug == true) Logger.Info("[SXBR] " + message);
        }
    }
}
