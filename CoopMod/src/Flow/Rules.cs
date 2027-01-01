using System;
using SparkCoop.Core;
using SparkCoop.Net;

namespace SparkCoop.Flow
{
    [Flags]
    internal enum Rule : byte { JoinWhilePlaying = 1, Markers = 2, NearFire = 4, AgreeToWake = 8, NearExit = 16, DropWeapons = 32, FriendlyFire = 64, FriendsOfFriends = 128 }

    /// <summary>What the host set on the co-op page of the pause menu. The host keeps it in the mod's settings, everybody else is told.</summary>
    internal sealed class Rules : Module
    {
        public const Rule Usual = Rule.JoinWhilePlaying | Rule.Markers | Rule.NearFire | Rule.AgreeToWake | Rule.NearExit | Rule.DropWeapons;
        /// <summary>How close is near, at a campfire and at the exit of a level.</summary>
        public const float Near = 10f;

        private static Rule _now = Usual;

        public static bool Has(Rule rule) => (_now & rule) != 0;

        public override void Init() => Session.On(Msg.Rules, (from, r) => { if (Session.IsGuest) _now = (Rule)r.Byte(); });
        public override void SessionStarted() => _now = Session.IsHost ? (Rule)Settings.Rules.Value : Usual;
        public override void PlayerJoined(PlayerInfo player) { if (Session.IsHost) Tell(player.Id); }

        public static void Set(Rule rule, bool on)
        {
            _now = on ? _now | rule : _now & ~rule;
            Settings.Rules.Value = (int)_now;
            Settings.Save();
            Tell(Session.All);
        }

        private static void Tell(byte to)
        {
            var w = Session.Begin(Msg.Rules);
            w.Byte((byte)_now);
            Session.Send(w, to);
        }
    }
}
