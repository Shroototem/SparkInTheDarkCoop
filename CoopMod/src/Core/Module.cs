using SparkCoop.Net;

namespace SparkCoop.Core
{
    /// <summary>
    /// One part of the mod. Modules hear about the session and the world and are ticked every frame while a
    /// session runs. A module must cope with a player joining or leaving at any point between these calls.
    /// </summary>
    internal abstract class Module
    {
        protected static Session Session => CoopMod.Session;

        /// <summary>Once, when the mod loads: register message handlers.</summary>
        public virtual void Init() { }
        public virtual void SessionStarted() { }
        /// <summary>Everything the session added must be undone here; the game may go on alone.</summary>
        public virtual void SessionEnded() { }
        public virtual void PlayerJoined(PlayerInfo player) { }
        public virtual void PlayerLeft(PlayerInfo player) { }
        /// <summary>Host: this player was just sent the world and gets world messages from now on. Send what a snapshot does not contain.</summary>
        public virtual void PlayerGotWorld(PlayerInfo player) { }
        /// <summary>The level is loaded and its objects exist; held back world messages come right after this.</summary>
        public virtual void WorldReady() { }
        /// <summary>The level is about to be unloaded.</summary>
        public virtual void WorldClosing() { }
        public virtual void Update() { }
        public virtual void LateUpdate() { }
    }
}
