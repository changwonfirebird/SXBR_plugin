using System;
using System.IO;
using System.Threading;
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
        public const string PluginVersion = "0.9.3";

        /// <summary>
        /// Plugin API protocol version. Must equal the central server's X-SXBR-Protocol value exactly, or the plugin stops.
        /// Raised only when the plugin API changes incompatibly (not on every release).
        /// </summary>
        public const int Protocol = 3;

        /// <summary>Why the plugin stopped (protocol mismatch), or null while it runs.</summary>
        internal string Halted => Volatile.Read(ref _halted);

        private string _halted;

        /// <summary>The enabled plugin, for commands. Null while disabled.</summary>
        public static SxbrPlugin Instance { get; private set; }

        public override string Name => "SXBR";
        public override string Description => "Relays bans between SCP:SL server groups that agreed to share them.";
        public override string Author => "changwonfirebird";
        public override Version Version => new Version(PluginVersion);
        public override Version RequiredApiVersion => new Version(2, 0, 0);
        public override LoadPriority Priority => LoadPriority.Medium;

        /// <summary>The local ban store, for commands.</summary>
        internal LocalBanStore Store { get; private set; }

        /// <summary>Scope for new bans: the group's setting from the dashboard, or the config's DefaultScope before it arrived.</summary>
        internal BanScope EffectiveDefaultScope => Store?.DefaultScope ?? Config.DefaultScope;

        private volatile BanEventHandlers _banHandlers;
        private ReportLoop _loop;
        private int _port;
        private UnityEngine.GameObject _mainThread;

        public override void Enable()
        {
            _port = Server.Port;
            Volatile.Write(ref _halted, null);
            Store = new LocalBanStore(Path.Combine(PathManager.Configs.FullName, _port.ToString(), "SXBR-data"));
            Store.Load();
            if (Store.LoadError != null) Logger.Warn("[SXBR] " + Store.LoadError);

            Instance = this;
            _mainThread = MainThread.Create();
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit; // second chance to write the data file when the process ends

            if (string.IsNullOrWhiteSpace(Config.ServerKey))
            {
                Activate();
                Logger.Warn("[SXBR] ServerKey is empty. Bans are recorded locally, but nothing is sent or received until you add a key from the dashboard.");
                return;
            }

            // Nothing runs (no import, no ban collection, no report) until the central server confirms the same protocol version.
            _loop = new ReportLoop(this, Store, new RelayClient(Config.ApiBaseUrl, Config.ServerKey), _port);
            _loop.Start();
            Logger.Info("[SXBR] Checking the protocol version with " + Config.ApiBaseUrl + " (plugin protocol " + Protocol + ") before starting.");
        }

        public override void Disable()
        {
            Deactivate();

            _loop?.Dispose();
            _loop = null;

            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            Store?.Close(); // write what is still pending

            if (_mainThread != null) UnityEngine.Object.Destroy(_mainThread);
            _mainThread = null;
            Instance = null;
        }

        private void OnProcessExit(object sender, EventArgs e)
        {
            try { Store?.Close(); }
            catch { /* process is ending */ }
        }

        /// <summary>Ban handlers for the report loop. Null until <see cref="Activate"/> ran.</summary>
        internal BanEventHandlers BanHandlers => _banHandlers;

        /// <summary>
        /// Starts local work: picks up the game's existing bans and starts collecting ban events. Main thread.
        /// With a server key this runs only after the protocol check passed.
        /// </summary>
        internal void Activate()
        {
            if (_banHandlers != null || Halted != null) return;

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

            _banHandlers = new BanEventHandlers(this, Store);
            ServerEvents.BanUpdating.Add(_banHandlers.OnBanUpdating, LoadPriority.Medium);
            ServerEvents.BanIssued.Add(_banHandlers.OnBanIssued, LoadPriority.Medium);
            ServerEvents.BanUpdated.Add(_banHandlers.OnBanUpdated, LoadPriority.Medium);
            ServerEvents.BanRevoked.Add(_banHandlers.OnBanRevoked, LoadPriority.Medium);
        }

        /// <summary>
        /// Stops everything because the central server speaks another protocol version: no report, no receiving, no applying,
        /// no ban collection. Stays stopped until the plugin is replaced and the server restarted. Any thread.
        /// </summary>
        internal void Halt(string reason)
        {
            if (Interlocked.CompareExchange(ref _halted, reason, null) != null) return;
            Logger.Error("[SXBR] STOPPED: " + reason + " SXBR does nothing until you install a plugin build that matches the central server"
                         + " and restart the server. Check the SXBR releases for the matching version.");
            _loop?.Stop();
            MainThread.Run(() => { Deactivate(); return true; });
        }

        private void Deactivate()
        {
            if (_banHandlers == null) return;
            ServerEvents.BanUpdating.Remove(_banHandlers.OnBanUpdating);
            ServerEvents.BanIssued.Remove(_banHandlers.OnBanIssued);
            ServerEvents.BanUpdated.Remove(_banHandlers.OnBanUpdated);
            ServerEvents.BanRevoked.Remove(_banHandlers.OnBanRevoked);
            _banHandlers = null;
        }

        internal void Debug(string message)
        {
            if (Config?.Debug == true) Logger.Info("[SXBR] " + message);
        }
    }
}
