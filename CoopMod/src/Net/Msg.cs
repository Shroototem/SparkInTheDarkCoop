namespace SparkCoop.Net
{
    /// <summary>
    /// Every kind of message. Below <see cref="Session.FirstWorldMsg"/> they are about the session and reach
    /// everybody; from there on they are about the world and only reach players who have it.
    /// </summary>
    public enum Msg : byte
    {
        Challenge = 1, Hello, Welcome, Refuse, PlayerJoined, PlayerLeft, Ping, Pong, Goodbye,
        LobbyState = 20, HeroChosen, SetReady, WorldSnapshot, HeroRecord, LevelChange, RunEnded, Rules,

        ObjectState = 64, ItemTaken, ItemPlaced, ItemRefused, ItemGone, HeroEvent, Noise, LevelDone,
        HeroPose = 90, HeroLook, HeroAnim, Rest, RestDone, Wake, Watch, Shot, HeroHurt, LastChance, PauseVote, PauseState,
        CreatureMotion = 120, CreatureAnim, CreatureHit, CreatureDied, CreatureSpawned, CreatureCall, BodyMoved, BodyRests, CreatureBled, TrapCredit,
    }
}
