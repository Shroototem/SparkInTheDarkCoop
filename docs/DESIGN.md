# Co-op mod design

Target: Spark in the Dark, Early Access 0.4.0.5, Unity 2022.3 Mono, MelonLoader 0.7.x. Assembly `SparkInTheDarkCoop.dll`, namespace `SparkCoop`.

## Scope and stopping point

**First build (1.0.0): multiplayer that works, nothing else.** In it: lobby, character select and ready-up, new game or load save, host-only saves with everyone's data, drop-in/drop-out, and the syncing of heroes, creatures, combat, items and world objects.

**Then stop.** When a build runs with the test copies playing together, it is installed and handed over. No further work until the user has tested it; what comes next is decided from what they find.

Not included, on purpose: chat, passwords, creature scaling, test suites. The settings are the player name, the port, the last address, the id by which a host recognises a returning player, what the host chose on the co-op settings page, and in which save the host has fallen.

## Version numbers

Decided by the user, `first.middle.last`: the last number goes up for small bug fixes, the middle one for added features, the first one for bigger changes. It stands in `Core/CoopMod.cs` and in the project file. **It only changes when the mod is pushed to GitHub**, never for a build in between: until the next push it stays at the last pushed one. The second push stayed at 1.0.0 as well (decided by the user). When the messages between the players change, `Session.Protocol` goes up instead, so that two different builds with the same number still get the warning.

The host tells its version before anything else. If it is not the same as the player's, joining stops and a red warning shows both versions: things will most likely break unless the older one is updated. The player can go back or join anyway. The pushed 1.0.0 does not know this warning; it only says that the versions differ. A different version of the game itself is always refused.

| Version | What it brought |
|---|---|
| 1.0.0 | Multiplayer |
| | Co-op settings, lobby list with kick, names, version warning, watching others while fallen, sounds and effects of other players, Dream Catcher, level summary and ending for everybody |
| | The item damage guests get when everybody has fallen is saved at once, like the host's |
| | Settings page: every line shows at any resolution, and no names or outlines shine through menus |
| | Whoever falls into an abyss stays down there until the others rest, instead of lying at the edge |
| | Whoever leaves while fallen is still fallen when they come back, until the next rest they are there for; the same holds for a host who leaves and loads the save again |
| | 15 seconds before the game is over when those who still stood are gone |
| | Vote to pause, in the pause menu |
| 1.0.1 | Loot taken from a body no longer leaves the hand when somebody pushes that body |
| | No black hero screen for those who join from the Steam overlay; loading and travelling show the game's picture of the coming level instead of black |
| | Going back to the lobby no longer shows the level for a moment |
| | The lantern of another player keeps the darkness away from those near it; the fallen see lamps that others switch on |
| | From a check of the whole code: two players taking the same item at once, bleeding to death after another hit counts as the guest's kill, clicks in the lobby list, a fallen guest who loads while the host goes on, the save after a long rest between levels; less work when nobody is in view and when several guests get the world |

## Decisions from the user

- MelonLoader mod; everything we make stays in this project folder.
- No UPnP code in the mod. The host opens the port themselves, so hosting is a plain TCP port (7777 unless changed).
- **Joining through Steam.** Friends join from the Steam overlay (Shift+Tab, Join Game), in the lobby and in the middle of play. Joining by address stays as the fallback.
- **Who can join:** Steam friends of the host, or also friends of the other players if the host allows it. Never public.
- **The co-op screens belong to the game.** A Co-op button in the main menu opens a page made from the game's own art and fonts. No overlay menu on a key.
- **Only the host saves.** The host keeps the world. Guests write no save files.
- **The host's save holds every player's full record**: hero, stats, skills, inventory and gear, buffs, notes, recipes, last position. A returning player gets their record back from the host.
- **Lobby first.** From the main menu one player creates a lobby and the others join it. Then the host chooses New Game or Load Save. For a new game every player selects a character, and the game starts when everybody is ready.
- Tests are silent, and never touch the real game folder, saves or Steam.

## Shape

