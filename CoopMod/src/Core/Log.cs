using System;
using System.Collections.Generic;
using MelonLoader;

namespace SparkCoop.Core
{
    /// <summary>
    /// Logging for the whole mod. Everything goes through here so the MelonLoader log
    /// has one consistent prefix per area, and noisy call sites can rate-limit themselves.
    /// </summary>
    internal static class Log
    {
        private static MelonLogger.Instance _logger;
        private static readonly Dictionary<string, RateState> _rates = new Dictionary<string, RateState>();

        private struct RateState
        {
            public float NextAllowed;
            public int Suppressed;
        }


        public static void Init(MelonLogger.Instance logger) => _logger = logger;

        public static void Info(string area, string message) => _logger?.Msg($"[{area}] {message}");

        public static void Warn(string area, string message) => _logger?.Warning($"[{area}] {message}");

        public static void Error(string area, string message) => _logger?.Error($"[{area}] {message}");

        public static void Error(string area, string message, Exception e) =>
            _logger?.Error($"[{area}] {message}: {e.GetType().Name}: {e.Message}\n{e.StackTrace}");

        /// <summary>
        /// Warn at most once per <paramref name="intervalSeconds"/> for a given key.
        /// The next allowed message reports how many were swallowed in between.
        /// </summary>
        public static void WarnRateLimited(string key, string area, string message, float intervalSeconds = 5f)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            _rates.TryGetValue(key, out var state);
            if (now < state.NextAllowed)
            {
                state.Suppressed++;
                _rates[key] = state;
                return;
            }
            string suffix = state.Suppressed > 0 ? $" (+{state.Suppressed} similar)" : "";
            _rates[key] = new RateState { NextAllowed = now + intervalSeconds };
            Warn(area, message + suffix);
        }
    }
}
