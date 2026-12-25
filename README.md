# Cafe Together

A multiplayer add-on for **Internet Cafe Simulator** (the first game, on Steam). It gives the co-op mod ICSCoop a new English menu, makes hosting and joining work purely through Steam, and adds a mode where everyone runs their own cafe.

## What it does

- **Same cafe:** everyone works in one cafe and shares the money, customers and work.
- **Own cafes:** one city with a cafe for everyone. The host picks 1 to 3 places for friends, like cabins in Stardew Valley.
  - A friend who joins picks a free place and names their cafe. It is saved in the host's save under their name, so they can come back and press CONTINUE.
  - Each place has its own shop front in the city, with the cafe's name on the sign and a lit window when it's open. Press **E** at the door to visit.
  - You see friends walking in the streets, and everyone's money and day in the F8 panel.
- **Invite from inside the game:** press **F8** for your Steam friends, each with an INVITE button.
- **Join easily:** accept in Steam, press **F9** on the pop-up, or pick a friend from JOIN A FRIEND.
- English text for ICSCoop's messages and buttons.

## Install

Every player needs all three:

1. [BepInEx 5.4 (win x64)](https://github.com/BepInEx/BepInEx/releases), unzipped into the game's `windows_content` folder, next to `Internet Cafe Simulator.exe`.
2. [ICSCoop 1.5.3](https://www.nexusmods.com/internetcafesimulator/mods/2), with its `ICSCoop` folder placed in `windows_content\BepInEx\plugins`.
3. `CafeTogether-x.y.z.zip` from this repo's Releases, with its `CafeTogether` folder placed in `windows_content\BepInEx\plugins`. The zip holds only this mod.

Start the game from Steam and click **MULTIPLAYER** on the main menu.

## Good to know

- Up to 4 players.
- Everyone in the group needs the same version of this mod.
- In "own cafes", each cafe still runs as its own world behind its door, with the game's normal cafe layout inside. Your own cafe pauses while you visit someone.
- The host can add places to a save later. A place someone has taken is never removed.
- Places are kept in `BepInEx\config\CafeTogether` on the host's PC. Friends can only continue their place while the host is playing.
- Version 0.2.0 was tested on one PC with simulated friends. Joining, inviting, visiting and saving places between two real players still need a real test.

## Build

Put this folder inside the game's folder, next to `windows_content`, with BepInEx and ICSCoop installed. Then run:

```powershell
.\build.ps1
```

It uses the C# compiler that comes with Windows and puts the result in the plugins folder. `.\build.ps1 -Test` builds a version that plays through the menus by itself and writes `[TEST]` lines to `BepInEx\LogOutput.log`. Run the normal build again afterwards.

## Credits

Co-op itself is done by ICSCoop, made by its own author. It isn't included here, and this add-on doesn't change its files.
