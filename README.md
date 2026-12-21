<p align="center">
  <img src="PX86/Resources/PlainLogo3.png" alt="PX86 Emulator">
</p>

<h1 align="center">PX86 Emulator<br><sub>Play Natively</sub></h1>

**PX86 Emulator** brings your favorite retro games back to life through a collection of console emulators developed together and connected through one unified user interface. Written in **C# / .NET 10**, PX86 aims to make playing, organizing, and managing classic games feel as straightforward as using a modern-day console.

Your games, console settings, controls, and in-game options are all available from the same environment. Pick up a familiar favorite, explore another system, or adjust your setup without switching between separate emulator applications.

<p align="center">
  <a href="Screenshots/boot_splash.png"><img src="Screenshots/boot_splash.png" alt="PX86 Emulator startup screen" width="720"></a>
</p>

> **Work in progress:** PX86 is under active development. Available features and game compatibility vary as the emulators continue to evolve.

## One interface, every system

### Your game library

PX86 brings your entire game collection together through a consistent library interface, making it easy to browse, organize, and manage your favorite titles across different systems.

Each game maintains its own information and play history. PX86 automatically tracks how many times you've played a title and your total gameplay hours, giving you a record of the time spent enjoying your collection.

<p align="center">
  <a href="Screenshots/menu_ps2.png"><img src="Screenshots/menu_ps2.png" alt="PX86 game library in list view" width="720"></a>
</p>

The same familiar navigation and library features remain available across every system, creating a seamless experience without juggling separate applications.

<p align="center">
  <a href="Screenshots/menu_n64.png"><img src="Screenshots/menu_n64.png" alt="The same PX86 library interface displaying another system" width="720"></a>
</p>

### Choose how you browse

Prefer a detailed list, or would you rather browse by box art? PX86 provides different library viewing layouts, including cover-focused and carousel-style views, so you can arrange how your games are presented without changing how the interface works.

<p align="center">
  <a href="Screenshots/menu_ps2_2.png"><img src="Screenshots/menu_ps2_2.png" alt="Cover-focused carousel library layout" width="720"></a>
</p>

<p align="center">
  <a href="Screenshots/menu_gbc.png"><img src="Screenshots/menu_gbc.png" alt="Box-art-focused library view with game details and actions" width="720"></a>
</p>

## Your games, your settings

### Game settings

Each game has its own settings page for managing its title, cover artwork, expansion packs, and cheats or patches.

<p align="center">
  <a href="Screenshots/menu_gamesettings_ps2.png"><img src="Screenshots/menu_gamesettings_ps2.png" alt="Game-specific settings in PX86" width="720"></a>
</p>

### Console settings

Configure each system from the same settings experience. Console-specific options are organized by category, keeping the controls relevant to that system together.

<p align="center">
  <a href="Screenshots/menu_consolesettings_ps2.png"><img src="Screenshots/menu_consolesettings_ps2.png" alt="Console configuration in the shared PX86 settings interface" width="720"></a>
</p>

### System settings

The application-wide settings bring interface preferences, window configuration, networking, and debugging options into a central location.

<p align="center">
  <a href="Screenshots/menu_sys_settings.png"><img src="Screenshots/menu_sys_settings.png" alt="PX86 application-wide settings" width="720"></a>
</p>

## Stay in the game

### In-game interface

Open the in-game overlay for supported session controls and game, console, and system settings without leaving the familiar PX86 environment.

<p align="center">
  <a href="Screenshots/game_ps2_igmenu.png"><img src="Screenshots/game_ps2_igmenu.png" alt="PX86 in-game overlay with controls and settings" width="720"></a>
</p>

### Gameplay recording and streaming

During gameplay, press **F10** to start or stop an MP4 recording. Press **F8** to start or stop a live stream. The windowed side panel also has **Record** and **Stream** buttons. Both outputs can run together and share one video and audio encoder.

