using System;
using LabApi.Features.Wrappers;
using UnityEngine;

namespace SXBR.Relay
{
    /// <summary>
    /// Reads server stats on the Unity main thread every few seconds, so the background report loop
    /// only reads a finished snapshot and never touches game state itself.
    /// </summary>
    internal sealed class MainThreadSampler : MonoBehaviour
    {
        private const float IntervalSeconds = 5f;

        private static volatile ReportStats _latest;
        private float _next;

        /// <summary>Latest snapshot, or null before the first sample.</summary>
        public static ReportStats Latest => _latest;

        public static GameObject Create()
        {
            var go = new GameObject("SXBR.MainThreadSampler");
            DontDestroyOnLoad(go);
            go.AddComponent<MainThreadSampler>();
            return go;
        }

        private void Update()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + IntervalSeconds;
            try
            {
                _latest = new ReportStats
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

        private void OnDestroy() => _latest = null;
    }
}
