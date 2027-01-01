using System;
using MelonLoader;

namespace SparkCoop.Core
{
    /// <summary>Mod settings, stored by MelonLoader in UserData/MelonPreferences.cfg. Nothing about a world or a hero is kept here.</summary>
    internal static class Settings
    {
        private static MelonPreferences_Category _cat;

        public static MelonPreferences_Entry<string> PlayerName;
        public static MelonPreferences_Entry<string> PlayerKey;
        public static MelonPreferences_Entry<int> Port;
        public static MelonPreferences_Entry<string> LastAddress;

        public static void Init()
        {
            _cat = MelonPreferences.CreateCategory("SparkInTheDarkCoop", "Spark in the Dark Co-op");
            PlayerName = _cat.CreateEntry("PlayerName", "", "Name shown to the other players");
            PlayerKey = _cat.CreateEntry("PlayerKey", "", "Random id by which a host recognises you and gives you your hero back");
            Port = _cat.CreateEntry("Port", 7777, "TCP port used for hosting");
            LastAddress = _cat.CreateEntry("LastAddress", "", "Last address joined");
            if (string.IsNullOrEmpty(PlayerKey.Value))
            {
                PlayerKey.Value = Guid.NewGuid().ToString("N");
                Save();
            }
        }

        public static string LocalName()
        {
            string name = PlayerName.Value?.Trim();
            if (string.IsNullOrEmpty(name) && Net.SteamTransport.Available) name = Steamworks.SteamFriends.GetPersonaName();
            if (string.IsNullOrEmpty(name)) name = "Player";
            return name.Length > 24 ? name.Substring(0, 24) : name;
        }

        public static void Save() => _cat?.SaveToFile(false);
    }
}