Open **System Settings → Gameplay** to change the recording folder, shortcuts, resolution (720p or 1080p), frame rate (30 or 60 fps) and video bitrate. Recordings default to the `Recordings` folder under the application directory. For live streaming, copy the RTMP or RTMPS server address and the separate stream key from your streaming dashboard, then apply the settings. Both fields are kept only for the current PX86 session. Leave them blank for local recording.

PX86 uses Vulkan Video H.264 on the game renderer's device and encodes the game mix as 48 kHz stereo AAC-LC. Capture requires a compatible video encode queue and a readable presentation image. If unavailable, capture stays off and gameplay continues. Busy encoders skip capture frames. A slow stream can stop independently of a local recording.

### Debugging and performance monitoring

PX86 includes runtime diagnostics and performance metrics to help inspect emulator behavior, track down problems, and monitor execution while games are running. The live performance display also showcases the speed PX86 can achieve when running demanding titles—not just whether a game starts, but how well it performs.

### Memory inspection and disassembly

The built-in debugger provides memory inspection in assembly and aligned data views. The assembly view shows instruction addresses and decoded operations, while the aligned byte view places hexadecimal data alongside its corresponding text representation.

<p align="center">
  <a href="Screenshots/debugger_ram_asm.png"><img src="Screenshots/debugger_ram_asm.png" alt="PX86 debugger memory view showing instruction disassembly" width="720"></a>
</p>

<p align="center">
  <a href="Screenshots/debugger_byteview.png"><img src="Screenshots/debugger_byteview.png" alt="PX86 debugger displaying hexadecimal memory bytes and their text representation" width="720"></a>
</p>

### Processor inspection

Processor views pair live instruction disassembly with register values for the selected CPU. The screenshots below show the PlayStation 2 EE register view and an N64 development session with its debugger open alongside gameplay.

<p align="center">
  <a href="Screenshots/debugger_ee.png"><img src="Screenshots/debugger_ee.png" alt="PX86 debugger showing PlayStation 2 EE processor registers and disassembly" width="720"></a>
</p>

<p align="center">
  <a href="Screenshots/debugger_n64.png"><img src="Screenshots/debugger_n64.png" alt="Nintendo 64 gameplay displayed alongside the PX86 debugger" width="720"></a>
</p>

### Live performance metrics

The performance display provides runtime information while a game is running, complementing the debugger's instruction and memory views.

<p align="center">
  <a href="Screenshots/game_metrics_ps2.png"><img src="Screenshots/game_metrics_ps2.png" alt="Gameplay with live emulator debugging and performance metrics" width="720"></a>
</p>

## Games in action

From the library to actual gameplay, PX86 brings different generations of games into the same experience. These are captures from development builds, showing games running through the interface rather than a separate application for every system.

<p align="center">
  <a href="Screenshots/game_n64.png"><img src="Screenshots/game_n64.png" alt="Super Mario 64 running in PX86" width="720"></a>
</p>

<p align="center">
  <a href="Screenshots/game_snes.png"><img src="Screenshots/game_snes.png" alt="Super Mario World running in PX86" width="720"></a>
</p>

<p align="center">
  <a href="Screenshots/game_gba.png"><img src="Screenshots/game_gba.png" alt="Pokémon FireRed running in PX86" width="720"></a>
</p>

### Graphics scaling

Graphics rendering and scaling settings vary by console. These development screenshots compare the same N64 game scene at its native rendering resolution and with 720p rendering selected.

**Native resolution**

<p align="center">
  <a href="Screenshots/upscaling_n64_native.png"><img src="Screenshots/upscaling_n64_native.png" alt="Nintendo 64 gameplay shown at native rendering resolution" width="720"></a>
</p>

**720p rendering**

<p align="center">
  <a href="Screenshots/upscaling_n64_720p.png"><img src="Screenshots/upscaling_n64_720p.png" alt="The same Nintendo 64 game scene with 720p rendering selected" width="720"></a>
</p>

## Getting started

### Requirements

- **Processor:** x86-64 (64-bit) CPU.
- **Operating system:** Windows (current desktop build).
- **Graphics:** GPU and drivers with Vulkan support.
- **Runtime:** .NET 10 to run the application; .NET 10 SDK to build from source.
- **Game files:** Your own compatible game files and any system firmware required by the chosen console.

