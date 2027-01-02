using System;
using System.Collections.Generic;
using System.Linq;
using MelonLoader;
using SparkCoop.Core;
using SparkCoop.Net;
using UnityEngine;

[assembly: MelonInfo(typeof(CoopMod), "Spark in the Dark Co-op", CoopMod.Version, "SparkCoop")]
[assembly: MelonGame("Stellar Fish", "Spark in the Dark")]
// PatchLoader applies the hooks; without this MelonLoader would apply every one of them a second time.
[assembly: HarmonyDontPatchAll]

namespace SparkCoop.Core
{
    public sealed class CoopMod : MelonMod
    {
        public const string Version = "1.0.1";

        internal static Session Session { get; private set; }
        internal static readonly List<Module> Modules = new List<Module>();

        /// <summary>Identifies the installed game exactly: two different builds can't play together.</summary>
        internal static string GameBuild { get; private set; }

        /// <summary>The level is loaded and being played with others.</summary>
        internal static bool InWorld { get; private set; }

        public override void OnInitializeMelon()
        {
            Log.Init(LoggerInstance);
            Settings.Init();
            GameBuild = Application.version + "/" + typeof(MainChar).Assembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8);
            Session = new Session();
            Session.Started += () => Each(m => m.SessionStarted());
            Session.Ended += _ => { CloseWorld(); Each(m => m.SessionEnded()); };
            Session.Joined += p => Each(m => m.PlayerJoined(p));
            Session.Left += (p, _) => Each(m => m.PlayerLeft(p));

            foreach (var type in typeof(CoopMod).Assembly.GetTypes().Where(t => typeof(Module).IsAssignableFrom(t) && !t.IsAbstract).OrderBy(t => t.FullName, StringComparer.Ordinal))
                Modules.Add((Module)Activator.CreateInstance(type, true));
            Each(m => m.Init());
            PatchLoader.ApplyAll(HarmonyInstance);
            Log.Info("Mod", $"Version {Version}, game {GameBuild}.");
        }

        internal static T Get<T>() where T : Module => Modules.OfType<T>().First();

        internal static void OpenWorld()
        {
            if (InWorld) return;
            InWorld = true;
            Each(m => m.WorldReady());
            if (Session.IsGuest) Session.ReleaseWorldMessages();
        }

        internal static void CloseWorld()
        {
            if (!InWorld) return;
            InWorld = false;
            Each(m => m.WorldClosing());
        }

        internal static void GaveWorldTo(PlayerInfo player) => Each(m => m.PlayerGotWorld(player));

        public override void OnUpdate()
        {
            Session.Update();
            if (Session.State != SessionState.Offline) Each(m => m.Update());
            Get<SteamLobby>().Tick();
            Screens.LobbyWindow.Tick();
            Screens.Overlay.Tick();
        }

        private static float _nextBeat;
        private static int _beat;
        private static bool _onBeat;

        /// <summary>A beat falls twenty times a second. Movement is sent on it, so that everything that moves shares a packet.</summary>
        internal static bool OnBeat(int every = 1) => _onBeat && _beat % every == 0;

        public override void OnLateUpdate()
        {
            if (Session.State == SessionState.Offline) return;
            float now = Time.unscaledTime;
            _onBeat = now >= _nextBeat;
            if (_onBeat) { _beat++; _nextBeat = Mathf.Max(_nextBeat + 0.05f, now); }
            Each(m => m.LateUpdate());
            Session.Flush();
        }

        public override void OnApplicationQuit() => Session?.Leave(Session.IsHost ? "The host closed the game." : "closed the game");

        private static void Each(Action<Module> call)
        {
            foreach (var m in Modules)
                try { call(m); }
                catch (Exception e) { Log.WarnRateLimited("module-" + m.GetType().Name, m.GetType().Name, e.ToString(), 10f); }
        }
    }
}
