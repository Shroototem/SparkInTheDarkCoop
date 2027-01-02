using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Management;
using SparkCoop.Core;
using SparkCoop.Net;
using UnityEngine;

namespace SparkCoop.Flow
{
    /// <summary>
    /// Only the host saves. The host holds a record of every player and writes all of them into its own
    /// save file, next to the world. Guests send theirs whenever it changed, and write nothing themselves.
    /// </summary>
    internal sealed class Records : Module
    {
        private const string Field = "\"CoopPlayers\":\"";
        private const float LookEvery = 5f, SendEvery = 60f;

        /// <summary>Host: newest record of every player this world knows, by player key.</summary>
        public static readonly Dictionary<string, HeroRecord> Current = new Dictionary<string, HeroRecord>();

        private float _nextLook, _nextSend;
        private int _lastItems;

        public override void Init()
        {
            Session.Leaving += () => { if (Session.IsGuest && CoopMod.InWorld && MainChar.Instance) SendMine(); };
            Session.On(Msg.HeroRecord, OnRecord);
        }

        private void OnRecord(byte from, NetReader r)
        {
            var player = Session.Player(from);
            if (!Session.IsHost || player == null || player.Key == "") return;
            var record = HeroRecord.Read(r);
            record.Key = player.Key;
            record.PlayerName = player.Name;
            Current[player.Key] = record;
            CoopMod.Get<Lobby>().RecordArrived(player);
        }

        public override void WorldReady() { _lastItems = 0; _nextLook = 0f; }

        /// <summary>The newest place of everybody, before the records are saved or somebody is gone.</summary>
        private static void UpdatePlaces(IEnumerable<PlayerInfo> players)
        {
            foreach (var p in players)
                if (!p.IsLocal && Current.TryGetValue(p.Key, out var record) && Sync.Avatars.LastPosition(p.Id) is Vector3 at) record.StandAt(at);
        }

        public override void PlayerLeft(PlayerInfo player)
        {
            if (!Session.IsHost || !CoopMod.InWorld) return;
            Safe.Run("last place", () => UpdatePlaces(new[] { player }));
            if (Sync.Avatars.Of(player.Id) is Sync.Avatar a && a.Down && Current.TryGetValue(player.Key, out var record)) record.Fallen = a.Flags & (Sync.HeroFlags.Down | Sync.HeroFlags.Hidden);
        }

        /// <summary>
        /// A record is a few kilobytes, so it goes out when what they carry changed, once a minute for the rest,
        /// and at every rest, level change and goodbye.
        /// </summary>
        public override void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (!Session.IsGuest || !CoopMod.InWorld || now < _nextLook || !MainChar.Instance) return;
            // The first one goes out even if they lie on the floor: the host may have gone on while they were loading, and waits for it.
            if (MainChar.Instance.Character.IsDead && _lastItems != 0) return;
            _nextLook = now + LookEvery;
            int items = 17;
            foreach (var item in MainChar.Instance.Inventory.InventoryList) if (item) items = items * 31 + item.GetInstanceID();
            if (items != _lastItems || now > _nextSend) SendMine();
            _lastItems = items;
        }

        public void SendMine()
        {
            _nextSend = Time.realtimeSinceStartup + SendEvery;
            var w = Session.Begin(Msg.HeroRecord);
            HeroRecord.Capture().Write(w);
            Session.Send(w, Session.HostId);
        }

        // ---------------------------------------------------------------- in the host's save

        private static string Pack()
        {
            var w = new NetWriter(65536);
            w.VarUInt((uint)Current.Count);
            foreach (var record in Current.Values) record.Write(w);
            return Convert.ToBase64String(w.Buffer, 0, w.Length);
        }

        private static void Unpack(string packed, Dictionary<string, HeroRecord> into)
        {
            into.Clear();
            if (string.IsNullOrEmpty(packed)) return;
            var data = Convert.FromBase64String(packed);
            var r = new NetReader(data, 0, data.Length);
            for (uint n = r.VarUInt(); n > 0; n--) { var record = HeroRecord.Read(r); into[record.Key] = record; }
        }

        private static string FromJson(string json)
        {
            int at = json.LastIndexOf(Field, StringComparison.Ordinal);
            if (at < 0) return "";
            at += Field.Length;
            return json.Substring(at, json.IndexOf('"', at) - at);
        }

        public static Dictionary<string, HeroRecord> InSave(string path)
        {
            var records = new Dictionary<string, HeroRecord>();
            try { if (SaveGameSystem.TryReadSaveJson(path, out var json)) Unpack(FromJson(json), records); }
            catch (Exception e) { Log.Error("Records", "Could not read the players in " + path, e); }
            return records;
        }

        public static void Clear() => Current.Clear();

        /// <summary>Adds the records to the save's own document. The game ignores fields it does not know.</summary>
        [HarmonyPatch(typeof(SaveGameSystem), nameof(SaveGameSystem.EncryptSavePayload)), RequiredPatch("saving")]
        private static class AddToSave
        {
            private static void Prefix(ref string plainJson)
            {
                if (Current.Count == 0) return;
                if (CoopMod.Session.IsHost && CoopMod.InWorld) UpdatePlaces(CoopMod.Session.Players);
                int end = plainJson.LastIndexOf('}');
                plainJson = plainJson.Substring(0, end) + ",\n" + Field + Pack() + "\"\n}";
            }
        }

        /// <summary>The host's world is being read from a save: take its players along, also when playing alone.</summary>
        public static void TakeFromSave()
        {
            var before = new Dictionary<string, HeroRecord>(Current);
            Clear();
            Safe.Run("players in the save", () =>
            {
                if (!string.IsNullOrEmpty(SaveGameSystem.CurrentSaveFile) && SaveGameSystem.TryReadSaveJson(SaveGameSystem.CurrentSaveFile, out var json)) Unpack(FromJson(json), Current);
            });
            // Somebody who came after the last save keeps the hero they have.
            if (!CoopMod.Session.IsHost) return;
            foreach (var p in CoopMod.Session.Players)
                if (!Current.ContainsKey(p.Key) && before.TryGetValue(p.Key, out var record)) Current[p.Key] = record;
            if (Game.LoadSaveAfterDeath)
                foreach (var p in CoopMod.Session.Players)
                    if (!p.IsHost && Current.TryGetValue(p.Key, out var fallen)) Safe.Run("damage after death", fallen.DamageAfterDeath);
        }

        /// <summary>The game hands keys that lie nowhere to the hero. Keys other players carry are not lost.</summary>
        [HarmonyPatch(typeof(SaveGameSystem), nameof(SaveGameSystem.GetUncontainedLockKeyIds))]
        private static class KeysOfOthers
        {
            private static void Postfix(HashSet<string> __result) => __result.ExceptWith(Current.Values.SelectMany(r => r.Items).Select(i => i.Id));
        }

        /// <summary>Guests write nothing; see also <see cref="WorldTransfer"/>.</summary>
        [HarmonyPatch(typeof(SaveGameSystem), nameof(SaveGameSystem.SaveGame)), RequiredPatch("no saving for guests")]
        private static class NoSave
        {
            private static bool Prefix() => Sync.Rest.MaySave();
            private static void Postfix() { if (CoopMod.Session.IsHost && Sync.Downed.IsDown) Sync.Downed.Remember(); }
        }
    }
}
