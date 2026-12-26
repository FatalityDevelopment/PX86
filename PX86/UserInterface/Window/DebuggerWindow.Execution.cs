using System;
using System.Collections.Generic;
using System.IO;
using PX86.Grpc;
using V1 = ConsoleDebug.V1;

namespace PX86
{
    // Running, pausing and stepping, why the console stopped, and the instructions beside the registers.
    internal sealed partial class DebuggerWindow
    {
        private bool loaded;
        private V1.PauseInfo? pause;
        private int pauses;
        private ulong codeSelected;
        private bool codeHasSelection;
        private int codeStep = 4;
        private bool codeFixed = true;
        private readonly List<string> processorCode = new();
        private readonly List<int> processorWidths = new(), processorMarkers = new();
        private readonly Dictionary<int, (int Pause, Dictionary<string, string> Before, Dictionary<string, string> Now)> registerStops = new();

        private static GrpcAdapter? Target => GameConsole.ActiveConsole?.Grpc;
        private static int CpuOf(int processor) => Target is { } target ? Cdp.CpuOf(target, processor) : -1;

        // A new stop at an instruction is shown: its processor, at its PC.
        private void UpdateState()
        {
            V1.PauseInfo? now = null;
            try { (loaded, now) = Cdp.RunStateNow(); }
            catch (RpcError) { loaded = false; }
            if (now == pause) return;
            pause = now;
            if (now == null || Target is not { } target) return;
            pauses++;
            if (now.Reason is not (V1.PauseReason.Breakpoint or V1.PauseReason.Watchpoint or V1.PauseReason.Step or V1.PauseReason.RunTo) ||
                edit != Edit.None || menu.Count != 0 || settingsVisible) return;
            int cpu = Array.FindIndex(target.Processors, p => p.Id == now.Cpu);
            if (cpu < 0) return;
            if (group != 2 || processor != target.Processors[cpu].DebugIndex) { ResetView(2); processor = target.Processors[cpu].DebugIndex; }
            processorAssemblyFollowPC = true;
            codeHasSelection = false;
        }

        private string StateText()
        {
            if (!loaded) return "No game is running";
            if (pause == null || Target is not { } target) return "Running";
            string Name(string id) => Array.Find(target.Processors, p => p.Id == id)?.Name ?? "A device";
            string at = pause.Pcs.TryGetValue(pause.Cpu, out ulong pc) ? $"{(uint)pc:X8}" : "";
            string text = pause.Reason switch
            {
                V1.PauseReason.Breakpoint => $"{Name(pause.Cpu)} stopped at breakpoint {at}",
                V1.PauseReason.Watchpoint when pause.Access is { } access =>
                    $"{Name(access.Cpu)} {(access.Write ? "wrote" : "read")} {access.Length} byte{(access.Length == 1 ? "" : "s")} at {Shown(access.Address!):X8}" +
                    (access.Cpu.Length != 0 ? $", PC {(uint)access.Pc:X8}" : ""),
                V1.PauseReason.Step or V1.PauseReason.RunTo => $"{Name(pause.Cpu)} at {at}",
                _ => "Paused"
            };
            return pause.Message.Length == 0 ? text : text + ". " + pause.Message;
        }

        private void PauseOrResume()
        {
            if (GameConsole.ActiveConsole?.DebuggerWindow?.Paused == true) Background(() => Cdp.ChangeRunState(pause: false, default));
            else Background(() => Cdp.ChangeRunState(pause: true, default));
        }

        private static void RestartConsole()
        {
            if (GameConsole.ActiveConsole?.DebuggerWindow?.Paused == true) CrossThreadCMD.SendUI("restart");
            else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
        }

        private static void DumpMemory()
        {
            string console = ConsoleLibrary.GetRegisteredName(GameConsole.ActiveType);
            if (console.Length == 0) return;
            string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console, "MemoryDumps");
            Directory.CreateDirectory(directory);
            CrossThreadCMD.SendGame(CrossThreadCMD.CMD.MemoryDump, Path.Combine(directory, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".bin"));
        }

        // The processor on screen, or the one that stopped last.
        private int StepCpu() => group == 2 ? CpuOf(processor) :
            pause != null && Target is { } target ? Math.Max(0, Array.FindIndex(target.Processors, p => p.Id == pause.Cpu)) : 0;

        private void StepProcessor(V1.StepKind kind)
        {
            int cpu = StepCpu();
            Background(() => Cdp.StepNow(kind, cpu));
        }
        private void AdvanceFrame() => Background(Cdp.AdvanceFrame);
        private void RunToSelected()
        {
            if (group != 2 || !codeHasSelection) { status = "Select an instruction under Processors first."; InvalidateRect(hwnd, IntPtr.Zero, false); return; }
            int cpu = CpuOf(processor);
            ulong address = codeSelected;
            Background(() => Cdp.RunToNow(cpu, address));
        }

