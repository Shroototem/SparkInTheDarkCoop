# Co-op mod design

Target: Spark in the Dark, Early Access 0.4.0.5, Unity 2022.3 Mono, MelonLoader 0.7.x. Assembly `SparkInTheDarkCoop.dll`, namespace `SparkCoop`.

## Scope and stopping point

**First build: multiplayer that works, nothing else.** In it: lobby, character select and ready-up, new game or load save, host-only saves with everyone's data, drop-in/drop-out, and the syncing of heroes, creatures, combat, items and world objects.

**Then stop.** When that build runs with two copies playing together, it is installed and handed over. No further work until the user has tested it; what comes next is decided from what they find.

Not included, on purpose: chat, passwords, votes, creature scaling, extra settings, test suites. The only settings are the player name, the port, the last address and the id by which a host recognises a returning player.

## Decisions from the user

- MelonLoader mod; everything we make stays in this project folder.
- No UPnP code in the mod. The host opens the port themselves, so hosting is a plain TCP port (7777 unless changed).
- **Joining through Steam.** Friends join from the Steam overlay (Shift+Tab, Join Game), in the lobby and in the middle of play. Joining by address stays as the fallback.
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
  - Meanwhile every machine already reads the level in the background (`LevelPreload`), so most of the loading is over when the game starts.
3. `Loading`: the host makes or loads the world and sends it as soon as it has settled (about 2.5 s after the level appears).
4. `Playing`: the host plays; each guest appears about 3 s after the world arrived.

## Drop in, drop out

Players can join or leave at any moment, in the lobby, while choosing heroes, while loading or in the middle of play. Nobody else stops or has to agree.

- **Join in progress:** connect from the main menu. A player with a record in this world gets that hero back at their last position (at the level start if the party is on another level, or next to a teammate if that spot is no longer safe). A new player picks a character on the game's own screen and appears beside the host. The world is sent in one piece; changes made while they load are queued for them and applied right after.
- **Leave** (menu, quitting, crash or lost connection): the avatar disappears, creatures hunting that hero pick another target, and the ready check no longer counts them. The host keeps the last record and what they carried stays with it.
- **Come back:** same as joining in progress; the host recognises them.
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

`Sync/Objects` finds every door, lock, container, switch, gate, bridge, hidden door, breakable, lamp, trap, mannequin, forge and quest socket when a level is ready, and watches their state. A change that did not come from the network is sent; the host passes it on. The receiver uses the game's own way to show it (the door swings, the chest opens). An applied change is taken as the known state, so it is never echoed.

## Items

`Sync/Items`. An item lies in the world, is in a container, is carried by a player, or is gone. Carried items stay as hidden objects on the other machines, so keys, locks and drops keep working. A pickup is immediate for the player; if the host already gave the item to somebody else, it is taken back. Unknown items are created from prefab name + save data. A container that was told to hold an item nobody had heard of yet takes it in as soon as it is known. When a player leaves, keys and artifacts they carried stay in the world, because the others may need them.

## Players

`Sync/Avatars` shows another player's hero: a copy of the doll the game uses for the inventory picture, with everything but its looks removed, dressed with copies of the real items, plus a passive `CharacterBase` that creatures can hunt. Position and direction go out 10 times a second, only while they change, and are shown a moment late, so they are smooth (`MotionBuffer`). `AnimLink` makes the animator follow with events only: an animation started, a switch flipped, another weapon stance, another steering direction. Blending in between is done by the other game's own animator. Armour brings an unused skeleton with the same bone names; its bones are renamed on avatars, or the animator would move those instead of the body. The hero's animation scripts act on the local hero, so they are switched off for avatars.

**Finding each other (decided by the user).** `Screens/Markers` draws a faint white line with a little glow around the other players, over everything, so it shows in full darkness. Players out of view get a small arrow at the edge of the screen, black inside with a white edge around it, so it shows on dark and light ground. Strength, compared to the first version: outline 50%, the arrow's edge 75%, its inside 75% black. Nothing is sent for this. The outline is drawn with a shader that ignores the colours stored in the models: weapons are marked red there where blood and poison go. It is drawn only for players in view, about 0.6 ms per frame each, and not while another camera is on, such as at a campfire.

## Creatures

