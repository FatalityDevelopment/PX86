<p align="center">
  <img src="PX86/Resources/PlainLogo3.png" alt="PX86 Emulator" width="480">
</p>

<h1 align="center">PX86 Emulator<br><sub>Play Natively</sub></h1>

<p align="center">
  <strong>Multiple consoles in one application, with one library, one set of controls and one interface.</strong>
</p>

<p align="center">
  Official website, news and announcements: <a href="https://px86.net/"><strong>px86.net</strong></a>
</p>

<p align="center">
  <a href="https://px86.net/">Website</a> ·
  <a href="https://px86.net/download.html">Download</a> ·
  <a href="#supported-systems">Systems</a> ·
  <a href="#games-in-action">Games</a> ·
  <a href="#features">Features</a> ·
  <a href="#the-px86-ps2-bios">PS2 BIOS</a> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="#for-developers">For developers</a> ·
  <a href="#license">License</a>
</p>

<p align="center">
  <a href="Screenshots/ui/library.png"><img src="Screenshots/ui/library.png" alt="The PX86 library with the console carousel on PlayStation 2" width="860"></a>
</p>

PX86 is a collection of console emulators for Windows, written from the ground up in C# on .NET 10 with Vulkan graphics. The emulators are developed together and share the same library, settings, save states, recording and debugger, so moving from a Game Boy cartridge to an Xbox disc feels like switching channels.

**No original firmware is required.** PlayStation 2 and Xbox come with PX86's own open source BIOS, and the other systems that use a BIOS have a built-in replacement. Neither has been tested extensively, so compatibility may vary.

> **Work in progress:** PX86 is under active development. Compatibility and speed vary by system and by game.

## Supported systems