Star topology, over Steam's peer-to-peer connection or TCP; the host listens on both. The host's game is a normal game that others visit; the host is the authority on the world. Every message has a header `type, from, to`; the host checks `from` and relays anything addressed to other guests.

| Area | Authority | How |
|---|---|---|
| World objects (doors, containers, switches, traps, lamps, altars...) | host, any player may change them | each kind's state is watched, a change is sent and replayed |
| Items | host arbitrates who holds an item | every item exists on every machine; a location says where it is |
| Creatures | host runs all AI | guests see puppets: position, animator state, health |
| Damage to creatures | attacker computes, host applies | the game's own `Creature.Damaged` runs for the attacker, the result is sent |
| Damage to players | victim computes | the creature's weapon on the victim's own machine hits the local hero, with that hero's armor and skills |
| Heroes | their player | pose, animator, gear and vitals streamed; full record sent to the host |
| Time, mode, calendar event, level | host | |

## Lobby and start

The main menu gets a Co-op button. Phases, owned by the host and sent to everyone:

1. `Lobby`: create (port) or join (address). Shows the players. Only the host sees New Game and Load Save.
2. `ChooseHero`:
   - New game: everyone goes to the game's own character screen and picks class, looks and name. The host also picks difficulty and path there; guests don't, since those belong to the world.
   - Load save: the host picks one of their saves. Players with a record in it are matched to their hero and only confirm; players without one choose a new character.
   - Each player presses Ready and can take it back. A panel shows who is ready. **The host comes last** (decided by the user): the host can only start once everybody else is ready.
  - Meanwhile every machine already reads the level in the background (`LevelPreload`), so most of the loading is over when the game starts. A level that is not needed any more can't be cancelled, only finished: the curtain stays down until the menu behind it is there.
  - The curtain shows the game's own loading picture of the level to come, laid out like the game's loading screen (`Overlay`).
3. `Loading`: the host makes or loads the world and sends it as soon as it has settled (about 2.5 s after the level appears).
4. `Playing`: the host plays; each guest appears about 3 s after the world arrived.

## Pause menu

`Screens/PauseMenu`. At the top right everybody sees who is in the game, with their delay, or "Joining" until they are in the world; nothing else replaces the delay. A red skull beside the name marks the fallen, and a green check mark, always left of it, those who have voted to pause. The host has a Kick button beside each of the others. Somebody who was kicked can join again, unless the settings below prevent it.

**Vote to pause (decided by the user).** The button is right of the LOBBY title, so the list below can grow without moving it. Nobody has to be down for it: it is there so that people can do something else for a while. The world stops when everybody in it has agreed, the fallen too, and goes on when everybody has agreed to that (`Flow/PauseVote`). The button's text does not change with the votes. It is the game's own pause (`Game.SetGamePause`), switched on for everybody at once; the host counts. Joining and leaving work meanwhile. The Steam overlay pauses the game as well. Whoever joins from there would stay paused in front of a black screen, so time starts again when a session starts.

Only the host has the button "Co-op settings". The page is a copy of the game's own settings page. `Flow/Rules` keeps the choices in the host's mod settings and tells everybody at once:

| Setting | Usual | When switched |
|---|---|---|
| Who can join | Steam friends | or friends of friends, who then also see the Invite button |
| Player limit | 8 | 2 to 8 |
| Players can join while the game is running | on | off: only in the lobby and while choosing heroes |
| Show outlines and arrows for other players | on | names stay |
| All players must be near the campfire to rest | on | off: those within 10 m rest, the others go on playing |
| All players must agree to leave the campfire | on | off: everybody gets up alone |
| All players must be near the exit to go to the next level | on | off: anybody can take the exit for all |
| Fallen players drop their weapon and shield | on | |
| Players can hurt each other | off | |

Whoever joins through Steam is checked by the host itself: a friend, or, with friends of friends, somebody Steam let into the lobby. Joining by address knows no friends: it is open to whoever has the address.

## Drop in, drop out

Players can join or leave at any moment, in the lobby, while choosing heroes, while loading or in the middle of play. Nobody else stops or has to agree.

