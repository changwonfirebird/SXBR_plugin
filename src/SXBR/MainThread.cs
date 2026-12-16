using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using LabApi.Features.Wrappers;
using SXBR.Relay;
using UnityEngine;

namespace SXBR
{
    /// <summary>
    /// Runs game work on the Unity main thread for the background report loop, and samples server stats every few seconds
    /// so the loop never touches game state itself.
    /// </summary>
    internal sealed class MainThread : MonoBehaviour
    {
        private const float StatsIntervalSeconds = 5f;
        private const long FrameBudgetMs = 4;

        private static readonly ConcurrentQueue<Action> Queue = new ConcurrentQueue<Action>();
        private static volatile ReportStats _stats;
        private static volatile bool _alive;
        private float _nextStats;

        /// <summary>Latest stats snapshot, or null before the first sample.</summary>
        public static ReportStats Stats => _stats;

        public static GameObject Create()
        {
            var go = new GameObject("SXBR.MainThread");
            DontDestroyOnLoad(go);
            go.AddComponent<MainThread>();
            _alive = true;
            return go;
        }

        /// <summary>Runs <paramref name="work"/> on the main thread and returns its result to the caller's thread.</summary>
        public static Task<T> Run<T>(Func<T> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_alive)
            {
                tcs.SetException(new InvalidOperationException("SXBR main-thread runner is not active."));
                return tcs.Task;
            }
            Queue.Enqueue(() =>
            {
                try { tcs.SetResult(work()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            return tcs.Task;
        }

        private void Update()
        {
            // Bounded per frame by time, so a burst never stalls the game: at least one item runs (it may be slow on a long ban list),
            // more only while the budget lasts. The rest waits for the next frame.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < FrameBudgetMs && Queue.TryDequeue(out var action))
                action();

            if (Time.unscaledTime < _nextStats) return;
            _nextStats = Time.unscaledTime + StatsIntervalSeconds;
            try
            {
                _stats = new ReportStats
                {
                    PlayerCount = Server.PlayerCount,
                    MaxPlayers = Server.MaxPlayers,
                    Tps = Math.Round(Server.Tps, 1),
                };
            }
            catch
            {
                // Keep the previous snapshot; stats are best effort.
            }
        }

        /// <summary>The game is quitting (LocalAdmin exit): Disable() does not run on that path, so write the pending data file here.</summary>
        private void OnApplicationQuit()
        {
            try { SxbrPlugin.Instance?.Store?.Close(); }
            catch { /* shutting down; nothing more to do */ }
        }

        private void OnDestroy()
        {
            _alive = false;
            _stats = null;
            while (Queue.TryDequeue(out var action))
                action(); // completes waiting tasks instead of leaving them hanging
        }
    }
}
