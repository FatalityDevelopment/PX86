# Code Designer Studio and PX86 over gRPC: status

2026-12-22. Covers the local Studio in `antix-rust-emulators/CodeDesignerStudio` (the Rust build in `native/`, and `packs/`) and PX86.

The protocol files (`consoledbg.v1`) are the only authority. PX86's names were not changed to match Studio, and no protocol file was changed. Nothing was committed in either repository.

Paths below are relative to `CodeDesignerStudio/`; `console/` means `native/src/contrib/console/`.

## 1. Needed and done in Studio

| # | What was wrong | What was done | Files |
|---|---|---|---|
| 1 | Memory search sent and showed values in the console's byte order. The protocol says `Value.bytes` is always little-endian, so searches found nothing on N64, GameCube, Saturn and Genesis. | Studio always sends and reads little-endian. The emulator does the reordering. | `console/scanner.rs` |
| 2 | PX86 was started without saying which console. Disc images (PS1, PS2, GameCube) could not be told apart. | `-console <id>` added to PX86's start arguments. | `packs/*/console.json` |
| 3 | Buttons with no default input: the N64 C buttons, C and Mode on Genesis, C on Saturn, both GameCube sticks, the Dreamcast stick. | Defaults added for PX86's control ids. The N64 C buttons sit on the right stick. Any button with an id Studio does not know now still gets a key. | `console/input_map.rs` |
| 4 | The Xbox CPU was only known as `x86`. PX86 calls it `ia32` (`x86` is its instruction set), so scripts and raw codes had no CPU to go to. | `ia32` is accepted. `x86` still works, because XboxEmulator uses it. | `console/consoles.rs`, `console/cheat_formats/xbox.rs` |
| 5 | The list of memory that can be traced was fixed for PS2 and guessed for the rest. | It comes from what the emulator describes. | `console/access_trace.rs` |
| 6 | When the CPU was unknown, scripts and one-time codes were written to the PS2's `ee` memory anyway. | Studio says so and writes nothing. | `console/cds_language.rs`, `console/cheats.rs` |
| 7 | The script bridge (port 8765) only served the PS2's EE. | It serves any console's memory by the names the emulator describes. With no Region it uses the main CPU. | `console/bridge.rs` |
| 8 | Search, snapshots, compare and address history started on `ee-ram` on every console. | They start on the connected console's own main memory. | `console/target.rs`, `scanner.rs`, `snapshots.rs`, `snapshot_views.rs`, `memory_diff.rs` |
| 9 | Code Test Run would try to run PS2 code on any console. | It says it needs a PS2. | `console/test_runner.rs` |
| 10 | The controller pictures for N64 and SNES used ids PX86 does not have (`dpad_up`, `c_up`, `analog_up`), so those controls were not shown. The Xbox picture had no `l3`/`r3`. | The pictures use the described ids. The N64 stick can be dragged. | `packs/n64`, `packs/snes`, `packs/xbox` |
| 11 | No way to start this PX86 for DS or Xbox, and no Genesis, Saturn or Dreamcast at all. | PX86 added to the DS and Xbox packs (after the emulators already there). New packs for the other three. | `packs/nds`, `packs/xbox`, `packs/genesis`, `packs/saturn`, `packs/dreamcast` |

`docs/console-packs.md` was corrected where it described PX86's control ids.

The byte order fix (1) is also in the old `web/` build from before you said that build is obsolete. It can be ignored.

## 2. Fixed in PX86 along the way

- Trace records are sent in larger batches. Studio's gRPC library dropped the connection when each record came as its own small message.
- Every CPU's `code_space` is now a memory space that can be read, disassembled and traced.
- Describe no longer fails before the first PS2 game is loaded.
- Stepping on GB, GBC and GBA no longer fails with "CPU cannot step" while the game waits for an interrupt. The step now waits for it and runs the next instruction. Found by this test on GBA.

## 3. Test results

All on 2026-12-22, with Studio's real code connected to PX86 running without a window.

- Studio compiles with no warnings. Its own tests: 241 passed, 0 failed, 1 skipped (it was already marked to skip).
- **All 14 consoles passed:** connect, pause, registers, memory search, breakpoints on every CPU, step, access traces on the main CPU, and the script bridge (write, scan, put back).
- Every console's main memory is found. Every button and stick PX86 describes has a gamepad input, and every button has a key. The DS touch screen uses the mouse.

**Not tested:** Studio's window itself (clicking through its pages, the controller pictures on screen), starting PX86 from Studio's own Start button, and the changes against Ps2Emulator, NdsEmulator and XboxEmulator.

## 4. Left to integrate

### In PX86

| What | Notes |
|---|---|
| Cheats: List, Add, Remove, SetEnabled | The only 4 of the 73 calls PX86 does not serve. On hold until you want to do them. Until then, sending cheats from Studio to PX86's engine fails. One-time writes work. |
| `ps2debug.v1` Network and Online (7 calls) | Not part of `consoledbg.v1`. Studio's PS2 online pages use them, and only Ps2Emulator serves them. |
| Text assembly for Xbox x86 and the Xbox DSPs | There is no assembler for them in `PX86/Assembly`. Disassembly works. |
| Threads, modules and symbols on cartridge consoles | Those games have no operating system to ask. |
| Watches and traces on N64 SP memory and on DSP program memory | Not supported there. VU watches are left out on purpose. |
| Stepping the SNES main CPU while it waits for an interrupt, or the SuperFX while it is idle | Answers "CPU cannot step". Their clocks do not run while paused. |
| DS internal storage (NAND) | Cannot be swapped while running. |

### In Studio: calls PX86 serves that Studio never makes

| Service | Calls | What Studio would gain |
|---|---|---|
| Target | LoadGame, UnloadGame, SelectSystem, ListSystems | Changing game or console without restarting PX86 |
| Settings | Get, Set, Reset | PX86's settings inside Studio |
| Media | Audio | Game sound in Studio's game view |
| Memory | Watch, Translate | Live memory views without asking again and again; virtual to physical addresses |
| Trace | Coverage | Which code has run |
| Snapshots | List, History | Snapshots the emulator keeps |
| State | List, Delete | A save state list |
| Storage, Expansions | List | Showing what is inserted right now |
| Input | Stream, Release | Lower input overhead; giving the pad back |
| Symbols | Lookup | Finding a symbol by address |

Studio also never asks for execution traces, and never sets a breakpoint's condition, hit count or log text. PX86 supports all of these.

Studio does not use Cheats/SetEnabled either (turning a cheat on and off without resending it), which PX86 does not serve yet.

### In Studio: features that still only work on PS2

- **Your own labels.** They are stored against the `ee` space, so they cannot be added on other consoles.
- **Struct Finder, Hook Wizard, Code Porter and Code Test Run.** They are written for the EE and its memory.
- **Script languages.** Only PS2, DS and Xbox have one, and the compilers belong to Ps2Emulator, NdsEmulator and XboxEmulator.
- **Turning a memory edit into raw codes.** Only PS2, DS and Xbox.
- **Code Hunter.** It names tools from each emulator's own MCP server. PX86 has none.

### In Studio: smaller items

- The trace list offers DSP program memory (GameCube, Xbox), which PX86 refuses with a clear message.
- No controller pictures for GB, GBC, GBA, NES, PS1, GameCube, Genesis, Saturn and Dreamcast.
- Keyboard keys cannot move an analog stick, so N64, GameCube and Dreamcast need a gamepad or dragging the on-screen stick.
