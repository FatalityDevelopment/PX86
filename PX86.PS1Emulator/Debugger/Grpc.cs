using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;
using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator.Debugger;

public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "ps1";
    public override string Name => "PlayStation";
    public override Processor[] Processors { get; } =
    [
        new("cpu", "R3000A", "mips-r3000", 32,
        [
            .. Mips(32), new("pc", 32, 32, Group: "special"), new("hi", 32, 33, Group: "special"), new("lo", 32, 34, Group: "special"),
            .. Bank("cop0_", 16, 32, 1, "cop0"), .. Bank("gte_d", 32, 32, 2, "gte"), .. Bank("gte_c", 32, 32, 3, "gte")
        ], InstructionBytes: 4)
    ];

    public override (string Console, (string Name, string Key, string? Enable)[] Files) Firmware =>
        (PX86.Menus.ConsoleSettings.Playstation1.Console, [("bios", "bios_file", "use_bios")]);
    public override bool InstallsBreakpoints => true;
    public override int BreakpointCpu
    {
        get
        {
            var cpu = backend.cpu;
            return backend.DebuggerWindow.Paused && cpu != null && cpu.runState != null && cpu.BreakpointResume != null &&
                cpu.BreakpointResume == cpu.Breakpoints + cpu.runState->GlobalIndex ? 0 : -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    public override MemorySpace[] Spaces { get; } =
        [new("cpu", 0, 1UL << 32, true), new("ram", 0, RAM.SIZE_RAM, true, 0, false), new("bios", 0, RAM.SIZE_ROM0, false, 0x1FC00000, false),
         new("scratchpad", 0, RAM.SIZE_SCRATCHPAD, true, 0x1F800000, false)];
    // By space; the memory watches' backings (MemoryWatches.Main...) are in another order.
    private static class SpaceTable // Apart, so that it is read once the memory exists.
    {
        internal static readonly IntPtr[] Memory = [0, (IntPtr)RAM.MainRAM, (IntPtr)RAM.ROM0, (IntPtr)RAM.SCRATCHPAD];
    }
    private static readonly int[] SpaceBacking = [-1, MemoryWatches.Main, MemoryWatches.Bios, MemoryWatches.Scratchpad];
    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        if ((uint)space >= (uint)SpaceTable.Memory.Length || SpaceTable.Memory[space] == 0) return false;
        ulong size = Spaces[space].Size;
        if (offset > size || (ulong)destination.Length > size - offset) return false;
        new ReadOnlySpan<byte>((byte*)SpaceTable.Memory[space] + offset, destination.Length).CopyTo(destination);
        return true;
    }
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space == 1 ? 0 : space == 3 ? 1 : -1, offset);

    // Through the page table: every segment and mirror. Device registers are in no space.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = 0;
        offset = 0;
        if (processor != 0 || backend.cpu?.tlb == null) return false;
        ref var entry = ref backend.cpu.tlb.table[address >> 12];
        uint at = address - entry.vBase;
        if (entry.mem8 == null || entry.ramType == PX86.PS1Emulator.Memory.TLB.RAM_TYPE_HW || at >= entry.size ||
            write && entry.ramType == PX86.PS1Emulator.Memory.TLB.RAM_TYPE_ROM) return false;
        space = Array.IndexOf(SpaceTable.Memory, (IntPtr)entry.mem8);
        offset = at;
        return space > 0;
    }
    public override bool TryReadBlock(uint address, Span<byte> destination)
    {
        for (int done = 0; done < destination.Length;)
        {
            uint at = address + (uint)done;
            int part = Math.Min(destination.Length - done, 0x1000 - (int)(at & 0xFFF));
            if (at < address || !Translate(0, at, false, out int space, out ulong offset) || !ReadPhysical(space, offset, destination.Slice(done, part))) return false;
            done += part;
        }
        return true;
    }
    // The scratchpad too, though no code runs there.
    public override bool Write(uint address, byte[] data) =>
        address >= 0x1F800000 && address + (uint)data.Length <= 0x1F800000 + RAM.SIZE_SCRATCHPAD
            ? backend.DebuggerWindow!.WriteMemory(1, address - 0x1F800000, data) : base.Write(address, data);

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        var cpu = backend.cpu;
        if (processor != 0 || cpu == null || cpu.runState == null || writing && !backend.DebuggerWindow!.Paused && !EmulationThread.Serving) return false;
        uint value = writing ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
        int index = reg.Index;
        switch (reg.Bank)
        {
            case 0 when index < 32:
                if (writing && index == 0) return false;
                if (writing) cpu.GPr[index].u32 = value;
                else value = cpu.GPr[index].u32;
                break;
            case 0 when index == 32:
                // The window's own edit: an address no memory answers at is refused.
                if (writing) return backend.DebuggerWindow!.WriteRegister(0, "pc", value.ToString("X8"));
                value = (uint)cpu.Position;
                break;
            case 0:
                if (writing) cpu.HIloSA[index - 33].u32 = value;
                else value = cpu.HIloSA[index - 33].u32;
                break;
            case 1:
                if (writing) cpu.CPr[index] = value;
                else value = cpu.CPr[index];
                break;
            case 2:
                if (writing) cpu.gte.WriteData(index, value);
                else value = cpu.gte.ReadData(index);
                break;
            default:
                if (writing) cpu.gte.WriteControl(index, value);
                else value = cpu.gte.Control[index];
                break;
        }
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    // The pads of the two ports, on top of what the user holds. The sticks reach a game while the
    // pad is in analog mode.
    public override int Ports => 2;
    public override string Device => "dualshock";
    public override Control[] Controls { get; } =
    [
        new("select"), new("l3"), new("r3"), new("start"), new("up"), new("right"), new("down"), new("left"),
        new("l2"), new("r2"), new("l1"), new("r1"), new("triangle"), new("circle"), new("cross"), new("square"),
        new("r-stick-x", true), new("r-stick-y", true), new("l-stick-x", true), new("l-stick-y", true)
    ];
    public override bool Connected(int port) => (uint)port < 2 && backend.hw?.sio.PadConnected(port) == true;
    public override bool ReadInput(int port, Span<byte> values)
    {
        if (!Connected(port)) return false;
        var (buttons, sticks) = backend.hw.sio.ReadPad(port);
        for (int i = 0; i < 16; i++) values[i] = (buttons & (1 << i)) != 0 ? (byte)255 : (byte)0;
        for (int i = 0; i < 4; i++) values[16 + i] = (byte)(sticks >> (i * 8));
        return true;
    }
    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if (!Connected(port)) return false;
        ushort pressed = 0;
        uint sticks = 0, stickMask = 0;
        for (int i = 0; i < 16; i++) if (values[i] != 0) pressed |= (ushort)(1 << i);
        for (int i = 0; i < 4; i++)
        {
            sticks |= (uint)values[16 + i] << (i * 8);
            if ((mask & (1u << (16 + i))) != 0) stickMask |= 0xFFu << (i * 8);
        }
        backend.hw.sio.InjectPad(port, release ? (ushort)0 : (ushort)mask, pressed, release ? 0 : stickMask, sticks);
        return true;
    }

    public override ulong PhysicalKey(int processor, uint address)
    {
        uint bAddr = 0, pAddr = 0;
        uint* backing = null;
        if (processor != 0 || backend.cpu == null || backend.cpu.tlb.TranslateAddress(address, ref bAddr, ref pAddr, ref backing) != 0)
            return 0;
        return backing == RAM.MainRAM ? (2UL << 32) | pAddr : backing == RAM.ROM0 ? (3UL << 32) | pAddr : 0;
    }

    public override bool Running => backend.running;
    public override bool SupportsGameplayControls => true;
    public override string Title => System.IO.Path.GetFileNameWithoutExtension(backend.gameFile);
    public override string GamePath => backend.gameFile;
    public override string StatePath(int slot) =>
        backend.gameFile.Length == 0 ? "" : PX86.SidePanel.StateSlotPath(PX86.Menus.ConsoleSettings.Playstation1.Console, backend.gameFile, slot);
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;

    // Memory watches: by CPU address (through its page table: every segment and mirror of RAM,
    // the scratchpad and the BIOS) or by offset in one of them; watched on every alias.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        if (length == 0 || address + length > 1UL << 32) return false;
        List<MemoryWatches.Range> ranges = new();
        void Add(int backing, uint offset, uint bytes, ulong at)
        {
            if (ranges.Count != 0 && ranges[^1].Backing == backing && ranges[^1].Offset + ranges[^1].Length == offset)
                ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + bytes };
            else ranges.Add(new(backing, offset, bytes, at));
        }
        switch (space)
        {
            case 0:
                for (ulong at = address, end = address + length; at < end;)
                {
                    ulong next = Math.Min((at | 0xFFF) + 1, end);
                    if (!Translate(0, (uint)at, false, out int mapped, out ulong offset)) return false;
                    Add(SpaceBacking[mapped], (uint)offset, (uint)Math.Min(next - at, Spaces[mapped].Size - offset), at);
                    at = next;
                }
                break;
            default:
                if ((uint)space >= (uint)SpaceBacking.Length || address + length > Spaces[space].Size) return false;
                Add(SpaceBacking[space], (uint)address, (uint)length, address);
                break;
        }
        return MemoryWatches.Add(new(id, space, address, length, read, write, ranges.ToArray()));
    }
    public override bool RemoveWatch(ulong id) => MemoryWatches.Remove(id);
    public override (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() =>
        MemoryWatches.Snapshot().Select(w => (w.Id, w.Space, w.Address, w.Length, w.Read, w.Write)).ToArray();
    public override bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value) => MemoryWatches.HitValue(value);
    public override bool SupportsTrace(int processor) => processor == 0;
    public override void TraceExecution(int processor, bool on) => backend.cpu?.SetTracing(on);
    public override bool SupportsStep => true;
    public override bool Step(int processor) => Debugger.CpuStep(processor);

    public override bool SupportsStack => true;
    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor != 0 || backend.cpu == null) return false;
        backend.cpu.StackTrace(frames);
        return true;
    }
}
