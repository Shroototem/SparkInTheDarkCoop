using System;
using MelonLoader;

namespace SparkCoop.Core
{
    /// <summary>Mod settings, stored by MelonLoader in UserData/MelonPreferences.cfg. About worlds it only keeps in which one the host has fallen.</summary>
    internal static class Settings
    {
        private static MelonPreferences_Category _cat;

        public static MelonPreferences_Entry<string> PlayerName;
        public static MelonPreferences_Entry<string> PlayerKey;
        public static MelonPreferences_Entry<int> Port;
        public static MelonPreferences_Entry<string> LastAddress, FallenIn;
        public static MelonPreferences_Entry<int> Rules, PlayerLimit;

        public static void Init()
        {
            _cat = MelonPreferences.CreateCategory("SparkInTheDarkCoop", "Spark in the Dark Co-op");
            PlayerName = _cat.CreateEntry("PlayerName", "", "Name shown to the other players");
            PlayerKey = _cat.CreateEntry("PlayerKey", "", "Random id by which a host recognises you and gives you your hero back");
            Port = _cat.CreateEntry("Port", 7777, "TCP port used for hosting");
            LastAddress = _cat.CreateEntry("LastAddress", "", "Last address joined");
            FallenIn = _cat.CreateEntry("FallenIn", "", "The save in which you have fallen as the host. Saving again, at a campfire, ends that");
            Rules = _cat.CreateEntry("Rules", (int)Flow.Rules.Usual, "What the host set on the co-op page of the pause menu");
            PlayerLimit = _cat.CreateEntry("PlayerLimit", Net.Session.MaxPlayers, "How many players the host lets in, with the host");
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
