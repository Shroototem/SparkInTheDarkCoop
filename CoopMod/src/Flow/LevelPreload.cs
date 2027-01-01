using HarmonyLib;
using Management;
using SparkCoop.Core;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SparkCoop.Flow
{
    /// <summary>
    /// Reads the next level in the background, while heroes are still being chosen or while the host's own
    /// game is loading. It stays invisible until it is needed; most of the loading time is over by then.
    /// </summary>
    internal static class LevelPreload
    {
        private static AsyncOperation _op;
        private static string _level;

        public static bool Active => _op != null;
        /// <summary>A level nobody needs any more is on its way out. Unity can only finish it first, so it is hidden.</summary>
        public static bool Dropping { get; private set; }

        public static void Start(string level)
        {
            if (_op != null || Dropping || string.IsNullOrEmpty(level)) return;
            _level = level;
            _op = SceneManager.LoadSceneAsync(level);
            _op.allowSceneActivation = false;
        }

        /// <summary>Shows the level, as soon as it is read.</summary>
        public static void Go(string level)
        {
            if (_op != null && _level == level) { _op.allowSceneActivation = true; _op = null; return; }
            Drop();
            SceneManager.LoadSceneAsync(level);
        }

        /// <summary>To be followed by the loading of something else.</summary>
        public static void Drop()
        {
            if (_op == null) return;
            Dropping = true;
            _op.allowSceneActivation = true;
            _op = null;
        }

        [HarmonyPatch(typeof(LevelManager), nameof(LevelManager.OnLevelFinishedLoading)), HarmonyPriority(Priority.First), RequiredPatch("level loading")]
        private static class NotNeeded
        {
            private static bool Prefix()
            {
                if (!Dropping) return true;
                Lobby.MoveToScene();
                Dropping = false;
                return false;
            }
        }
    }
}
