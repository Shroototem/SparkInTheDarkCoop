using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HandItems;
using HarmonyLib;
using Management;
using MelonLoader;
using SparkCoop.Core;
using SparkCoop.Net;
using SparkCoop.Sync;
using UI;
using UI.Screens;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace SparkCoop.Flow
{
    /// <summary>
    /// The host's world as one message, in the format of the game's saves. A guest loads it like a saved
    /// game, with their own hero in it. Everything that happens after the snapshot reaches them as messages.
    /// </summary>
    internal sealed class WorldTransfer : Core.Module
    {
        private sealed class Snapshot
        {
            public GameData World;
            public string[] Gone;
            public HeroRecord Record;
            public string Hero, Look;
            public CharacterClass Class;
            public Vector3 HostAt;
            public bool AfterDeath;
            public string[] Damaged = new string[0];
        }

        private static Snapshot _snapshot;

        public override void Init() => Session.On(Msg.WorldSnapshot, OnSnapshot);
        public override void SessionEnded() { _snapshot = null; _packed = null; _packedIn = -1; }
        /// <summary>Guest: a world is on its way in.</summary>
        public static bool Loading => _snapshot != null;
        private static float _started;

        // ---------------------------------------------------------------- host

        /// <summary>The game goes on placing keys and deciding gates for a moment after a level was made.</summary>
        public static bool Settled => Time.timeSinceLevelLoad > 2.5f && (Time.timeSinceLevelLoad > 12f || !Object.FindObjectOfType<ContainerFinder>());

        /// <summary>The world in this frame, packed, and how many objects it has. At the start of a level everybody gets the same one.</summary>
        private static NetWriter _packed;
        private static int _packedIn = -1, _objects;

        private static void Pack()
        {
            var world = new GameData { LevelData = SaveGameSystem.GetLevelData(), GeneralData = SaveGameSystem.GetGeneralData(), PlayerData = new PlayerData() };
            var carried = new HashSet<string>(MainChar.Instance.Inventory.GetComponentsInChildren<SaveableObject>(true).Concat(MainChar.Instance.GetComponentsInChildren<SaveableObject>(true))
                // While resting, the host's things lie at the campfire.
                .Concat(MainChar.Instance.Inventory.InventoryList.Where(i => i).Select(i => i.GetComponent<SaveableObject>()).Where(o => o)).Select(o => o.GetUniqueID()));
            world.StaticObjectStates = new SerializableDictionary { Keys = new List<string>(), Values = new List<string>() };
            world.DynamicObjects = new List<DynamicObjectData>();
            var gone = new List<string>();
            foreach (var entry in SaveGameManager.Instance.RegisteredObjects)
            {
                var o = entry.Value;
                if (!o) { gone.Add(entry.Key); continue; }
                string json;
                try
                {
                    var data = o.GetComponent<ISaveable>()?.GetSaveData();
                    if (data == null) continue;
                    json = JsonUtility.ToJson(data);
                }
                catch (Exception e) { Log.WarnRateLimited("snapshot", "World", $"{o.name} left out: {e.Message}"); continue; }
                if (carried.Contains(entry.Key)) json = json.Replace("\"IsActive\":true", "\"IsActive\":false").Replace("\"IsEquipped\":true", "\"IsEquipped\":false");
                if (o.IsDynamicObject) world.DynamicObjects.Add(new DynamicObjectData { Position = o.transform.position, ObjectID = entry.Key, PrefabName = o.PrefabName, SaveData = json });
                else { world.StaticObjectStates.Keys.Add(entry.Key); world.StaticObjectStates.Values.Add(json); }
            }

            _packed = new NetWriter(262144);
            _packed.PackedText(JsonUtility.ToJson(world));
            _packed.VarUInt((uint)gone.Count);
            foreach (string id in gone) _packed.String(id);
            _packedIn = Time.frameCount;
            _objects = world.StaticObjectStates.Keys.Count + world.DynamicObjects.Count;
        }

        public static void SendTo(PlayerInfo player, Seat seat, bool afterDeath)
        {
            if (_packedIn != Time.frameCount) Pack();
            Records.Current.TryGetValue(player.Key, out var record);
            if (record != null) Items.RemoveWhatIsNotTheirs(record, player);

            var w = Session.Begin(Msg.WorldSnapshot);
            w.Append(_packed);
            w.Bool(record != null);
            if (record != null) record.Write(w);
            else { w.String(seat.Hero); w.Byte((byte)seat.Class); w.String(seat.Look); }
            // The campfire between two levels is in a closed room. The way on starts where the host stood before.
            var rest = UserInterface.Instance.SleepingScreen;
            w.Vec3(rest.gameObject.activeSelf ? rest.OriginalPlayerPosition : TransitionWay.Instance && TransitionWay.Instance.Camera.enabled ? LevelManager.Instance.StartLevelPoint.position : Downed.InAbyss ? Downed.SafeSpot : MainChar.Instance.transform.position);
            w.Bool(afterDeath);
            if (afterDeath)
            {
                var damaged = record != null ? record.Damaged : new string[0];
                w.VarUInt((uint)damaged.Length);
                foreach (string id in damaged) w.String(id);
            }
            Log.Info("World", $"Sending the world to {player.Name}: {_objects} objects, {w.Length / 1024} KB.");
            Session.Send(w, player.Id);
            player.HasWorld = true;
            CoopMod.GaveWorldTo(player);
        }

        // ---------------------------------------------------------------- guest

        private void OnSnapshot(byte from, NetReader r)
        {
            if (!Session.IsGuest || from != Session.HostId) return;
            var s = new Snapshot { World = JsonUtility.FromJson<GameData>(r.PackedText()), Gone = new string[r.VarUInt()] };
            for (int i = 0; i < s.Gone.Length; i++) s.Gone[i] = r.String();
            if (r.Bool()) s.Record = HeroRecord.Read(r);
            else { s.Hero = r.String(); s.Class = (CharacterClass)r.Byte(); s.Look = r.String(); }
            s.HostAt = r.Vec3();
            s.AfterDeath = r.Bool();
            if (s.AfterDeath) s.Damaged = new string[r.VarUInt()];
            for (int i = 0; i < s.Damaged.Length; i++) s.Damaged[i] = r.String();
            _snapshot = s;
            _started = Time.realtimeSinceStartup;

            Lobby.Curtain = "Loading...";
            Session.HoldWorldMessages();
            CoopMod.CloseWorld();
            if (CharacterSelection.Instance) { Object.Destroy(CharacterSelection.Instance.gameObject); CharacterSelection.Instance = null; }
            if (MainChar.Instance)
            {
                Lobby.MoveToScene();
                SaveGameManager.Instance.RegisteredObjects.Clear();
            }
            Game.LoadingType = LoadingType.LoadFromSave;
            Game.LoadSaveAfterDeath = false;
            Game.GameCompleted = false;
            Game.IsDebugMode = false;
            SaveGameSystem.CurrentSaveFile = string.Empty;
            LevelPreload.Go(s.World.LevelData.LevelName);
        }

        /// <summary>Runs in place of the game's own loading, right after the level scene is there.</summary>
        private static void Load(Snapshot s)
        {
            var world = s.World;
            SaveGameSystem.IsLoaded = false;
            SaveGameManager.Instance.CollectAllSavableObjects();
            SaveGameSystem.GetUncontainedLockKeyIds(world, out var contained);
            var worn = SaveGameSystem.GetSavedWornArmorIds(world);

            var mine = s.Record != null ? JsonUtility.FromJson<GeneralData>(s.Record.General) : JsonUtility.FromJson<GeneralData>(JsonUtility.ToJson(SaveGameSystem.GetGeneralData()));
            var general = world.GeneralData;
            mine.GameMode = general.GameMode;
            mine.GamePath = general.GamePath;
            mine.CalendarEvent = general.CalendarEvent;
            mine.SecondsInGame = general.SecondsInGame;
            mine.RealSecondsInGame = general.RealSecondsInGame;
            if (s.Record == null) { mine.KnownBottleEffects = new List<string>(); mine.KnownLocks = new SerializableDictionary { Keys = new List<string>(), Values = new List<string>() }; }
            SaveGameSystem.ApplyGeneralData(mine);
            SaveGameSystem.ApplyLevelData(world.LevelData);

            var items = new List<HandItem>();
            if (s.Record != null)
            {
                var data = s.Record.Data;
                bool sameLevel = s.Record.Level == world.LevelData.LevelName && NavMesh.SamplePosition(data.PlayerPosition, out _, 1.5f, NavMesh.AllAreas);
                // The campfire between two levels is in a closed room; whoever left or was saved there starts beside the host.
                var between = LevelManager.Instance.InitialSleepingPlace;
                bool closedIn = between && Vector3.Distance(data.PlayerPosition, between.transform.position) < 10f;
                if (!sameLevel || closedIn) data.PlayerPosition = NextTo(s.HostAt);
                SaveGameSystem.ApplyPlayerData(data);
            }
            else items = NewHero(s);

            var states = world.StaticObjectStates;
            for (int i = 0; i < states.Keys.Count; i++) Try(states.Keys[i], () => SaveGameSystem.LoadObjectFromSaveData(states.Keys[i], states.Values[i]));
            foreach (var d in world.DynamicObjects)
                Try(d.PrefabName, () =>
                {
                    var o = SaveGameManager.Instance.CreateSaveableObject(d.PrefabName, d.Position, null, !worn.Contains(d.ObjectID) && !contained.Contains(d.ObjectID));
                    if (!o) return;
                    var saveable = o.GetComponent<SaveableObject>();
                    saveable.SetUniqueID(d.ObjectID);
                    SaveGameManager.Instance.RegisterSaveableObject(saveable);
                    SaveGameSystem.LoadObjectFromSaveData(d.ObjectID, d.SaveData, saveable);
                });
            foreach (string id in s.Gone)
            {
                var o = SaveGameManager.Instance.GetSaveableObject(id);
                if (o) o.gameObject.SetActive(false);
            }
            SaveGameSystem.IsLoaded = true;
            LevelManager.Instance.StartCoroutine(Finish(s, items));
        }

        private static void Try(string name, Action load)
        {
            try { load(); }
            catch (Exception e) { Log.Warn("World", $"{name} could not be loaded: {e.Message}"); }
        }

        /// <summary>What the game does for a hero who was just made on the hero screen.</summary>
        private static List<HandItem> NewHero(Snapshot s)
        {
            Game.CharPreset = SaveGameManager.Instance.GetCharacterPreset(s.Class);
            Game.Appearance = CharacterAppearance.Restore(JsonUtility.FromJson<CharacterAppearance>(s.Look), Game.CharPreset);
            Game.CharName = s.Hero;
            Necropolis.Instance.CurrentHero = new BestHero();
            Bestiary.Instance.ResetCurrentKills();
            LevelManager.InitCharacter(Game.CharPreset);
            var hero = MainChar.Instance;
            hero.IsInitialized = true;
            hero.Character.LightLevel = 10f;
            hero.IsShadowMaster = true;
            hero.ShadowMasterLampId = string.Empty;
            var preset = Game.CharPreset;
            return new[] { preset.ArmorPrefab ? preset.ArmorPrefab.gameObject : null, preset.WeaponPrefab ? preset.WeaponPrefab.gameObject : null, preset.SecondaryItem ? preset.SecondaryItem.gameObject : null }
                .Concat(preset.InitialItems).Where(p => p)
                .Select(p => SaveGameManager.Instance.CreateNewSaveableObject(p.name, null, null, hero.Inventory.transform).GetComponent<HandItem>()).ToList();
        }

        private static IEnumerator Finish(Snapshot s, List<HandItem> newItems)
        {
            yield return null;
            // The level puts the hero back to where it was built during the first frame.
            if (s.Record == null) MainChar.Instance.transform.position = NextTo(s.HostAt);
            var inventory = MainChar.Instance.Inventory;
            foreach (var item in newItems) Try(item.name, () => inventory.AddItem(item, isSilent: true));
            if (s.Record != null) GiveItems(s.Record);
            else Necropolis.Instance.CurrentHero.InitArmorWearingAccounting(MainChar.Instance.GetArmor() ? MainChar.Instance.GetArmor().SkillType : SkillType.None);
            Try("recipes", SaveGameSystem.SanitizeLoadedRecipes);
            Try("creatures", Generator.BoostCreaturesConstitutionByTier);
            if (s.Record != null && s.Record.Level != s.World.LevelData.LevelName) Try("old items", () => inventory.DestroyNeedlessItems());
            if (s.Damaged.Length > 0) Try("damage", () => TellDamage(s.Damaged));
            // Containers, armour and equipment settle over the first frames.
            for (int i = 0; i < 10; i++) yield return null;
            // The host went on to another level in the meantime; that one is on its way.
            if (_snapshot != s) yield break;
            _snapshot = null;
            if (!CoopMod.Session.IsGuest) yield break;
            Game.IsPlayerControlLocked = false;
            Lobby.Curtain = null;
            bool otherLevel = s.Record != null && s.Record.Level != s.World.LevelData.LevelName;
            // Back at the last save after everybody has fallen, all stand. On another level they lie beside the host, not in an abyss.
            var fallen = s.Record == null || s.AfterDeath ? HeroFlags.None : otherLevel ? s.Record.Fallen & HeroFlags.Down : s.Record.Fallen;
            Downed.StillFallen = fallen;
            CoopMod.OpenWorld();
            // Between two levels the game lets a hero rest; the host does the same right now.
            var fire = LevelManager.Instance.InitialSleepingPlace;
            if (fire && otherLevel && !s.AfterDeath && fallen == HeroFlags.None) Try("rest", () => UserInterface.Instance.SleepingScreen.Show(fire, initialRestOnLevel: true));
            Log.Info("World", $"In the world {Time.realtimeSinceStartup - _started:F1} s after it arrived.");
        }

        /// <summary>The game's own words for what a death damaged.</summary>
        private static void TellDamage(string[] ids)
        {
            var ui = UserInterface.Instance;
            var names = ids.Select(Items.Find).Where(o => o).Select(o => LocalizationManager.Instance.GetText(o.GetComponent<HandItem>().ItemName)).ToArray();
            if (names.Length > 0) ui.BottomNotificationPanel.Show(UIHelper.GetColoredText(LocalizationManager.Instance.GetText("damaged_items"), ui.NegativeColor) + " " + string.Join(", ", names), ui.DarkColor);
        }

        private static void GiveItems(HeroRecord record)
        {
            var inventory = MainChar.Instance.Inventory;
            var found = new Dictionary<string, SaveableObject>();
            foreach (var item in record.Items) Try(item.Prefab, () => found[item.Id] = Items.FindOrMake(item));
            foreach (var item in record.Items) Try(item.Prefab, () => found[item.Id].GetComponent<ISaveable>().LoadSaveData(item.Save));
            foreach (string id in record.Data.InventoryItems)
                if (found.TryGetValue(id, out var o) && o)
                    Try(o.name, () => { var item = o.GetComponent<HandItem>(); inventory.AddItem(item, isSilent: true, item.IsEquipped, loadedFromSave: true); });
            foreach (string id in record.Data.Recipes)
                if (found.TryGetValue(id, out var o) && o) Try(o.name, () => inventory.AddRecipe(o.GetComponent<Recipe>(), loadFromSave: true));
        }

        /// <summary>A free spot to stand beside somebody.</summary>
        public static Vector3 NextTo(Vector3 at)
        {
            int first = Session.LocalId * 3;
            for (int i = 0; i < 8; i++)
            {
                var offset = Quaternion.Euler(0f, (first + i) * 45f, 0f) * Vector3.forward * 1.3f;
                if (NavMesh.SamplePosition(at + offset, out var hit, 0.6f, NavMesh.AllAreas) && !NavMesh.Raycast(at, hit.position, out _, NavMesh.AllAreas)) return hit.position;
            }
            return at;
        }

        [HarmonyPatch(typeof(SaveGameSystem), nameof(SaveGameSystem.LoadGame)), RequiredPatch("loading")]
        private static class LoadWorld
        {
            private static bool Prefix()
            {
                if (_snapshot == null) { Records.TakeFromSave(); return true; }
                // An older level that was still being read comes first; the right one follows.
                if (SceneManager.GetActiveScene().name != _snapshot.World.LevelData.LevelName) return false;
                try { Load(_snapshot); }
                catch (Exception e)
                {
                    Log.Error("World", "Could not load the host's world", e);
                    MelonCoroutines.Start(GiveUp());
                }
                return false;
            }

            private static IEnumerator GiveUp()
            {
                yield return null;
                CoopMod.Session.Leave("The host's world could not be loaded. See MelonLoader/Latest.log.");
            }
        }

        /// <summary>What belongs to the world or to saves happens in the host's game only.</summary>
        [HarmonyPatch, RequiredPatch("leaving the world to the host")]
        private static class OnlyTheHost
        {
            private static IEnumerable<MethodBase> TargetMethods() => new[]
            {
                AccessTools.Method(typeof(SaveGameSystem), nameof(SaveGameSystem.DeleteSaveFile), new[] { typeof(string) }),
                AccessTools.Method(typeof(Necropolis), nameof(Necropolis.SaveToFile)),
                AccessTools.Method(typeof(Bestiary), nameof(Bestiary.SaveToFile)),
                AccessTools.Method(typeof(AchievementsManager), nameof(AchievementsManager.SaveToFile)),
                // The creatures are armed already, and a closed bridge loses a random plank on every load.
                AccessTools.Method(typeof(Generator), nameof(Generator.GenerateCruelWeapons)),
                AccessTools.Method(typeof(MechanicBridge), nameof(MechanicBridge.DestroyRandomPart)),
                // What a rest does to creatures and bodies.
                AccessTools.Method(typeof(CreatureHelper), nameof(CreatureHelper.ResetCreaturesDebuffs)),
                AccessTools.Method(typeof(SleepingScreen), nameof(SleepingScreen.DestroyDeadCreatures)),
            };

            private static bool Prefix() => !CoopMod.Session.IsGuest;
        }
    }
}