- **Join in progress:** connect from the main menu. A player with a record in this world gets that hero back at their last position (at the level start if the party is on another level, or next to a teammate if that spot is no longer safe). A new player picks a character on the game's own screen and appears beside the host. The world is sent in one piece; changes made while they load are queued for them and applied right after.
- **Leave** (menu, quitting, crash or lost connection): the avatar disappears, creatures hunting that hero pick another target, and the ready check no longer counts them. The host keeps the last record and what they carried stays with it.
- **Come back:** same as joining in progress; the host recognises them. Whoever left while fallen is fallen again, in the same place (`HeroRecord.Fallen`). **Decided by the user:** what the others do while somebody is away changes nothing for them. They get up at the first rest they are in the game for, not at one they missed, and the save remembers it. The only exception: they are brought to the level where the others are, and lie beside the host there. When everybody in the game has fallen, all of them stand again at the last save.
- **The host leaves:** the world runs on the host's machine, so the session ends. The host's game saves first when it can, guests are told why and return to the main menu.
- Someone who joins while others are still choosing heroes takes part in the ready check; someone who joins during loading waits for the world like everybody else.

Ending the game brings everybody back to the lobby, still connected.

**Where a guest appears (decided by the user):** rejoining a running game, where they left it; after loading a save, where they were at that save, like the host; on another level, at its entrance.

## Traffic

Nothing is repeated on a timer; the connection is reliable. Everything is sent in full only to somebody new. Positions are 6 bytes, directions 1 byte, object names 4 bytes. Measured: a hero who walks and swings without a pause costs about 100 bytes a second, 35 creatures around a guest about 1.1 KB a second. Chests send what was taken or put in, not the whole content.

What is said during one frame is collected and sent together at its end (`Session.Flush`), because the header of a packet is bigger than most messages. Movement of heroes and creatures goes out on a shared beat (`CoopMod.OnBeat`), so it shares packets too.

## World transfer

The host builds the game's own `GameData` in memory (level 1: about 1,975 objects, 750 KB, 86 KB compressed, 33 ms). The guest loads the scene and applies it with the game's own `LoadSaveData`, but not the host's `PlayerData`. The same path serves joining, rejoining and level changes. The unique id of a `SaveableObject` is its network id.

## World changes

`Sync/Objects` finds every door, lock, container, switch, gate, bridge, hidden door, breakable, lamp, trap, mannequin, forge and quest socket when a level is ready, and watches their state. A change that did not come from the network is sent; the host passes it on. The receiver uses the game's own way to show it (the door swings, the chest opens). An applied change is taken as the known state, so it is never echoed. Training dummies are watched the same way.

`Sync/Footing`: pressure plates and floors with spikes react to every player. Nothing is sent for it: each game knows where the others stand and lets its own plates and spikes run. Each player's own game decides whether the spikes hurt them.

A trap remembers who set it (`Items.TrapOwners`, on the host). When a creature steps on a guest's trap, that guest gets the experience and the kill.

## Items

`Sync/Items`. An item lies in the world, is in a container, is carried by a player, or is gone. Carried items stay as hidden objects on the other machines, so keys, locks and drops keep working. A pickup is immediate for the player; if the host already gave the item to somebody else, it is taken back. Unknown items are created from prefab name + save data. A container that was told to hold an item nobody had heard of yet takes it in as soon as it is known. When a player leaves, keys and artifacts they carried stay in the world, because the others may need them.

## Players

`Sync/Avatars` shows another player's hero: a copy of the doll the game uses for the inventory picture, with everything but its looks removed, dressed with copies of the real items, plus a passive `CharacterBase` that creatures can hunt. Position and direction go out 10 times a second, only while they change, and are shown a moment late, so they are smooth (`MotionBuffer`). `AnimLink` makes the animator follow with events only: an animation started, a switch flipped, another weapon stance, another steering direction. Blending in between is done by the other game's own animator. Armour brings an unused skeleton with the same bone names; its bones are renamed on avatars, or the animator would move those instead of the body. The hero's animation scripts act on the local hero, so they are switched off for avatars. The events inside the animations do run there: `HeroSounds` plays steps and swings from them, so no message is needed for a sound.

