using System;
using System.IO;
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
    /// Keeps ban metadata locally, lets the dashboard propagate chosen PUBLIC bans to partner groups,
    /// and writes bans received from them to the game's own ban list. Player join/leave is not collected.
    /// </summary>
    public sealed class SxbrPlugin : Plugin<SxbrConfig>
    {
        public const string PluginVersion = "0.4.0";

        /// <summary>The enabled plugin, for commands. Null while disabled.</summary>
        public static SxbrPlugin Instance { get; private set; }

        public override string Name => "SXBR";
        public override string Description => "Relays bans between SCP:SL server groups that agreed to share them.";
        public override string Author => "changwonfirebird";
        public override Version Version => new Version(PluginVersion);
        public override Version RequiredApiVersion => new Version(1, 2, 0);
        public override LoadPriority Priority => LoadPriority.Medium;

        /// <summary>The local ban store, for commands.</summary>
        internal LocalBanStore Store { get; private set; }

        /// <summary>Scope for new bans: the group's setting from the dashboard, or the config's DefaultScope before it arrived.</summary>
        internal BanScope EffectiveDefaultScope => Store?.DefaultScope ?? Config.DefaultScope;

        private BanEventHandlers _banHandlers;
        private ReportLoop _loop;
        private UnityEngine.GameObject _mainThread;

        public override void Enable()
        {
            var port = Server.Port;
            Store = new LocalBanStore(Path.Combine(PathManager.Configs.FullName, port.ToString(), "SXBR-data"));
            Store.Load();
            if (Store.LoadError != null) Logger.Warn("[SXBR] " + Store.LoadError);

            // Bans that existed before the plugin (or while it was off) are picked up from the game's ban files.
            try
            {
                var added = Store.Import(GameBans.ReadAll(EffectiveDefaultScope));
                if (added > 0) Logger.Info("[SXBR] Imported " + added + " ban(s) from the game's ban list as " + EffectiveDefaultScope + ".");
            }
            catch (Exception ex)
            {
                Logger.Warn("[SXBR] Could not read the game's ban list: " + ex.Message);
            }

            Instance = this;
            _mainThread = MainThread.Create();

            _banHandlers = new BanEventHandlers(this, Store);
            ServerEvents.BanIssued.Add(_banHandlers.OnBanIssued, LoadPriority.Medium);
            ServerEvents.BanUpdated.Add(_banHandlers.OnBanUpdated, LoadPriority.Medium);
            ServerEvents.BanRevoked.Add(_banHandlers.OnBanRevoked, LoadPriority.Medium);

            if (string.IsNullOrWhiteSpace(Config.ServerKey))
            {
                Logger.Warn("[SXBR] ServerKey is empty. Bans are recorded locally, but nothing is sent or received until you add a key from the dashboard.");
                return;
            }

            _loop = new ReportLoop(this, Store, _banHandlers, new RelayClient(Config.ApiBaseUrl, Config.ServerKey), port);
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

            _loop?.Dispose();
            _loop = null;

            if (_mainThread != null) UnityEngine.Object.Destroy(_mainThread);
            _mainThread = null;
            Instance = null;
        }

        internal void Debug(string message)
        {
            if (Config?.Debug == true) Logger.Info("[SXBR] " + message);
        }
    }
}
