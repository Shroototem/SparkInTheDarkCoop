using System.Collections.Generic;
using System.Linq;
using HandItems;
using Management;
using SparkCoop.Net;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SparkCoop.Flow
{
    /// <summary>An item as the game would save it: enough to make it again anywhere.</summary>
    internal struct ItemData
    {
        public string Id, Prefab, Save;

        public static ItemData Of(SaveableObject o) => new ItemData
        {
            Id = o.GetUniqueID(),
            Prefab = PrefabOf(o),
            Save = JsonUtility.ToJson(o.GetComponent<ISaveable>().GetSaveData()),
        };

        public static string PrefabOf(SaveableObject o) => string.IsNullOrEmpty(o.PrefabName) ? o.name : o.PrefabName;

        /// <summary>One step more damaged, by the game's own steps: whole, light, heavy. False when it can't get worse.</summary>
        public bool Worsen(out ItemData worse)
        {
            const string field = "\"Durability\":";
            worse = this;
            var wear = JsonUtility.FromJson<HandItem.ItemSaveData>(Save).Durability;
            int at = Save.IndexOf(field + "{", System.StringComparison.Ordinal);
            if (at < 0 || wear.InitialValue <= 0f || wear.CurrentValue <= wear.InitialValue * 0.25f) return false;
            wear.CurrentValue = wear.InitialValue * (wear.CurrentValue > wear.InitialValue * 0.75f ? 0.75f : 0.25f);
            worse.Save = Save.Substring(0, at) + field + JsonUtility.ToJson(wear) + Save.Substring(Save.IndexOf('}', at) + 1);
            return true;
        }

        public void Write(NetWriter w) { w.String(Id); w.String(Prefab); w.String(Save); }
        public static ItemData Read(NetReader r) => new ItemData { Id = r.String(), Prefab = r.String(), Save = r.String() };
    }

    /// <summary>
    /// Everything about one player's hero, in the game's own save format: stats, skills, buffs, notes,
    /// recipes, position (PlayerData), what they know (GeneralData) and each item they carry. Lives with
    /// the host, in memory and inside the host's save.
    /// </summary>
    internal sealed class HeroRecord
    {
        public string Key = "", PlayerName = "", Level = "";
        public string Player, General;
        public List<ItemData> Items = new List<ItemData>();

        private PlayerData _data;
        public PlayerData Data => _data ?? (_data = JsonUtility.FromJson<PlayerData>(Player));
        public string HeroName => Data.Name;

        /// <summary>The host sees where they stand; the record itself is only sent now and then.</summary>
        public void StandAt(Vector3 at) { Data.PlayerPosition = at; Player = JsonUtility.ToJson(Data); }

        /// <summary>They left while they were down, in an abyss if also hidden. What the others do meanwhile changes nothing about it.</summary>
        public Sync.HeroFlags Fallen;

        /// <summary>What the last death damaged, to tell the player. Not part of the save.</summary>
        public string[] Damaged = new string[0];

        /// <summary>
        /// Host: the game damages some things of a hero who comes back after death (MainChar.ApplyExplorerRessurectionPenalty).
        /// The same for a guest's, while only the record of them exists, so that it is part of the save the game makes then.
        /// </summary>
        public void DamageAfterDeath()
        {
            var damaged = new List<string>();
            var left = Enumerable.Range(0, Items.Count).Where(i => Data.InventoryItems.Contains(Items[i].Id) && Items[i].Worsen(out _)).ToList();
            for (int n = Game.Mode == GameMode.Story ? 0 : Game.Mode == GameMode.Nightmare ? 2 : 1; n > 0 && left.Count > 0; n--)
            {
                int i = left[Random.Range(0, left.Count)];
                left.Remove(i);
                if (Items[i].Worsen(out var worse)) Items[i] = worse;
                damaged.Add(worse.Id);
            }
            Damaged = damaged.ToArray();
        }

        /// <summary>The local hero as it is now.</summary>
        public static HeroRecord Capture()
        {
            var inventory = MainChar.Instance.Inventory;
            var record = new HeroRecord
            {
                Level = SceneManager.GetActiveScene().name,
                Player = JsonUtility.ToJson(SaveGameSystem.GetPlayerData()),
                General = JsonUtility.ToJson(SaveGameSystem.GetGeneralData()),
            };
            foreach (var item in inventory.InventoryList.Concat(inventory.Notes).Concat(inventory.Recipes).Concat(LoadedBolts(inventory)))
                if (Sync.Items.IdOf(item) != null && item.GetComponent<ISaveable>() != null) record.Items.Add(ItemData.Of(item.GetComponent<SaveableObject>()));
            return record;
        }

        /// <summary>A bolt lying in a crossbow is in nobody's inventory.</summary>
        private static IEnumerable<HandItem> LoadedBolts(Inventory inventory) =>
            inventory.InventoryList.OfType<Weapon>().SelectMany(w => w.GetComponentsInChildren<HandItem>(true).Where(i => i != w));

        public void Write(NetWriter w)
        {
            var inner = new NetWriter(16384);
            inner.String(Key); inner.String(PlayerName); inner.String(Level); inner.String(Player); inner.String(General);
            inner.VarUInt((uint)Items.Count);
            foreach (var item in Items) item.Write(inner);
            inner.Byte((byte)Fallen);
            w.Packed(inner.Buffer, inner.Length);
        }

        public static HeroRecord Read(NetReader r)
        {
            var data = r.Packed();
            r = new NetReader(data, 0, data.Length);
            var record = new HeroRecord { Key = r.String() ?? "", PlayerName = r.String(), Level = r.String(), Player = r.String(), General = r.String() };
            for (uint n = r.VarUInt(); n > 0; n--) record.Items.Add(ItemData.Read(r));
            // Older saves end here.
            if (r.Remaining > 0) record.Fallen = (Sync.HeroFlags)r.Byte();
            if (record.Data == null) throw new NetReadException("no hero in the record");
            return record;
        }
    }
}