### Build from source

From the repository root:

```powershell
dotnet restore PX86.slnx
dotnet build PX86.slnx -c Release
```

Launch the assembled `PX86` application with its console assemblies and required files available in the output directory.

### Using PX86

1. Select a system in the shared library interface.
2. Configure any required console settings or firmware.
3. Choose a game and use the available play options.
4. Return to PX86's in-game interface for supported session controls and settings.

Launch methods and firmware requirements vary by console.

## Game data and customization

PX86 keeps system configuration, console data, and saved-game information organized under `Devices/`. Where supported, save states provide ten per-game slots (`0`–`9`). Keep this data directory when relocating your installation if you want to preserve your setup.

Graphics options, input configuration, and storage features are exposed through the appropriate system, console, or game settings. Available options depend on the hardware being emulated and the current development stage.

## gRPC remote debugging

PX86 serves the [Console Debug Protocol v1](PX86/Grpc/Proto/consoledbg/v1) over unencrypted HTTP/2 on loopback. **System Settings → gRPC Socket** controls the single endpoint. The existing `debug_ipc_enabled` and `debug_ipc_port` values are retained. The UI default is off, with port `28011`.

Use `-grpc-port 28011` or `PX86_GRPC_PORT=28011` to enable it for one process. Headless mode enables the socket automatically. With `-noui` alone the host is idle. Pass `-console` and `-game` to start a target.

Connect to `127.0.0.1:28011` and call `consoledbg.v1.Target/Hello` with version `1.0`. Use `Target/Describe` for CPU, register, memory space and controller IDs. Poll `Session/Status` for run state and paused PCs. The [PX86 extension](PX86/Grpc/Proto/px86.proto) covers existing controls outside the shared schema, including audio mute, frame limiting and controller state.

Support follows the selected backend. PX86 implements unary calls only. Unsupported methods, including memory watches and read/write breakpoints, return `UNIMPLEMENTED`. A backend that only stores breakpoint records omits `breakpoints.exec`. Register values are little-endian and memory reads preserve guest byte order. Save and load report completion on the console thread. Restart acknowledges queuing.

The HTTP/2 host uses the ASP.NET Core 10 shared framework. Run the independent loopback checks with `dotnet run --project Tests/Grpc -c Release`.

## Development status

PX86 is an ongoing project. Console emulation, game compatibility, graphics, input, debugging, and UI behavior continue to be refined. A screenshot illustrates a working feature or title in a development build; it does not imply complete compatibility across the corresponding game library.

PX86 does not include commercial games or proprietary BIOS and firmware files. Use files you are authorized to use. Console and game names and artwork belong to their respective owners.

### Licensing

**PX86 Emulator** is a free, noncommercial, source-available project. Its source code is publicly available for anyone wishing to study, modify, improve, or contribute to its development.

You are welcome to create and distribute your own modifications or forks, provided that the following conditions are respected:

- **Attribution:** All original copyright notices, author credits, and acknowledgments must be preserved. Modifications must not be presented as the original author's work.
- **Source Availability:** Any redistributed version, including modified builds, must make its complete corresponding source code publicly available.
- **Share-Alike:** All redistributed modifications and derivative works must remain available under the same licensing terms.
- **Noncommercial Use:** Selling, licensing for profit, charging for access, monetizing, or otherwise commercially exploiting PX86 Emulator, its source code, or derivative works is strictly prohibited.
- **Project Identity:** The PX86 name, logo, and official branding may not be used to misrepresent modified versions as official releases.

PX86 Emulator is developed and distributed with the intention of preserving and enjoying classic gaming experiences while encouraging collaboration, learning, and continued development.

Third-party libraries, dependencies, and other externally licensed materials remain subject to their respective licenses and copyright holders.

See [LICENSE](LICENSE) for the complete licensing terms.

<p align="center"><strong>PX86: Play Natively</strong></p>