        // Bytes of a register dump line up with what was there at the stop before this one.
        private bool RegisterChanged(string name, string value) => pause != null &&
            registerStops.TryGetValue(processor, out var stops) && stops.Before.TryGetValue(name, out string? before) && before != value;

        private void KeepRegisters()
        {
            if (pause == null) return;
            Dictionary<string, string> now = new();
            foreach (var (name, value) in registers) now[name] = value;
            if (!registerStops.TryGetValue(processor, out var stops)) registerStops[processor] = (pauses, now, now);
            else if (stops.Pause != pauses) registerStops[processor] = (pauses, stops.Now, now);
            else registerStops[processor] = (pauses, stops.Before, now);
        }

        private void WriteRegister()
        {
            IConsoleDebugger debugger = GameConsole.ActiveConsole?.DebuggerWindow ?? throw RpcError.Unavailable();
            string name = registers[editRegister].Name, hex = editText;
            int current = processor;
            if (hex.Length == 0 || !Edited(() => debugger.WriteRegister(current, name, hex))) throw RpcError.Unavailable($"{name} cannot be written.");
        }

        // How far apart instructions are, and whether that is always so.
        private void MeasureCode()
        {
            int cpu = CpuOf(processor);
            (codeStep, codeFixed) = (4, true); // a VU's words
            if (cpu < 0 || Target is not { } target) return;
            string isa = target.Isa(cpu);
            int unit = Math.Max(1, GameConsole.ActiveConsole!.DebuggerWindow!.AddressUnit(processor));
            codeFixed = CodeFlow.FixedWidth(isa);
            codeStep = Math.Max(1, (isa == "thumb" ? 2 : target.Processors[cpu].InstructionBytes) / unit);
        }

        private byte[] ReadCode(IConsoleDebugger debugger, ulong address, int length)
        {
            lock (UnifiedMemory.PageLock) { UnifiedMemory.Commit(); return debugger.ReadExecution(processor, address, length); }
        }

        private void RefreshProcessorAssembly(IConsoleDebugger debugger)
        {
            ulong pc = debugger.ExecutionPC(processor);
            processorHasPC = pc != ulong.MaxValue;
            if (!processorHasPC)
            {
                processorAssemblyLines.Clear(); processorAssemblyAddresses.Clear(); processorCode.Clear(); processorWidths.Clear(); processorMarkers.Clear();
                return;
            }
            processorPC = pc;
            MeasureCode();
            if (!processorAssemblyFollowPC && pause == null && !codeHasSelection &&
                Environment.TickCount64 >= processorAssemblyManualScrollUntil) processorAssemblyFollowPC = true;
            if (processorAssemblyFollowPC && !processorAssemblyAddresses.Contains(pc) || processorAssemblyAddress == ulong.MaxValue)
                // Some of what came before it, where instructions have one size.
                processorAssemblyAddress = codeFixed ? pc - Math.Min(pc, 5UL * (uint)codeStep) : pc;
            // VU microcode consists of two distinct 32-bit words per pair.
            // Keep the first read pair-aligned so the lower/upper decoder stays correct.
            bool vu = CpuOf(processor) < 0;
            if (vu) processorAssemblyAddress &= ~7UL;

            bool xboxCpu = GameConsole.ActiveType == Consoles.Xbox && processor == 0;
            int fetch = Math.Min(4096, (AvailableRows + 2) * (xboxCpu ? 15 : 8));
            byte[] data = ReadCode(debugger, processorAssemblyAddress, fetch);
            if (data.Length == 0 && processorAssemblyFollowPC)
            {
                processorAssemblyAddress = vu ? pc & ~7UL : pc;
                data = ReadCode(debugger, processorAssemblyAddress, fetch);
            }
            processorAssemblyLines.Clear(); processorAssemblyAddresses.Clear(); processorCode.Clear(); processorWidths.Clear(); processorMarkers.Clear();
            int unit = Math.Max(1, debugger.AddressUnit(processor));
            for (int pos = 0; pos < data.Length && processorAssemblyLines.Count <= AvailableRows;)
            {
                ulong address = WrapCode(processorAssemblyAddress + (uint)(pos / unit));
                string decoded = debugger.Disassemble(processor, data, pos, (uint)address, out int width);
                int step = Math.Clamp(width, unit, Math.Min(xboxCpu ? 15 : 8, data.Length - pos));
                processorAssemblyAddresses.Add(address);
                processorAssemblyLines.Add($"{(uint)address:X8}  {FormatAssemblyValue(data, pos, step).PadRight(CodeColumn(processor, false) - 11)} {decoded}");
                processorCode.Add(decoded.Trim());
                processorWidths.Add(step);
                processorMarkers.Add(CodeMarker(CpuOf(processor), address));
                pos += step;
            }
        }