| System | Processor emulation | Render size | Firmware | Game files |
| --- | --- | --- | --- | --- |
| **PlayStation 2** | Recompiler | Up to 4K | [PX86 BIOS](#the-px86-ps2-bios) included | `.iso` `.cue` `.bin` `.img` `.elf` |
| **Xbox** | Recompiler | Up to 4K | [PX86 BIOS](#the-px86-xbox-bios) included | `.iso` `.xiso` `.xbe` |
| **GameCube** | Recompiler | Up to 4K | Built in | `.iso` `.gcm` `.rvz` `.dol` |
| **Dreamcast** | Recompiler | Up to 4K | Built in | `.gdi` `.cue` `.iso` `.chd` `.elf` |
| **Nintendo 64** | Recompiler | Up to 4K | None needed | `.z64` `.n64` `.v64` |
| **PlayStation** | Interpreter | Up to 4K | Built in | `.cue` `.iso` `.img` `.chd` `.exe` |
| **Saturn** | Interpreter | Up to 4K | Built in | `.cue` `.iso` `.chd` |
| **Nintendo DS** | Interpreter | Up to 4K (3D graphics) | Built in | `.nds` |
| **Game Boy Advance** | Interpreter | Multiples of native | Built in | `.gba` `.agb` `.mb` |
| **Super Nintendo** | Interpreter | Native | None needed | `.sfc` `.smc` `.fig` `.swc` |
| **Genesis** | Interpreter | Native | None needed | `.md` `.gen` `.bin` |
| **Nintendo (NES)** | Interpreter | Native | None needed | `.nes` |
| **Game Boy Color** | Interpreter | Native | None needed | `.gbc` `.gb` |
| **Game Boy** | Interpreter | Native | None needed | `.gb` `.sgb` |

- **Recompiler** means the console's main processor code is translated to x86-64 while the game runs. An interpreter can be selected instead, except on Xbox.
- **Built in** means PX86 has its own replacement for the console's firmware (HLE), so games can run without a BIOS file. It has not been tested extensively, and compatibility may vary. You can still use your own BIOS files, and features such as the console's own menu need them.

## Games in action

Every picture was taken in PX86. Systems with a render size setting are shown at QHD (1440p), except Game Boy Advance, which is at native size.

| PlayStation 2 | PlayStation 2 | Xbox |
| :---: | :---: | :---: |
| <a href="Screenshots/games/ps2_need_for_speed_underground_2.jpg"><img src="Screenshots/games/ps2_need_for_speed_underground_2.jpg" alt="Need for Speed: Underground 2" width="280"></a><br><sub>Need for Speed: Underground 2</sub> | <a href="Screenshots/games/ps2_tekken_5.jpg"><img src="Screenshots/games/ps2_tekken_5.jpg" alt="Tekken 5" width="280"></a><br><sub>Tekken 5</sub> | <a href="Screenshots/games/xbox_conker_live_and_reloaded.jpg"><img src="Screenshots/games/xbox_conker_live_and_reloaded.jpg" alt="Conker: Live &amp; Reloaded" width="280"></a><br><sub>Conker: Live &amp; Reloaded</sub> |
| **GameCube** | **Dreamcast** | **Nintendo 64** |
| <a href="Screenshots/games/gamecube_wind_waker.jpg"><img src="Screenshots/games/gamecube_wind_waker.jpg" alt="The Legend of Zelda: The Wind Waker" width="280"></a><br><sub>Zelda: The Wind Waker</sub> | <a href="Screenshots/games/dreamcast_rayman_2.jpg"><img src="Screenshots/games/dreamcast_rayman_2.jpg" alt="Rayman 2: The Great Escape" width="280"></a><br><sub>Rayman 2: The Great Escape</sub> | <a href="Screenshots/games/n64_ocarina_of_time.jpg"><img src="Screenshots/games/n64_ocarina_of_time.jpg" alt="The Legend of Zelda: Ocarina of Time" width="280"></a><br><sub>Zelda: Ocarina of Time</sub> |
| **PlayStation** | **Saturn** | **Nintendo DS** |
| <a href="Screenshots/games/ps1_final_fantasy_vii.jpg"><img src="Screenshots/games/ps1_final_fantasy_vii.jpg" alt="Final Fantasy VII" width="280"></a><br><sub>Final Fantasy VII</sub> | <a href="Screenshots/games/saturn_sega_rally.jpg"><img src="Screenshots/games/saturn_sega_rally.jpg" alt="Sega Rally Championship" width="280"></a><br><sub>Sega Rally Championship</sub> | <a href="Screenshots/games/nds_phantom_hourglass.jpg"><img src="Screenshots/games/nds_phantom_hourglass.jpg" alt="The Legend of Zelda: Phantom Hourglass" width="280"></a><br><sub>Zelda: Phantom Hourglass</sub> |
| **Super Nintendo** | **Genesis** | **Nintendo (NES)** |
| <a href="Screenshots/games/snes_donkey_kong_country.jpg"><img src="Screenshots/games/snes_donkey_kong_country.jpg" alt="Donkey Kong Country" width="280"></a><br><sub>Donkey Kong Country</sub> | <a href="Screenshots/games/genesis_sonic_2.jpg"><img src="Screenshots/games/genesis_sonic_2.jpg" alt="Sonic the Hedgehog 2" width="280"></a><br><sub>Sonic the Hedgehog 2</sub> | <a href="Screenshots/games/nes_super_mario_bros_3.jpg"><img src="Screenshots/games/nes_super_mario_bros_3.jpg" alt="Super Mario Bros. 3" width="280"></a><br><sub>Super Mario Bros. 3</sub> |
| **Game Boy Advance** | **Game Boy Color** | **Game Boy** |
| <a href="Screenshots/games/gba_spyro_2.jpg"><img src="Screenshots/games/gba_spyro_2.jpg" alt="Spyro 2: Season of Flame" width="280"></a><br><sub>Spyro 2: Season of Flame</sub> | <a href="Screenshots/games/gbc_pokemon_crystal.jpg"><img src="Screenshots/games/gbc_pokemon_crystal.jpg" alt="Pokémon Crystal Version" width="280"></a><br><sub>Pokémon Crystal Version</sub> | <a href="Screenshots/games/gb_pokemon_blue.jpg"><img src="Screenshots/games/gb_pokemon_blue.jpg" alt="Pokémon Blue Version" width="280"></a><br><sub>Pokémon Blue Version</sub> |

## Features

### Sharper than the original

Eight systems can render above their original resolution: HD, Full HD, QHD, 4K, or a multiple of native size. These are the same moments, zoomed in.

| | Native | QHD |
| :---: | :---: | :---: |
| **PlayStation 2** | <a href="Screenshots/upscaling/ps2_ratchet_native.png"><img src="Screenshots/upscaling/ps2_ratchet_native.png" alt="Ratchet: Deadlocked at native resolution" width="380"></a> | <a href="Screenshots/upscaling/ps2_ratchet_qhd.png"><img src="Screenshots/upscaling/ps2_ratchet_qhd.png" alt="Ratchet: Deadlocked at QHD" width="380"></a> |
| **GameCube** | <a href="Screenshots/upscaling/gamecube_wind_waker_native.png"><img src="Screenshots/upscaling/gamecube_wind_waker_native.png" alt="The Wind Waker at native resolution" width="380"></a> | <a href="Screenshots/upscaling/gamecube_wind_waker_qhd.png"><img src="Screenshots/upscaling/gamecube_wind_waker_qhd.png" alt="The Wind Waker at QHD" width="380"></a> |

### One library for everything

- Browse by list or by box art, search, and sort by name, times played or hours played
- Play counts and play time for every game
- Menus that work with the mouse, the keyboard or a controller
- Fast boot into the game, or a full boot through the console's own startup where it is supported
- Quick Play, which resumes straight from a save state

<p align="center">
  <a href="Screenshots/ui/covers.png"><img src="Screenshots/ui/covers.png" alt="The library in cover view" width="720"></a>
</p>

### Everything within reach while you play

- **Side panel** with pause, restart, save states, volume, screenshots, recording and settings
- **Ten save state slots** for each game
- **Settings in the game:** console settings open on top of the game
- **Metrics overlay** with frame rate, CPU, GPU and memory use, GPU temperature and the speed of the emulated processors
- **Controllers:** Xbox and PlayStation controllers and other Windows gamepads, with a layout for each port and console

| Side panel and metrics overlay | Settings during a game |
| :---: | :---: |
| <a href="Screenshots/ui/in_game_overlay.png"><img src="Screenshots/ui/in_game_overlay.png" alt="Ratchet: Deadlocked with the side panel and the metrics overlay" width="420"></a> | <a href="Screenshots/ui/in_game_settings.png"><img src="Screenshots/ui/in_game_settings.png" alt="PlayStation 2 controller and graphics settings on top of a running game" width="420"></a> |

### Record and go live

- Record gameplay to MP4 at 720p or 1080p, at 30 or 60 frames per second
- Stream to Twitch: log in through your browser and choose **Go Live**
- Record and stream at the same time. The metrics overlay is left out of both.

Both use the H.264 encoder of your graphics card through Vulkan Video. If the card has none, recording and streaming are unavailable and games run as usual.

<p align="center">
  <a href="Screenshots/ui/go_live.png"><img src="Screenshots/ui/go_live.png" alt="The Go Live page asking to log in to Twitch" width="640"></a>
</p>

### Console extras

- **PlayStation 2:** network adapter with internal DNS, hard disk, USB keyboard and USB storage, and memory cards as folders or images
- **Game Boy, Game Boy Color and Game Boy Advance:** link cable between two copies of PX86
- **Game Boy and Game Boy Color:** Game Boy Printer
- **Nintendo 64:** Expansion Pak
- **NES:** Zapper
- **Nintendo DS:** touch screen with the mouse

## The PX86 PS2 BIOS

PlayStation 2 emulators normally need a BIOS copied from a real console. PX86 comes bundled with its own: an original, open source BIOS with its own kernels for both processors, its own system modules and its own menus.

| Main menu | Memory cards |
| :---: | :---: |
| <a href="Screenshots/bios/menu.png"><img src="Screenshots/bios/menu.png" alt="The main menu of the PX86 PS2 BIOS" width="420"></a> | <a href="Screenshots/bios/memory_card.png"><img src="Screenshots/bios/memory_card.png" alt="The memory card screen of the PX86 PS2 BIOS" width="420"></a> |

It starts game discs, manages memory cards and files, creates network configurations for online games, and sets the language, clock and video output.

Its source, with the kernels, the system modules, the disc loader and these menus, is in [PX86-PS2Bios](https://github.com/FatalityDevelopment/PX86-PS2Bios). It is licensed under the GNU GPL version 3, separately from PX86. You can select an original BIOS instead in the PlayStation 2 settings.

## The PX86 Xbox BIOS

The Xbox has an original BIOS too: a boot ROM, a kernel and a start animation written for PX86, with nothing copied from the console's own. It starts game discs, and the dashboard if you have one on the hard disk.

| Start animation | PX86 logo |
| :---: | :---: |
| <a href="Screenshots/bios/xbox_start.png"><img src="Screenshots/bios/xbox_start.png" alt="The orb lights up in the start animation of the PX86 Xbox BIOS" width="420"></a> | <a href="Screenshots/bios/xbox_logo.png"><img src="Screenshots/bios/xbox_logo.png" alt="Lightning powers the PX86 logo of the PX86 Xbox BIOS" width="420"></a> |

Its source is in [PX86-XBoxBios](https://github.com/FatalityDevelopment/PX86-XBoxBios), under the GNU GPL version 3, separately from PX86. You can select an original BIOS and MCPX boot ROM instead in the Xbox settings.

## Getting started

### Requirements

- Windows on a 64-bit x86 processor
- A graphics card with current Vulkan drivers
- Your own game files

### Download

The [releases](https://github.com/FatalityDevelopment/PX86/releases) have an installer, where you can choose the consoles, and two ZIP files. One includes .NET; the smaller one needs the .NET 10 and ASP.NET Core 10 runtimes on your PC.

### Build

Building needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and the [Visual C++ runtime](https://aka.ms/vs/17/release/vc_redist.x64.exe), which most PCs have.

```powershell
git clone https://github.com/FatalityDevelopment/PX86.git
cd PX86
dotnet build PX86.slnx -c Release
```

Then start `PX86\bin\Release\net10.0\PX86.exe`. The BIOS files are not in this repository. Copy them from a release, or from your builds of [PX86-PS2Bios](https://github.com/FatalityDevelopment/PX86-PS2Bios) and [PX86-XBoxBios](https://github.com/FatalityDevelopment/PX86-XBoxBios), to these folders next to `PX86.exe`:

- `px86_ps2bios.bin` to `Devices\Consoles\Playstation 2\BIOS`
- `px86_xboxbios.bin` and `px86_xboxmcpx.bin` to `Devices\Consoles\Xbox\BIOS`

`packaging\release.ps1` makes the files of a release.

### Play

1. Pick a console in the carousel.
2. Choose **Add** and select your games, or **Add Folder** to add every game in a folder and its subfolders. Executable files found there are listed, and only the ones you choose are added.
3. Select a game and choose **Play** or **Play (Fast Boot)**.

### Default shortcuts

| Key | Action |
| --- | --- |
| `F8` | Start or stop a stream |
| `F9` | Take a screenshot |
| `F10` | Start or stop a recording |
| `F11` | Full screen |
| `F12` | Show or hide the side panel |

You can change them in **Settings**. Settings, save states and memory cards are kept in the `Devices` folder next to `PX86.exe`. Keep that folder when you move or update PX86.

PX86 can tell you when a new version is out, with a list of what changed: **Settings > Updates**. The automatic check is off until you turn it on, there or during First Boot. PX86 never downloads or installs anything by itself.

## For developers

<p align="center">
  <a href="Screenshots/debugger/processors.png"><img src="Screenshots/debugger/processors.png" alt="A PlayStation 2 game stopped at a breakpoint, beside the debugger's EE registers and disassembly" width="860"></a>
</p>

- **Built-in debugger** for every system: edit memory and code, set breakpoints and memory watches with conditions, step, search memory, and see disassembly beside live registers for each processor
- **Remote debugging over gRPC:** breakpoints, memory watches, stepping, tracing, memory search, snapshots, controller input and screenshots. See the [gRPC reference](PX86/Grpc/README.md).
- **Command line** launches, with or without a window:

```powershell
PX86.exe -console ps2 -game "D:\Games\game.iso"
```

Run `PX86.exe -help` for all options.

Each console is a project of its own (`PX86.PS2Emulator`, `PX86.GCEmulator` and so on). The `PX86` project holds what they share: the interface, library, input, audio, capture and debugging.

## Contributing

Bug reports and pull requests are welcome. For a problem with a game, please include the console, the game and its region, your graphics card, and the settings you changed.

## License

PX86 is free, source-available software for **noncommercial use**. You may study, change and share it if you keep the credits, publish the source of what you distribute, use the same license, and don't present your version as an official release. The full terms are in [LICENSE](LICENSE).

The PX86 PS2 BIOS and third-party libraries have their own licenses: see [THIRD-PARTY-NOTICES](packaging/THIRD-PARTY-NOTICES.txt). CHD support is by CHDSharp, whose original developers are Peterson Fernandes (@purelogiccode) and Gordon Jefferyes (@gjefferyes).

PX86 does not include games or any console manufacturer's firmware. Use only files you have the right to use. Console names, game names and artwork belong to their respective owners. PX86 is not affiliated with or endorsed by them.
