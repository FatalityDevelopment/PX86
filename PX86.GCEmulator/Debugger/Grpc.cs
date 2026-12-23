using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using PX86.Grpc;
using PX86.GCEmulator.Memory;
using SI = PX86.GCEmulator.HWController.SI;

namespace PX86.GCEmulator.Debugger;

// The Console Debug Protocol view of the machine: the Gekko (registers, breakpoints, its
// effective address space), the memories it executes from, the four controller ports and the
// save-state slots. Built on the debugger window's services.
public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "gc";
    public override string Name => "GameCube";

    public override Processor[] Processors { get; } =
    [
        new("gekko", "Gekko", "ppc-750cl", 32,
        [
            .. Bank("r", 32, 32), new("pc", 32, -1, Group: "special"), new("cr", 32, -2, Group: "special"),
            new("msr", 32, -3, Group: "system", Writable: false),
            new("lr", 32, Gekko.Gekko.LR, 1, "special"), new("ctr", 32, Gekko.Gekko.CTR, 1, "special"),
            new("xer", 32, Gekko.Gekko.XER, 1, "special"), new("srr0", 32, Gekko.Gekko.SRR0, 1, "system"),
            new("srr1", 32, Gekko.Gekko.SRR1, 1, "system"), new("dec", 32, Gekko.Gekko.DEC, 1, "system")
        ], 0, true, 4),
        // Word-addressed: its addresses count 16-bit words (IRAM 0x0000, IROM 0x8000).
        new("dsp", "DSP", "gc-dsp", 16, DspRegisters(), 1, true, 2)
    ];

    private static Register[] DspRegisters()
    {
        Register[] registers = new Register[DSP.DSP.RegisterNames.Length + 1];
        registers[0] = new("pc", 16, -1, Group: "special");
        for (int i = 0; i < DSP.DSP.RegisterNames.Length; i++)
            registers[i + 1] = new(DSP.DSP.RegisterNames[i], 16, i, Writable: i is < 12 or > 15);
        return registers;
    }

    // The Gekko's effective addresses (through its translation), then each memory by offset.
    public override MemorySpace[] Spaces { get; } =
    [
        new("gekko", 0, 1UL << 32, true),
        new("main-ram", 0, RAM.SIZE_MAIN_RAM, true, 0x80000000, false),
        new("ipl", 0, RAM.SIZE_IPL, false, 0xFFF00000, false),
        new("locked-cache", 0, RAM.SIZE_LOCKED_CACHE, true, 0xE0000000, false),
        // DSP memories by byte offset (two per word). No CPU owns them as its code space: the
        // DSP's code is read by its word addresses (ExecutesFrom names who breaks on them).
        new("dsp-iram", -1, RAM.SIZE_DSP_IRAM, true, 0, false),
        new("dsp-irom", -1, RAM.SIZE_DSP_IROM, false, 0, false),
        new("dsp-dram", -1, RAM.SIZE_DSP_DRAM, true, 0, false)
    ];

    public override bool ExecutesFrom(int processor, int space) =>
        processor == 1 ? space is 4 or 5 : base.ExecutesFrom(processor, space);

    // Memory watches: by Gekko effective address (each page through its data translation as it
    // stands) or by main RAM offset; watched on every alias of those bytes, for the Gekko and
    // the devices. DSP-internal memory has none.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        var cpu = backend.gekko;
        if (cpu?.tlb == null || length == 0 || address + length > 1UL << 32) return false;
        List<MemoryWatches.Range> ranges = new();
        void Add(uint offset, uint bytes, ulong at)
        {
            if (ranges.Count != 0 && ranges[^1].Offset + ranges[^1].Length == offset)
                ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + bytes };
            else ranges.Add(new(offset, bytes, at));
        }
        switch (space)
        {
            case 0:
                // The translation leaves the guest's exception state as it was.
                uint dar = cpu.SPr[Gekko.Gekko.DAR], dsisr = cpu.SPr[Gekko.Gekko.DSISR], cause = cpu.runState->ExceptionCause;
                bool mapped = true;
                for (ulong at = address, end = address + length; at < end && mapped;)
                {
                    ulong next = Math.Min((at | 0xFFF) + 1, end);
                    mapped = cpu.tlb.Translate((uint)at, false, false, out TLB.MapEntry entry, out uint offset) == 0 &&
                        entry.backingIndex == 0 && entry.ramType != TLB.RAM_TYPE_HW && offset < RAM.SIZE_MAIN_RAM;
                    if (mapped) Add(offset, (uint)(next - at), at);
                    at = next;
                }
                cpu.SPr[Gekko.Gekko.DAR] = dar; cpu.SPr[Gekko.Gekko.DSISR] = dsisr; cpu.runState->ExceptionCause = cause;
                if (!mapped) return false;
                break;
            case 1:
                if (address + length > RAM.SIZE_MAIN_RAM) return false;
                Add((uint)address, (uint)length, address);
                break;
            default: return false;
        }
        return MemoryWatches.Add(new(id, space, address, length, read, write, ranges.ToArray()));
    }
    public override bool RemoveWatch(ulong id) => MemoryWatches.Remove(id);
    public override (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() =>
        MemoryWatches.Snapshot().Select(w => (w.Id, w.Space, w.Address, w.Length, w.Read, w.Write)).ToArray();
    public override bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        if (MemoryWatches.Hit(out _, out _, out _, out bool store, out _) && !MemoryWatches.Whole)
        {
            Span<byte> bytes = stackalloc byte[128];
            int count = AccessBytes(backend.gekko, store, bytes, out uint target);
            MemoryWatches.MakeWhole(target, count);
        }
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }

    public override (string Console, (string Name, string Key, string? Enable)[] Files) Firmware =>
        ("GameCube", [("ipl", "ipl_file", "use_bios"), ("dsp-rom", "dsp_rom_file", "use_bios"), ("dsp-coef", "dsp_coef_file", "use_bios")]);
    public override bool InstallsBreakpoints => true;
    public override int BreakpointCpu
    {
        get
        {
            var dsp = backend.dsp;
            if (backend.paused && dsp != null && dsp.BreakpointResume != null && dsp.BreakpointResume == dsp.BreakpointAt(dsp.PC)) return 1;
            var cpu = backend.gekko;
            if (!backend.paused || cpu == null || cpu.BreakpointResume == null) return -1;
            int index = cpu.BreakpointIndex(cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2));
            return index >= 0 && cpu.BreakpointResume == cpu.Breakpoints + index ? 0 : -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    // The memory offset an effective address fetches now (the breakpoint index is the word's
    // index over main RAM, the IPL and the locked cache in that order).
    public override ulong PhysicalKey(int processor, uint address)
    {
        if (processor == 1)
            return backend.dsp == null || backend.dsp.BreakpointAt(address) == null ? 0
                : address < 0x8000 ? (5UL << 32) | (address << 1) : (6UL << 32) | ((address - 0x8000) << 1);
        if (processor != 0 || backend.gekko == null) return 0;
        int index = backend.gekko.BreakpointIndex(address);
        if (index < 0) return 0;
        uint offset = (uint)index << 2;
        return offset < RAM.SIZE_MAIN_RAM ? (2UL << 32) | offset
            : offset < RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL ? (3UL << 32) | (offset - RAM.SIZE_MAIN_RAM)
            : (4UL << 32) | (offset - RAM.SIZE_MAIN_RAM - RAM.SIZE_IPL);
    }

    public override bool Running => backend.running;
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public override bool SupportsStack => true;
    public override string Title => System.IO.Path.GetFileNameWithoutExtension(backend.gameFile);
    public override string GamePath => backend.gameFile;
    // A slot's file whether or not it was saved yet (GetSlotPath names only existing ones).
    public override string StatePath(int slot)
    {
        string directory = SaveStates.SaveState.StateDirectory(backend.gameFile);
        return directory.Length == 0 || (uint)slot >= 10 ? "" : System.IO.Path.Combine(directory, $"Slot{slot}.sav");
    }
    public override bool Step(int processor) => Debugger.CpuStep(processor);

    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor == 1 && backend.dsp != null)
        {
            backend.dsp.StackTrace(frames);
            return true;
        }
        if (processor != 0 || backend.gekko == null) return false;
        backend.gekko.StackTrace(frames);
        return true;
    }

    // Executable memory by effective address; never a device register.
    public override byte[] Read(uint address, byte length)
    {
        byte[] data = backend.DebuggerWindow.ReadExecution(0, address, length);
        return data.Length == length ? data : [];
    }

    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space switch { 1 => 0, 3 => 2, 4 => 3, 6 => 5, _ => -1 }, offset);
    public override bool Write(uint address, byte[] data)
    {
        int index = backend.gekko?.BreakpointIndex(address & ~3u) ?? -1;
        if (index < 0) return false;
        uint offset = ((uint)index << 2) | (address & 3);
        if (offset < RAM.SIZE_MAIN_RAM) return backend.DebuggerWindow.WriteMemory(0, offset, data);
        if (offset >= RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL)
            return backend.DebuggerWindow.WriteMemory(2, offset - RAM.SIZE_MAIN_RAM - RAM.SIZE_IPL, data);
        return false;
    }

    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        if (Program.DspRegion(space - 1) is { } words)
        {
            if (offset > (ulong)words.Length * 2 || (ulong)destination.Length > (ulong)words.Length * 2 - offset) return false;
            for (int i = 0; i < destination.Length; i++)
            {
                ulong at = offset + (ulong)i;
                destination[i] = (byte)(words[at >> 1] >> ((at & 1) == 0 ? 8 : 0));
            }
            return true;
        }
        byte* memory = (byte*)Program.DebugRegion(space - 1, out uint size);
        if (memory == null || offset > size || (ulong)destination.Length > size - offset) return false;
        for (int i = 0; i < destination.Length; i++) destination[i] = memory[(offset + (ulong)i) ^ 3];
        return true;
    }

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        if (processor == 1)
        {
            var dsp = backend.dsp;
            if (dsp == null) return false;
            if (writing)
                return backend.DebuggerWindow.WriteRegister(1, reg.Id,
                    ((ushort)BinaryPrimitives.ReadUInt64LittleEndian(bytes)).ToString("X4", CultureInfo.InvariantCulture));
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, reg.Index == -1 ? dsp.PC : dsp.R[reg.Index]);
            return true;
        }
        var cpu = backend.gekko;
        if (processor != 0 || cpu == null) return false;
        if (writing)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            return backend.DebuggerWindow.WriteRegister(0, reg.Id, value.ToString("X8", CultureInfo.InvariantCulture));
        }
        uint read = reg.Bank == 1 ? cpu.SPr[reg.Index] : reg.Index switch
        {
            -1 => cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2), -2 => *cpu.CR, -3 => *cpu.MSR,
            _ => cpu.GPr[reg.Index].u32
        };
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, read);
        return true;
    }

    // Four controllers: the buttons, then both sticks (128 centred) and the analog triggers
    // (their digital switches close near full travel), as fields of the SI report.
    private static readonly ulong[] ButtonBits = [0x0100, 0x0200, 0x0400, 0x0800, 0x0010, 0x1000, 0x0008, 0x0004, 0x0001, 0x0002];
    private static readonly int[] FieldShift = [40, 32, 24, 16, 8, 0];
    public override int Ports => 4;
    public override Control[] Controls { get; } =
    [
        new("a"), new("b"), new("x"), new("y"), new("z"), new("start"), new("up"), new("down"), new("left"), new("right"),
        new("stick_x", true), new("stick_y", true), new("c_x", true), new("c_y", true), new("l", Trigger: true), new("r", Trigger: true)
    ];
    public override string Device => "gc-controller";
    public override bool Connected(int port) => (uint)port < 4 && SI.Controllers[port].Connected;

    public override bool ReadInput(int port, Span<byte> values)
    {
        if (!Connected(port)) return false;
        var controller = SI.Controllers[port];
        ulong input = unchecked((ulong)System.Threading.Volatile.Read(ref controller.State));
        ulong mask = unchecked((ulong)controller.InjectedMask);
        input = (input & ~mask) | (unchecked((ulong)controller.InjectedValue) & mask);
        for (int i = 0; i < ButtonBits.Length; i++) values[i] = (input & (ButtonBits[i] << 48)) != 0 ? (byte)255 : (byte)0;
        for (int i = 0; i < FieldShift.Length; i++) values[10 + i] = Screen(i, (byte)(input >> FieldShift[i]));
        return true;
    }

    // The sticks report up as positive; axes here have down positive, on every console.
    private static byte Screen(int field, byte value) => field is 1 or 3 ? (byte)Math.Min(255, 256 - value) : value;

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if ((uint)port >= 4) return false;
        ulong bits = 0, value = 0;
        if (!release)
        {
            for (int i = 0; i < ButtonBits.Length && i < values.Length; i++)
                if ((mask & (1u << i)) != 0)
                {
                    bits |= ButtonBits[i] << 48;
                    if (values[i] != 0) value |= ButtonBits[i] << 48;
                }
            for (int i = 0; i < FieldShift.Length && 10 + i < values.Length; i++)
                if ((mask & (1u << (10 + i))) != 0)
                {
                    bits |= 0xFFUL << FieldShift[i];
                    value |= (ulong)Screen(i, values[10 + i]) << FieldShift[i];
                    // The digital L (0x40) and R (0x20) switches follow their triggers.
                    if (i >= 4)
                    {
                        ulong digital = (i == 4 ? 0x40UL : 0x20UL) << 48;
                        bits |= digital;
                        if (values[10 + i] >= 242) value |= digital;
                    }
                }
        }
        var controller = SI.Controllers[port];
        System.Threading.Interlocked.Exchange(ref controller.InjectedValue, unchecked((long)value));
        System.Threading.Interlocked.Exchange(ref controller.InjectedMask, unchecked((long)bits));
        return true;
    }
}