`Sync/Fights`: a shot or a throw is one message with its start and speed, and the others see it fly until it hits something; the real item follows when it lies still. Who hits a creature tells the others how hard, for the blood and the sound. If the host allows it, players can hurt each other: the attacker's game sees the hit, the victim's game takes off armour and applies it; a shield or weapon held up towards the blow stops it.

**Finding each other (decided by the user).** Everybody sees the names of the others above their heads, in the light white of the game's texts. `Screens/Markers` also draws a faint white line with a little glow around the other players, over everything, so it shows in full darkness. Players out of view get a small arrow at the edge of the screen, black inside with a white edge around it, so it shows on dark and light ground. Strength, compared to the first version: outline 50%, the arrow's edge 75%, its inside 75% black. Names, outlines and arrows are hidden behind the pause menu and its settings pages. Nobody has an outline on their own hero: it is cut out of the picture, and a player who stands inside another one gets none for that moment. Nothing is sent for this. The outline is drawn with a shader that ignores the colours stored in the models: weapons are marked red there where blood and poison go. It is drawn only for players in view, about 0.6 ms per frame each, and not while another camera is on, such as at a campfire. The outline is only drawn while somebody is in view; it is the most expensive part of the mod, about 1.3 ms of 2.2 ms per frame in the test.

**Light of others (decided by the user).** Another player's burning lantern within its range, without a wall in between, holds back the growing darkness like one's own (`Avatars.StandInTheirLight`).

## Creatures

`Sync/CreatureSync`. The host's creatures look for the nearest hero they can see or hear, local or avatar. Every guest is told only about the creatures within 40 m of their own hero, wherever on the map that is: 10 times a second, 5 times for those further than 16 m from every guest, and only what changed. A creature that comes into the area is described in full once. One that leaves it is taken away once (its copy waits deep below the level), so nobody meets it where it was last seen. Deaths are told to everybody, with the place, because the body stays. What is sent: position, health, target, animation events. A dying body is followed until it lies still. On a guest they do not think; they only follow. A guest's own hit runs through the game's own code there, with that player's weapon and skills, and the outcome (damage, reactions, debuffs, kill) goes to the host, which applies it. Death, dropped weapons and dropped shields are decided by the host. Noise a guest makes is passed to the host, so it attracts creatures.

`Sync/Bodies`. Bodies are ragdolls, and pushing one does not move the creature itself. Whoever moves a body, host or guest, tells the others where its middle is, at most 5 times a second and only while it moves; in the other games the middle glides there and drags the limbs along. Once it lies still, the exact pose of every part (about 10 bytes each) is sent one time, and the others slide into it, slower the more there is to move (0.2 to 1.2 s). Small twitches are sent at most every 5 s. How a fresh body fell is told by the player nearest to it. Everything no player does is up to the host; a guest's bodies are fixed while that guest is not near. A joining player gets the exact pose of every body. When two push at once, the player with the lower number leads. What a creature holds or has as loot is never part of its body, also while the game keeps it switched off: otherwise a weapon taken from it would follow the body instead of the hand.

## Saving (host only)

