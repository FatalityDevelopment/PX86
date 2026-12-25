using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PX86.Grpc;
using XidController = PX86.XBOXEmulator.HWController.XidController;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.Debugger;

// The Console Debug Protocol view of the machine: the IA-32 CPU (breakpoints, registers, its
// linear address space), the audio DSPs' program memories, the four controller ports and the
// save-state slots. Built on the debugger window's services.
public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "xbox";
    public override string[] CheatFormats => ["xbox-raw", "raw"];
    public override string Name => "Xbox";

    public override Processor[] Processors { get; } =
    [
        new("ia32", "Pentium III", "x86", 32,
        [
            .. Enumerable_Range8(),
            new("pc", 32, -1, Group: "special"), new("eip", 32, -2, Group: "special"), new("eflags", 32, -3, Group: "special"),
            new("cr0", 32, -4, Group: "system", Writable: false), new("cr2", 32, -5, Group: "system", Writable: false),
            new("cr3", 32, -6, Group: "system", Writable: false), new("cr4", 32, -7, Group: "system", Writable: false)
        ], 0, false, 1),
        new("gp-dsp", "GP DSP", "dsp56300", 24, DspRegisters(), 1, false, 4),
        new("ep-dsp", "EP DSP", "dsp56300", 24, DspRegisters(), 2, false, 4)
    ];

    // A DSP's registers by their index in its register file; pc is the debugger's byte address
    // (P word x 4); the accumulators read as 56 bits. The stack and loop registers move with
    // their hardware and are read-only here.
    private static Register[] DspRegisters()
    {
        List<Register> registers = [new("pc", 32, -1, Group: "special")];
        for (uint i = 0; i < 64; i++)
        {
            if (!PX86.DSP56300.IsRegister(i) || i is PX86.DSP56300.A or PX86.DSP56300.B or PX86.DSP56300.SSH or PX86.DSP56300.SSL) continue;
            bool writable = i is not (PX86.DSP56300.SP or PX86.DSP56300.SC or PX86.DSP56300.SR or PX86.DSP56300.OMR or PX86.DSP56300.LA or PX86.DSP56300.LC);
            registers.Add(new(PX86.DSP56300.RegisterName(i).ToLowerInvariant(), 24, (int)i, Writable: writable));
        }
        registers.Add(new("a", 56, -2, Group: "accumulator", Writable: false));
        registers.Add(new("b", 56, -3, Group: "accumulator", Writable: false));
        return registers.ToArray();
    }

    private static Register[] Enumerable_Range8()
    {
        var registers = new Register[8];
        for (int i = 0; i < 8; i++)
            registers[i] = new Register(PX86.x86ia32.GetRegStr(i), 32, i, Alias: i == 4 ? "sp" : null);
        return registers;
    }

    // The CPU's linear space (through the guest page tables), then main RAM and the flash by
    // physical offset, then each DSP's program memory (24-bit words in 32-bit slots).
    public override MemorySpace[] Spaces { get; } =
    [
        new("ia32", 0, 1UL << 32, true),
        new("nv2a-pramin", 0, 0x100000, false, 0xFD700000, false),
        new("ram", 0, RAM.SIZE_RAM, true, 0, false),
        new("flash", 0, RAM.FLASH_SIZE, false, RAM.FLASH_BASE, false),
        new("gp-p", 1, 4096 * 4, true, 0, false),
        new("ep-p", 2, 4096 * 4, true, 0, false)
    ];

    // Memory watches: by linear address (ia32: each page through the page tables as they
    // stand) or by main RAM offset; watched for every access to those physical bytes.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        if (!backend.initialized || length == 0 || address + length > 1UL << 32) return false;
        List<MemoryWatches.Range> ranges = new();
        if (space == 2)
        {
            if (address + length > RAM.SIZE_RAM) return false;
            ranges.Add(new((uint)address, (uint)length, address));
        }
        else if (space == 0)
        {
            for (ulong at = address, end = address + length; at < end;)
            {
                ulong next = Math.Min((at | 0xFFF) + 1, end);
                if (!backend.cpu.BreakpointPhysical((uint)at, out uint physical) || (physical >= RAM.RAM_APERTURE && physical - 0xF0000000u >= 0x08000000u)) return false;
                physical &= RAM.RAM_MASK;
                if (ranges.Count != 0 && ranges[^1].Physical + ranges[^1].Length == physical)
                    ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + (uint)(next - at) };
                else ranges.Add(new(physical, (uint)(next - at), at));
                at = next;
            }
        }
        else return false;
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

    public override (string Console, (string Name, string Key, string? Enable)[] Files) Firmware =>
        (PX86.Menus.ConsoleSettings.Xbox.Console, [("bios", "bios_file", null), ("mcpx", "mcpx_rom_file", null)]);
    public override bool InstallsBreakpoints => true;
    public override int BreakpointCpu
    {
        get
        {
            if (!backend.paused || !backend.initialized) return -1;
            for (int unit = 1; unit <= 2; unit++)
            {
                var dsp = unit == 1 ? backend.hw.apu.gp : backend.hw.apu.ep;
                if (dsp.BreakpointResume != null && dsp.BreakpointResume == dsp.BreakpointAt(dsp.GlobalIndex)) return unit;
            }
            var cpu = backend.cpu;
            return cpu.BreakpointResume != null && cpu.BreakpointPhysical(cpu.PC, out uint physical) &&
                cpu.BreakpointResume == cpu.BreakpointAt(physical) ? 0 : -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(backend, processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(backend, processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(backend, processor);
    public override ulong PhysicalKey(int processor, uint address)
    {
        if (processor is 1 or 2)
            return backend.initialized && (address & 3) == 0 && address / 4 < 4096 ? ((ulong)(processor + 4) << 32) | address : 0;
        if (processor != 0 || !backend.initialized || !backend.cpu.BreakpointPhysical(address, out uint physical)) return 0;
        return physical < RAM.SIZE_RAM ? (3UL << 32) | physical
            : physical >= RAM.FLASH_BASE ? (4UL << 32) | (physical - RAM.FLASH_BASE) : 0;
    }

    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
    public override bool Running => backend.running;
    public override bool SupportsStep => true;
    public override bool Step(int processor) =>
        processor == 0 ? Debugger.CpuStep(backend, processor) : Debugger.DspStep(backend, processor);
    public override bool SupportsGameplayControls => true;
    public override bool SupportsStack => true;
    public override string Title => backend.mountedDiscPath.Length == 0 ? "Dashboard" : backend.gameTitle;
    public override string GamePath => backend.mountedDiscPath;
    public override string StatePath(int slot) =>
        PX86.SidePanel.StateSlotPath(PX86.Menus.ConsoleSettings.Xbox.Console, backend.mountedDiscPath, slot);

    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (!backend.initialized) return false;
        if (processor is 1 or 2)
        {
            (processor == 1 ? backend.hw.apu.gp : backend.hw.apu.ep).StackTrace(frames);
            return true;
        }
        if (processor != 0) return false;
        backend.cpu.StackTrace(frames);
        return true;
    }

    public override byte[] Read(uint address, byte length)
    {
        if (!backend.initialized || length is not (1 or 2 or 4 or 8)) return [];
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            if (backend.cpu.memory.ReadDebug(unchecked(address + (uint)i), out data[i]) < 0) return [];
        return data;
    }

    // Main RAM writes go through the window (page tables may change; cached translations go).
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space switch { 2 => 0, 4 => 2, 5 => 5, _ => -1 }, offset);
    public override bool Write(uint address, byte[] data)
    {
        if (!backend.initialized || !backend.cpu.BreakpointPhysical(address, out uint physical) ||
            (ulong)physical + (ulong)data.Length > RAM.SIZE_RAM)
            return false;
        return backend.DebuggerWindow.WriteMemory(0, physical, data);
    }

    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        if (!backend.initialized || offset > uint.MaxValue) return false;
        // Main RAM and the flash directly (any length); the rest through the window.
        Span<byte> direct = space == 2 ? backend.cpu.memory.ram.MainRAM : space == 3 && backend.cpu.memory.ram.ROMReady ? RAM.Flash : default;
        if (!direct.IsEmpty)
        {
            if (offset > (ulong)direct.Length || (ulong)destination.Length > (ulong)direct.Length - offset) return false;
            direct.Slice((int)offset, destination.Length).CopyTo(destination);
            return true;
        }
        byte[] read = space switch
        {
            1 => backend.DebuggerWindow.ReadMemory(8, (uint)offset, destination.Length),
            2 => backend.DebuggerWindow.ReadMemory(0, (uint)offset, destination.Length),
            3 => backend.DebuggerWindow.ReadMemory(1, (uint)offset, destination.Length),
            4 => backend.DebuggerWindow.ReadMemory(2, (uint)offset, destination.Length),
            5 => backend.DebuggerWindow.ReadMemory(5, (uint)offset, destination.Length),
            _ => []
        };
        if (read.Length != destination.Length) return false;
        read.CopyTo(destination);
        return true;
    }

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        if (!backend.initialized) return false;
        if (processor is 1 or 2)
        {
            var dsp = processor == 1 ? backend.hw.apu.gp : backend.hw.apu.ep;
            if (writing)
                return (backend.paused && !backend.running || EmulationThread.Serving) &&
                    dsp.WriteDebugRegister(reg.Id, (uint)BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            ulong dspValue = reg.Index switch
            {
                -1 => dsp.GlobalIndex * 4UL, -2 => (ulong)dsp.Accumulator(0) & 0xFFFFFFFFFFFFFFUL,
                -3 => (ulong)dsp.Accumulator(1) & 0xFFFFFFFFFFFFFFUL, _ => dsp.R[reg.Index]
            };
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, dspValue);
            return true;
        }
        if (processor != 0) return false;
        var cpu = backend.cpu;
        if (writing)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            return backend.DebuggerWindow.WriteRegister(0, reg.Id, value.ToString("X8", CultureInfo.InvariantCulture));
        }
        uint read = reg.Index switch
        {
            >= 0 => cpu.GPr[reg.Index], -1 => cpu.PC, -2 => cpu.EIP, -3 => cpu.EFLAGS,
            -4 => cpu.CR0, -5 => cpu.runState->CR2, -6 => cpu.CR3, _ => cpu.CR4
        };
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, read);
        return true;
    }

    // Four Xbox controllers: digital buttons, analog buttons and triggers (levels), then the
    // two sticks (128 centred). Ports 2-4 exist while a host pad is connected there.
    public override int Ports => 4;
    public override Control[] Controls { get; } =
    [
        new("up"), new("down"), new("left"), new("right"), new("start"), new("back"), new("l3"), new("r3"),
        new("a", Pressure: true), new("b", Pressure: true), new("x", Pressure: true), new("y", Pressure: true),
        new("black", Pressure: true), new("white", Pressure: true), new("lt", Trigger: true), new("rt", Trigger: true),
        new("lx", true), new("ly", true), new("rx", true), new("ry", true)
    ];
    public override string Device => "xbox-controller";
    public override bool Connected(int port) => backend.initialized &&
        (port == 0 || (uint)port < 4 && XidController.Pads.Active && XidController.Pads.Connected(port));

    public override bool ReadInput(int port, Span<byte> values)
    {
        if (!Connected(port)) return false;
        byte[] report = XidController.LastReport[port];
        for (int i = 0; i < 8; i++) values[i] = (report[2] & (1 << i)) != 0 ? (byte)255 : (byte)0;
        for (int i = 8; i < 16; i++) values[i] = report[4 + i - 8];
        for (int i = 16; i < 20; i++)
        {
            int axis = BinaryPrimitives.ReadInt16LittleEndian(report.AsSpan(12 + (i - 16) * 2)) * (i is 17 or 19 ? -1 : 1);
            values[i] = (byte)Math.Clamp(axis / 256 + 128, 0, 255);
        }
        return true;
    }

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if ((uint)port >= 4) return false;
        for (int i = 0; i < 20 && i < values.Length; i++) XidController.InjectedValues[port, i] = values[i];
        XidController.InjectedMask[port] = release ? 0 : mask & 0xFFFFFu;
        return true;
    }
}
