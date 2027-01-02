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
        /// <summary>The level nobody needs any more, and whether it has been there.</summary>
        private static string _unwanted;
        private static bool _passed;

        public static bool Active => _op != null;
        /// <summary>A level nobody needs any more is on its way out. Unity can only finish it first, so it is hidden until what follows is there.</summary>
        public static bool Dropping
        {
            get
            {
                if (_passed && SceneManager.GetActiveScene().name != _unwanted) { _unwanted = null; _passed = false; }
                return _unwanted != null;
            }
        }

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
            _unwanted = _level;
            _op.allowSceneActivation = true;
            _op = null;
        }

        [HarmonyPatch(typeof(LevelManager), nameof(LevelManager.OnLevelFinishedLoading)), HarmonyPriority(Priority.First), RequiredPatch("level loading")]
        private static class NotNeeded
        {
            private static bool Prefix()
            {
                if (_unwanted == null || _passed || SceneManager.GetActiveScene().name != _unwanted) return true;
                Lobby.MoveToScene();
                _passed = true;
                return false;
            }
        }
    }
}
