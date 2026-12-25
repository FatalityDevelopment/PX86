# Remote debugging over gRPC

PX86 serves the [Console Debug Protocol v1](Proto/consoledbg/v1) over unencrypted HTTP/2, on the loopback address only. It is off by default.

## Turning it on

| Method | Use |
| --- | --- |
| **Settings → Debugging → gRPC Socket** | Always on, port `28011` unless changed |
| `-cdp <port>` or `-grpc-port <port>` | On for one run. `0` picks a free port |
| `PX86_GRPC_PORT` | The same, as an environment variable |
| `-cdp-port-file <path>` | Writes the port in use to a file, as JSON |
| `-noui` | Runs without a window and turns the server on |

With `-noui` alone, PX86 waits for a client. Add `-console` and `-game` to start a game:

```powershell
PX86.exe -noui -console ps2 -game "D:\Games\game.iso" -grpc-port 28011
```

## Connecting

1. Connect to `127.0.0.1:28011` and call `consoledbg.v1.Target/Hello` with version `1.0`.
2. Call `Target/Describe` for the processors, registers, memory spaces and controllers of the running console. Its capabilities say what that console supports.
3. Call `Session/Status` for the run state, or subscribe to `Session/Events`.

## Services

| Service | Purpose |
| --- | --- |
| `Target`, `Session`, `Execution` | Select a system, load games, pause, resume, step, reset |
| `Breakpoints`, `Memory`, `Registers`, `Code` | Breakpoints and memory watches, reading and writing, assembling and disassembling |
| `Cheats` | Giving codes to the console's cheat engine, turning them on and off |
| `Trace`, `Search`, `Snapshots` | Recording what the console executes and accesses, searching and comparing memory |
| `Symbols`, `Modules`, `Threads` | What the game has loaded, where the console supports it |
| `State`, `Storage`, `Expansions`, `Settings` | Save states, discs and memory cards, console settings |
| `Media`, `Input` | Screenshots, frames, sound and controller input |

The [PX86 extension](Proto/px86.proto) adds audio mute, the frame limiter, the frame rate, controller state and disc information.

## Notes

- Methods that PX86 or the current console does not support return `UNIMPLEMENTED`.
- Cheats are applied once every vblank, together with the game's own patches, and last until another game starts. They never change the patch file. `Describe.cheat_formats` lists the formats: `raw` everywhere, `ps2-raw` on PlayStation 2 and `xbox-raw` on Xbox. A blank line separates cheats sent as one. Timer codes (type B, and C in `xbox-raw`) are refused.
- Memory and registers can be written while the console runs: the change is made between two slices and is there when the answer comes. Stepping and frame advance need a pause.
- Register values are little-endian. Memory reads keep the console's byte order.