        // Where the decoded instruction starts in a line, in characters.
        private static int CodeColumn(int processor, bool memory) =>
            GameConsole.ActiveType == Consoles.Xbox && processor == 0 ? memory ? 41 : 27 : memory ? 29 : 19;

        private ulong WrapCode(ulong address) => GameConsole.ActiveType switch
        {
            Consoles.NES or Consoles.GameBoy or Consoles.GameBoyColor => address & 0xFFFF,
            Consoles.SNES => processorAssemblyAddress & ~0xFFFFUL | address & 0xFFFF,
            Consoles.N64 when processor == 1 => address & 0xFFF,
            _ => address
        };

        // Instructions of several sizes: the one that ends where this one starts, by decoding up to it.
        private static ulong InstructionBefore(IConsoleDebugger debugger, int processor, ulong address, int step, Func<ulong, int, byte[]> read)
        {
            int unit = Math.Max(1, debugger.AddressUnit(processor));
            for (ulong back = Math.Min(address, 32UL); back >= (uint)step; back -= (uint)step)
            {
                byte[] code = read(address - back, (int)back * unit + 16);
                for (ulong at = 0, width; at < back && (int)at * unit < code.Length; at += width)
                {
                    debugger.Disassemble(processor, code, (int)at * unit, (uint)(address - back + at), out int bytes);
                    width = (ulong)Math.Max(1, bytes / unit);
                    if (at + width == back) return address - back + at;
                }
            }
            return address - Math.Min(address, (uint)step);
        }

        private void ScrollCode(int delta)
        {
            if (!processorHasPC || processorAssemblyAddresses.Count == 0 || GameConsole.ActiveConsole?.DebuggerWindow is not { } debugger) return;
            if (codeFixed)
            {
                ulong move = (ulong)Math.Abs(delta) * (uint)codeStep;
                processorAssemblyAddress = WrapCode(delta > 0 ? processorAssemblyAddress - Math.Min(processorAssemblyAddress, move) : processorAssemblyAddress + move);
            }
            else if (delta < 0) processorAssemblyAddress = processorAssemblyAddresses[Math.Min(-delta, processorAssemblyAddresses.Count - 1)];
            else for (; delta > 0; delta--)
                processorAssemblyAddress = InstructionBefore(debugger, processor, processorAssemblyAddress, codeStep, (at, length) => ReadCode(debugger, at, length));
            processorAssemblyFollowPC = false;
            processorAssemblyManualScrollUntil = Environment.TickCount64 + 1500;
            Refresh(true);
        }

