using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PX86.Grpc;
using PX86.SEGADreamcastEmulator.Memory;
using SH4P = PX86.SEGADreamcastEmulator.SH4.SH4;
using ARM7P = PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator.Debugger;

// The Console Debug Protocol view of the machine: the SH4 and the AICA's ARM7, their memories,
// the four controller ports and the save-state slots. Built on the debugger window's services.
public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "dreamcast";
    public override string Name => "Dreamcast";

    private static readonly (string Name, int Index)[] SH4Registers = BuildSH4Registers();

    private static (string, int)[] BuildSH4Registers()
    {
        List<(string, int)> names = [];
        for (int i = 0; i < 16; i++) names.Add(($"r{i}", SH4P.R0 + i));
        for (int i = 0; i < 8; i++) names.Add(($"r{i}_bank", SH4P.R0_BANK + i));
        names.AddRange([("pr", SH4P.PR), ("gbr", SH4P.GBR), ("vbr", SH4P.VBR), ("mach", SH4P.MACH), ("macl", SH4P.MACL),
            ("sr", SH4P.SR), ("ssr", SH4P.SSR), ("spc", SH4P.SPC), ("sgr", SH4P.SGR), ("dbr", SH4P.DBR),
            ("fpul", SH4P.FPUL), ("fpscr", SH4P.FPSCR)]);
        for (int i = 0; i < 16; i++) names.Add(($"fr{i}", SH4P.FR0 + i));
        for (int i = 0; i < 16; i++) names.Add(($"xf{i}", SH4P.XF0 + i));
        return names.ToArray();
    }

    public override Processor[] Processors { get; } =
    [
        new("sh4", "SH-4", "sh4", 32,
        [
            .. Array.ConvertAll(SH4Registers, r => new Register(r.Name, 32, r.Index,
                Group: r.Name.StartsWith("fr") || r.Name.StartsWith("xf") || r.Name is "fpul" or "fpscr" ? "fpu"
                    : r.Name.EndsWith("_bank") || r.Name is "ssr" or "spc" or "sgr" or "dbr" or "vbr" or "sr" ? "system" : "gpr",
                Alias: r.Name == "r15" ? "sp" : null)),
            new("pc", 32, -1, Group: "special")
        ], 0, false, 2),
        new("arm7", "ARM7DI (AICA)", "arm-v3", 32,
        [
            .. Bank("r", 15, 32),
            new("pc", 32, 15, Group: "special"), new("cpsr", 32, 16, Group: "special"), new("spsr", 32, 17, Group: "special")
        ], 1, false, 4)
    ];

    // The SH4's bus, the memories it executes from (and texture memory), then the ARM7's view
    // of wave memory (its own bus, the SH4's 0x00800000 window) and that memory again.
    public override MemorySpace[] Spaces { get; } =
    [
        new("sh4", 0, 1UL << 32, true),
        new("main-ram", 0, RAM.SIZE_MAIN_RAM, true, 0x0C000000, false),
        new("bios", 0, RAM.SIZE_BIOS, false, 0x00000000, false),
        new("flash", 0, RAM.SIZE_FLASH, true, 0x00200000, false),
        new("wave", 0, RAM.SIZE_AICA_RAM, true, 0x00800000, false),
        new("vram", 0, RAM.SIZE_PVR_VRAM, true, 0x04000000, false),
        new("arm7", 1, RAM.SIZE_AICA_RAM, true, 0x00800000),
        new("arm7-wave", 1, RAM.SIZE_AICA_RAM, true, 0, false)
    ];

    // Memory watches: by SH4 address (each page through its page table as it stands), or by
    // offset in main RAM or wave memory (the ARM7's spaces are wave memory); watched on every
    // alias of those bytes, for both CPUs and the bus masters.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        SH4P sh4 = backend.sh4;
        if (sh4?.tlb == null || length == 0 || address + length > 1UL << 32) return false;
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
                    // The MMU's smallest page is 1 KB.
                    ulong next = Math.Min((at | (sh4.tlb.Translating ? 0x3FFu : 0xFFFu)) + 1, end);
                    if (!Translate(0, (uint)at, false, out int memory, out ulong offset) || memory is not (1 or 4)) return false;
                    Add(memory == 1 ? MemoryWatches.Main : MemoryWatches.Wave, (uint)offset, (uint)(next - at), at);
                    at = next;
                }
                break;
            case 1:
                if (address + length > RAM.SIZE_MAIN_RAM) return false;
                Add(MemoryWatches.Main, (uint)address, (uint)length, address);
                break;
            case 4: case 6: case 7:
                if (address + length > RAM.SIZE_AICA_RAM) return false;
                Add(MemoryWatches.Wave, (uint)address, (uint)length, address);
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
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }

    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value) => MemoryWatches.HitValue(value);

    public override bool SupportsTrace(int processor) => true;
    public override void TraceExecution(int processor, bool on) => Debugger.TraceExecution(processor, on);

    public override (string Console, (string Name, string Key, string? Enable)[] Files) Firmware =>
        (PX86.Menus.ConsoleSettings.SEGADreamcast.Console, [("bios", "bios_file", null), ("flash", "flash_file", null)]);
    public override bool InstallsBreakpoints => true;
    public override int BreakpointCpu
    {
        get
        {
            if (!backend.DebuggerWindow.Paused) return -1;
            SH4P sh4 = backend.sh4;
            if (sh4 != null && sh4.runState != null && sh4.BreakpointResume != null &&
                sh4.ExecutionSlot(sh4.Position, out int region, out int index) &&
                sh4.BreakpointResume == sh4.RegionBreakpoints[region] + index)
                return 0;
            ARM7P arm7 = backend.arm7;
            if (arm7 != null && arm7.runState != null && arm7.BreakpointResume != null &&
                arm7.BreakpointResume == arm7.Breakpoints + ((arm7.Position & (RAM.SIZE_AICA_RAM - 1)) >> 2))
                return 1;
            return -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    public override ulong PhysicalKey(int processor, uint address)
    {
        if (processor == 1) return (8UL << 32) | (address & (RAM.SIZE_AICA_RAM - 1));
        if (backend.sh4 == null || !backend.sh4.ExecutionSlot(address, out int region, out int index)) return 0;
        ulong space = region switch
        {
            TLB.REGION_MAIN_RAM => 2, TLB.REGION_BIOS => 3, TLB.REGION_FLASH => 4, TLB.REGION_AICA_RAM => 5, _ => 0
        };
        return space == 0 ? 0 : (space << 32) | ((ulong)index << 1);
    }

    // Every memory an address shows, code or not: the MMU's page as it stands, then the bus.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = -1;
        offset = 0;
        if (processor == 1)
        {
            // A23-A0; the AICA's registers lie above the wave memory's mirrors.
            uint bus = address & 0x00FFFFFFu;
            if (bus >= 0x00800000u) return false;
            space = 7;
            offset = bus & (RAM.SIZE_AICA_RAM - 1);
            return true;
        }
        TLB? tlb = backend.sh4?.tlb;
        if (tlb?.hw == null || tlb.table[address >> 12].ramType == TLB.RAM_TYPE_OCRAM) return false;
        if (tlb.Translating && tlb.hw.ccn.Translate(address, HWController.Ccn.AccessPeek, out address, out _) != 0) return false;
        ref TLB.MapEntry entry = ref tlb.physical[address >> 12];
        uint physical = address & 0x1FFFFFFFu;
        if (entry.ramType == TLB.RAM_TYPE_HW && physical - 0x04000000u < 0x04000000u)
        {
            // Texture memory is kept as its 64-bit path shows it; the 32-bit path interleaves the banks.
            space = 5;
            uint at = physical & (RAM.SIZE_PVR_VRAM - 1);
            offset = (physical & 0x01000000u) == 0 ? at : (at >> 20 & 4u) | (at & 0x3FFFFCu) << 1 | at & 3u;
            return true;
        }
        space = entry.region switch
        {
            TLB.REGION_MAIN_RAM => 1, TLB.REGION_BIOS => 2, TLB.REGION_FLASH => 3, TLB.REGION_AICA_RAM => 4, _ => -1
        };
        offset = address - entry.vBase;
        return space >= 0;
    }

    public override bool Running => backend.Running;
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public override bool SupportsStack => true;
    public override string Title => backend.gameFile.Length == 0 ? "BIOS" : System.IO.Path.GetFileNameWithoutExtension(backend.gameFile);
    public override string GamePath => backend.gameFile;
    public override string StatePath(int slot) =>
        PX86.SidePanel.StateSlotPath(PX86.Menus.ConsoleSettings.SEGADreamcast.Console, backend.gameFile, slot);

    public override bool Step(int processor) => Debugger.CpuStep(processor);

    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor == 0 && backend.sh4 != null) backend.sh4.StackTrace(frames);
        else if (processor == 1 && backend.arm7 != null) backend.arm7.StackTrace(frames);
        else return false;
        return true;
    }

    // The SH4's bus as its page table maps it: memory only, never a device register.
    public override byte[] Read(uint address, byte length)
    {
        if (length is not (1 or 2 or 4 or 8)) return [];
        byte[] data = new byte[length];
        for (int done = 0; done < length;)
        {
            // By words: the 32-bit path to texture memory keeps no more together.
            int run = Math.Min(length - done, 4 - (int)(address + (uint)done & 3));
            if (!Translate(0, address + (uint)done, false, out int space, out ulong offset) || !ReadPhysical(space, offset, data.AsSpan(done, run))) return [];
            done += run;
        }
        return data;
    }

    // Memory writes through the window's regions (texture memory through the PVR, compiled code
    // dropped), queued while the machine runs.
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space switch { 1 => 0, 3 => 2, 4 => 4, 5 => 3, 7 => 6, _ => -1 }, offset);
    public override bool Write(uint address, byte[] data)
    {
        var regions = backend.DebuggerWindow.MemoryRegions();
        // P1 and P2 show the physical bus; P0 and P3 may be mapped pages (below).
        uint physical = address is >= 0x80000000 and < 0xC0000000 ? address & 0x1FFFFFFF : address;
        for (int i = 0; i < regions.Length; i++)
        {
            var region = regions[i];
            if (region.Processor != 0 || region.Name.EndsWith("Registers")) continue;
            ulong offset = physical - (ulong)region.Start;
            if (physical >= region.Start && offset + (ulong)data.Length <= (ulong)region.Length)
                return backend.DebuggerWindow.WriteMemory(i, (uint)offset, data);
        }
        return base.Write(address, data);
    }

    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        Span<byte> memory = space switch
        {
            1 => RAM.Bytes(RAM.MAIN_RAM), 2 => RAM.Bytes(RAM.BIOS), 3 => RAM.Bytes(RAM.FLASH),
            4 or 7 => RAM.Bytes(RAM.AICA_RAM), 5 => RAM.Bytes(RAM.PVR_VRAM), _ => default
        };
        if (memory.IsEmpty || offset > (ulong)memory.Length || (ulong)destination.Length > (ulong)memory.Length - offset) return false;
        memory.Slice((int)offset, destination.Length).CopyTo(destination);
        return true;
    }

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        if (backend.sh4 == null || backend.arm7 == null) return false;
        if (writing)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            return backend.DebuggerWindow.WriteRegister(processor, reg.Id, value.ToString("X8", CultureInfo.InvariantCulture));
        }
        uint read;
        if (processor == 0)
            read = reg.Index < 0 ? backend.sh4.Position : backend.sh4.GPr[reg.Index].u32;
        else if (processor == 1)
            read = reg.Index switch
            {
                15 => backend.arm7.Position, 16 => *backend.arm7.CPSR, 17 => backend.arm7.SavedStatus,
                _ => backend.arm7.GPr[reg.Index].u32
            };
        else return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, read);
        return true;
    }

    // Four standard controllers: buttons, then the stick (128 centred) and the triggers.
    public override int Ports => 4;
    public override Control[] Controls { get; } =
    [
        new("a"), new("b"), new("x"), new("y"), new("start"), new("up"), new("down"), new("left"), new("right"),
        new("stick_x", true), new("stick_y", true), new("l", Trigger: true), new("r", Trigger: true)
    ];
    public override string Device => "dreamcast-controller";
    public override bool Connected(int port) => backend.hw?.maple != null && backend.hw.maple.ReadPad(port, stackalloc byte[13]);
    public override bool ReadInput(int port, Span<byte> values) => backend.hw?.maple != null && backend.hw.maple.ReadPad(port, values);

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        var maple = backend.hw?.maple;
        if (maple == null || (uint)port >= 4) return false;
        for (int i = 0; i < 13 && i < values.Length; i++) maple.InjectedValues[port, i] = values[i];
        maple.InjectedMask[port] = release ? 0 : mask & 0x1FFFu;
        return true;
    }
}
