# Spark in the Dark Co-op

A co-op multiplayer mod for [Spark in the Dark](https://store.steampowered.com/app/1315180/), made with [MelonLoader](https://github.com/LavaGang/MelonLoader).

| | |
|---|---|
| ![Lobby](docs/images/lobby.jpg)<br>**Lobby.** Start a new game or load a save together. | ![Choosing heroes](docs/images/heroes.jpg)<br>**Heroes.** Everybody picks their own; the host starts when all are ready. |
| ![Two players](docs/images/together.jpg)<br>**Explore together.** Creatures, loot, doors and bodies are shared. | ![Fallen player](docs/images/fallen.jpg)<br>**Death.** You drop your weapon and shield, and come back when the others rest. |

- Players can join or leave at any time, and get their hero back when they return.
- Up to 8 players. Only Steam friends can join, or friends of friends if the host allows it.
- The pause menu shows who is playing. Everybody can vote there to pause the game, and the host can kick players and change the co-op settings.
- Other players have their name above them and a faint outline, and an arrow points to those off screen.
- At a campfire everybody rests together.
- Only the host saves: the world and every player's hero.
- If everybody falls, you go back to the last campfire (Explorer) or the run ends (Survivor).

## Install

Every player needs the game, MelonLoader 0.7 and the same version of the mod. You get a warning if the host has another one.

1. Install MelonLoader into the game.
2. Build the mod (see below) and put `SparkInTheDarkCoop.dll` in the game's `Mods` folder.
3. Start the game and choose **Co-op** in the main menu.

Friends join from the Steam overlay (Shift+Tab, Join Game) or by the host's address. Joining by address uses TCP port 7777, which the host has to open.

## Build

On Linux, with the .NET 8 SDK or newer, and the game with MelonLoader installed:

```bash
CoopMod/build.sh
```

The mod ends up in `CoopMod/Output`. If the game is not in the default Steam folder, set `SPARK_DIR` to its path. How the mod works is described in [docs/DESIGN.md](docs/DESIGN.md).

## Status

Early, made for game version 0.4.0.5. Tested with up to four players on one PC, mostly in the first level. Joining through Steam is not tested yet. Back up your saves.

This is an unofficial fan project and contains no game files.