        private void SelectCode(ulong address)
        {
            codeSelected = address;
            codeHasSelection = true;
            selectedRegister = -1;
            processorAssemblyFollowPC = false;
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private void MoveCode(int rows)
        {
            if (processorAssemblyAddresses.Count == 0) return;
            if (!codeHasSelection) { SelectCode(processorAssemblyAddresses.Contains(processorPC) ? processorPC : processorAssemblyAddresses[0]); return; }
            int at = processorAssemblyAddresses.IndexOf(codeSelected), last = Math.Min(AvailableRows, processorAssemblyAddresses.Count) - 1;
            if (at < 0 || at + rows < 0 || at + rows > last)
            {
                if (at < 0) { processorAssemblyAddress = codeSelected; at = 0; Refresh(true); }
                ScrollCode(rows < 0 ? Math.Max(1, -(at + rows)) : -Math.Max(1, at + rows - last));
                at = rows < 0 ? 0 : Math.Min(AvailableRows, processorAssemblyAddresses.Count) - 1;
            }
            else at += rows;
            if (at >= 0 && at < processorAssemblyAddresses.Count) SelectCode(processorAssemblyAddresses[at]);
        }

        private void ShowCode(int cpu, ulong address)
        {
            int next = Target!.Processors[cpu].DebugIndex;
            if (group != 2 || processor != next) { ResetView(2); processor = next; }
            processorAssemblyAddress = address;
            SelectCode(address);
            Refresh(true);
        }

        private void PaintProcessorAssembly(IntPtr dc)
        {
            int width = processorPaneLeft - MemoryTextX - 8;
            for (int i = 0; i < processorAssemblyLines.Count && i < AvailableRows; i++)
            {
                int y = RowTop(i), h = RowBottom(i) - y;
                if ((i & 1) == 1) Fill(dc, 12, y, processorPaneLeft - 13, h - 1, surface);
                ulong address = processorAssemblyAddresses[i];
                if (codeHasSelection && address == codeSelected) Fill(dc, MemoryTextX - 2, y, processorPaneLeft - MemoryTextX - 3, h - 1, selected);
                bool current = processorHasPC && address == processorPC;
                if (current) Fill(dc, MemoryTextX - 3, y, 3, h - 1, accent);
                PaintMarker(dc, 17, y, processorMarkers[i]);
                DrawTextLine(dc, processorAssemblyLines[i], MemoryTextX + 2, y, width, h - 1, current ? ColorAccent : ColorText, monoFont);
                Fill(dc, 12, y + h - 1, processorPaneLeft - 13, 1, divider);
            }
        }

        // A line of instructions, under Memory or Processors, turned into a field over its text.
        private Action<byte[]>? writeCode;
        private int codeWidth, codeCpu;
        private ulong codeAddress;

        private void BeginAssemble()
        {
            GrpcAdapter? target = Target;
            string text;
            int row, column, right;
            if (group == 2)
            {
                row = codeHasSelection ? processorAssemblyAddresses.IndexOf(codeSelected) : -1;
                if (row < 0 || row >= AvailableRows) return;
                codeCpu = CpuOf(processor);
                codeAddress = codeSelected; codeWidth = processorWidths[row]; text = processorCode[row];
                (column, right) = (CodeColumn(processor, false), processorPaneLeft - 4);
                writeCode = bytes => { if (!Cdp.WriteCode(codeCpu, codeAddress, bytes)) throw RpcError.Unavailable("This memory cannot be written."); };
            }
            else
            {
                row = cursorSet ? lineOffsets.IndexOf(cursorOffset) : -1;
                if (row < 0 || row >= AvailableRows || viewMode != 0) return;
                var region = regions[memoryRegion];
                uint offset = cursorOffset;
                codeCpu = CpuOf(region.Processor);
                codeAddress = unchecked(region.Start + offset); codeWidth = lineWidths[row]; text = lineCode[row];
                (column, right) = (CodeColumn(region.Processor, true), paintedWidth - ScrollWidth - 6);
                writeCode = bytes => WriteRegion(offset, bytes);
            }
            if (target == null || !Cdp.CanAssemble(target, codeCpu)) { status = "Instructions of this processor cannot be assembled. Edit its bytes."; InvalidateRect(hwnd, IntPtr.Zero, false); return; }
            int x = MemoryTextX + (group == 2 ? 2 : 0) + column * monoWidth - 4;
            BeginEdit(Edit.Assemble, text, x, RowTop(row), right - x, RowHeight - 1, false, 256);
        }

        private void WriteInstruction()
        {
            GrpcAdapter target = Target ?? throw RpcError.Unavailable();
            byte[] code = Cdp.AssembleOne(target, codeCpu, editText, codeAddress);
            // A shorter one leaves no half of the old one behind.
            if (code.Length < codeWidth && Nop(target) is { } nop)
                while (code.Length + nop.Length <= codeWidth) code = [.. code, .. nop];
            writeCode!(code);
            if (group == 0) MoveCursor(1, false); else MoveCode(1);
        }

        private byte[]? Nop(GrpcAdapter target)
        {
            try { return Cdp.AssembleOne(target, codeCpu, "nop", codeAddress); }
            catch (RpcError) { return null; }
        }

        private void EraseInstruction()
        {
            BeginAssemble();
            if (edit != Edit.Assemble) return;
            edit = Edit.None;
            Attempt(() =>
            {
                byte[] nop = Nop(Target!) ?? throw RpcError.Unavailable("This processor has no nop.");
                byte[] code = [];
                while (code.Length + nop.Length <= codeWidth) code = [.. code, .. nop];
                if (code.Length != codeWidth) throw RpcError.Unavailable("A nop does not fit there.");
                writeCode!(code);
            });
            Refresh(true);
        }

        private void CodeMenu(int x, int y)
        {
            int row = RowAt(y);
            if (row >= processorAssemblyAddresses.Count) return;
            SelectCode(processorAssemblyAddresses[row]);
            int cpu = CpuOf(processor);
            ulong address = codeSelected;
            List<(string, Action, bool)> items = new();
            if (cpu >= 0)
            {
                items.Add((processorMarkers[row] is 0 or 3 ? "Set breakpoint" : "Remove breakpoint", ToggleSelected, false));
                items.Add(("Run to here", RunToSelected, false));
                items.Add(("Continue from here", () => { if (Attempt(() => Cdp.WritePc(cpu, address))) { processorAssemblyFollowPC = true; Refresh(true); } }, false));
                items.Add(("Assemble", BeginAssemble, false));
                items.Add(("Replace with nop", EraseInstruction, false));
                items.Add(("Show in memory", () => Attempt(() => ShowSpace(cpu, address, true)), false));
            }
            items.Add(("Copy instruction", () => CopyText(processorAssemblyLines[row]), false));
            items.Add(("Copy address", () => CopyText($"{(uint)address:X8}"), false));
            items.Add(("Go to PC", () => { codeHasSelection = false; processorAssemblyFollowPC = true; Refresh(true); }, false));
            items.Add(("Go to address", GoTo, false));
            OpenMenu(items, x, y);
        }
    }
}