`Sync/CreatureSync`. The host's creatures look for the nearest hero they can see or hear, local or avatar. Every guest is told only about the creatures within 40 m of their own hero, wherever on the map that is: 10 times a second, 5 times for those further than 16 m from every guest, and only what changed. A creature that comes into the area is described in full once. One that leaves it is taken away once (its copy waits deep below the level), so nobody meets it where it was last seen. Deaths are told to everybody, with the place, because the body stays. What is sent: position, health, target, animation events. A dying body is followed until it lies still. On a guest they do not think; they only follow. A guest's own hit runs through the game's own code there, with that player's weapon and skills, and the outcome (damage, reactions, debuffs, kill) goes to the host, which applies it. Death, dropped weapons and dropped shields are decided by the host. Noise a guest makes is passed to the host, so it attracts creatures.

`Sync/Bodies`. Bodies are ragdolls, and pushing one does not move the creature itself. Whoever moves a body, host or guest, tells the others where its middle is, at most 5 times a second and only while it moves; in the other games the middle glides there and drags the limbs along. Once it lies still, the exact pose of every part (about 10 bytes each) is sent one time, and the others slide into it, slower the more there is to move (0.2 to 1.2 s). Small twitches are sent at most every 5 s. How a fresh body fell is told by the player nearest to it. Everything no player does is up to the host; a guest's bodies are fixed while that guest is not near. A joining player gets the exact pose of every body. When two push at once, the player with the lower number leads.

## Saving (host only)

- Guests send their record (the game's `PlayerData` plus the save data of each carried item) when what they carry changes, at every rest and level change, when they leave, and once a minute. The host fills in the position itself. The host always has a recent one, also after a crash or lost connection.
- When the host's game saves, the records are added to the same JSON document (`CoopPlayers`) before it is encrypted. One file, so world and players can't get out of step. The game ignores the extra field, so the save still loads without the mod.
- When the host's game loads, the records are read back and kept, also through solo play.
- A player is recognised by a random id kept in their mod settings (not a save).
- On a guest `SaveGameSystem.SaveGame` sends their record to the host instead. Everybody gets up together: "Finish resting" says that a player is ready (pressed again, that they are not), the others see who is missing, and the rest ends once all who rest have agreed. This includes guests who are still travelling to the campfire between two levels; a player who leaves is no longer waited for. After a rest the host saves as soon as its own rest is over, so quitting right away loses nothing, and once more when the last guest has finished. Hero, bestiary and achievement files are not written during a visit either.
- Carried items of absent players live in their record.

## Rules of play

- The world never pauses in co-op; an open menu only stops your own hero.
- Level change: when anyone takes the exit, everyone goes. Everybody gets the game's rest at the campfire between the levels.
- Difficulty and path (Explorer / Survivor) are the host's choice, or come from the host's save.

**Campfire (decided by the user).** Resting needs every living player within 10 metres of the campfire. Then all of them rest together and the host saves: that is the save point. Fallen players are brought to the fire at 1 health and rest with the others: they can use everything on the campfire screen, heal like the others, and have to agree before everybody gets up.

**Death (decided by the user).**

| | Explorer path | Survivor path (death is permanent in the game) |
|---|---|---|
| One player dies | goes down where they fell | goes down where they fell |
| What they drop | the weapon and shield they use, for anybody to take; everything else stays with them | the same |
| Help from a teammate | none, only a campfire rest brings them back | the same |
| Others rest at a campfire | rest too, from 1 health, without poison or other short debuffs | the same |
| Everyone is down | all go back to the host's last save (without one, the level starts over) | the run ends, the save is deleted, everybody is back in the lobby |

The same holds for the host's hero. Someone who falls into the abyss or dies in a crawl tunnel lies at the last safe spot, so they can be reached. Weapon and shield fall out of the hands like in the game's own death; those of someone who falls into the abyss are lost.

## Code layout

`CoopMod/src`:

- `Core`: mod entry, modules, settings, patch loader, log.
- `Net`: messages, wire format, session, TCP and Steam transports, Steam lobby.
- `Flow`: lobby and level flow (`Lobby`), sending and loading a world (`WorldTransfer`), reading levels ahead (`LevelPreload`), player records in the host's save (`Records`, `HeroRecord`).
- `Screens`: the Co-op page (`LobbyWindow`), curtain, ready list and hints (`Overlay`), outline and arrows for the other players (`Markers`).
- `Sync`: `Avatars`, `AnimLink`, `MotionBuffer`, `Downed`, `Rest`, `CreatureSync`, `Items`, `Objects`.

`CoopMod/build.sh` builds the mod. `CoopMod/tools/Publicizer` is a step of that build.