- Guests send their record (the game's `PlayerData` plus the save data of each carried item) when what they carry changes, at every rest and level change, when they leave, and once a minute. The host fills in the position itself. The host always has a recent one, also after a crash or lost connection.
- When the host's game saves, the records are added to the same JSON document (`CoopPlayers`) before it is encrypted. One file, so world and players can't get out of step. The game ignores the extra field, so the save still loads without the mod.
- When the host's game loads, the records are read back and kept, also through solo play.
- A player is recognised by a random id kept in their mod settings (not a save).
- On a guest `SaveGameSystem.SaveGame` sends their record to the host instead. Everybody gets up together: "Finish resting" says that a player is ready (pressed again, that they are not), the others see who is missing, and the rest ends once all who rest have agreed. This includes guests who are still travelling to the campfire between two levels; a player who leaves is no longer waited for. After a rest the host saves as soon as its own rest is over, so quitting right away loses nothing, and once more when the last guest has finished. Hero, bestiary and achievement files are not written during a visit either.
- Carried items of absent players live in their record.

## Rules of play

- An open menu only stops your own hero. The world pauses only when everybody agrees, see Pause menu.
- Level change: all who stand must be within 10 metres of the exit; whoever tries it alone is told who is missing. Fallen players come along. Then everybody sees their own summary of the level, the host goes on, and all get the game's rest at the campfire between the levels. After the last level everybody sees the game's own page for it, and then the lobby again.
- Difficulty and path (Explorer / Survivor) are the host's choice, or come from the host's save.

**Campfire (decided by the user).** Resting needs every living player within 10 metres of the campfire. Then all of them rest together and the host saves: that is the save point. Fallen players are brought to the fire at 1 health and rest with the others: they can use everything on the campfire screen, heal like the others, and have to agree before everybody gets up. The game's waiting time between two rests does not count while somebody is fallen.

**Watching.** Four seconds after falling, the camera goes to a player who still stands (`Sync/Watching`); a click moves on to the next one. Ears and light go along, and the host sends the creatures of that area. Lamps and lights measure the distance to the watched player then, also those that somebody switches on meanwhile.

**Dream Catcher.** As in the game: who dies with one wakes up at their last campfire with half their health and keeps everything. Creatures stay where they are, because the others may be fighting them.

**Death (decided by the user).**

| | Explorer path | Survivor path (death is permanent in the game) |
|---|---|---|
| One player dies | goes down where they fell | goes down where they fell |
| What they drop | the weapon and shield they use, for anybody to take; everything else stays with them | the same |
| Help from a teammate | none, only a campfire rest brings them back | the same |
| Others rest at a campfire | rest too, from 1 health, without poison or other short debuffs | the same |
| Everyone is down | all go back to the host's last save (without one, the level starts over) | the run ends, the save is deleted, everybody is back in the lobby |

**When those who stood are gone (decided by the user).** If the last one standing falls, it is over at once. If they left or lost the connection instead, or a fallen host loads the world without anybody else, a countdown of 15 seconds comes first (`Downed.IsItOver`). In that time the fallen can leave through the pause menu and nothing is lost, pause to wait, or somebody can come back. A host who leaves while fallen is still fallen when they load that save again: the mod's settings remember the save and when it was made, and the next save at a campfire ends it.

The same holds for the host's hero. **Abyss (decided by the user):** the body falls in and stays down there, out of sight; the next rest brings the player to the campfire like every other fallen player. Only the saved position is the last firm ground, so that nobody who loads or joins again starts in the abyss. Someone who dies in a crawl tunnel lies where they went in. Weapon and shield fall out of the hands like in the game's own death; those of someone who falls into the abyss are lost.

**Damaged items.** As in the game, going back to the last save after everybody has fallen damages things they carry: none on Story, one on Normal, two on Nightmare, for each player. For guests the host does this in their records (`HeroRecord.DamageAfterDeath`) before the game makes its own save, so it is never undone. A single player who falls and comes back at a campfire gets no damage.

## Code layout

`CoopMod/src`:

- `Core`: mod entry, modules, settings, patch loader, log.
- `Net`: messages, wire format, session, TCP and Steam transports, Steam lobby.
- `Flow`: lobby and level flow (`Lobby`), sending and loading a world (`WorldTransfer`), reading levels ahead (`LevelPreload`), player records in the host's save (`Records`, `HeroRecord`), what the host allows (`Rules`), pausing together (`PauseVote`).
- `Screens`: the Co-op page (`LobbyWindow`), curtain, ready list and hints (`Overlay`), names, outline and arrows for the other players (`Markers`), player list and settings page in the pause menu (`PauseMenu`).
- `Sync`: `Avatars`, `AnimLink`, `HeroSounds`, `MotionBuffer`, `Downed`, `Watching`, `Rest`, `CreatureSync`, `Bodies`, `Fights`, `Items`, `Objects`, `Footing`.

`CoopMod/build.sh` builds the mod. `CoopMod/tools/Publicizer` is a step of that build.

**No build on GitHub (decided by the user).** Building needs the game's own files, and nothing made from them may be published, not even stand-ins with only names and signatures. The mod is built on a PC that has the game.
