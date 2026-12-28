using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using PX86.Grpc;
using PX86.NDSEmulator.Memory;
using Controller = PX86.NDSEmulator.HWController.Controller;

namespace PX86.NDSEmulator.Debugger;

// The Console Debug Protocol view of the machine: the ARM9 and ARM7, the memories they execute
// from, the keypad and the save-state slots. Built on the debugger window's services.
public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "nds";
    public override string Name => "Nintendo DS";

    private static Register[] ArmRegisters() =>
    [
        .. Bank("r", 13, 32), new("sp", 32, 13), new("lr", 32, 14),
        new("pc", 32, 15, Group: "special"), new("cpsr", 32, 16, Group: "special")
    ];

    public override Processor[] Processors { get; } =
    [
        new("arm9", "ARM946E-S", "arm-v5te", 32, ArmRegisters(), 0, false, 4),
        new("arm7", "ARM7TDMI", "arm-v4t", 32, ArmRegisters(), 1, false, 4)
    ];

    // The ARM9's bus, then the memories each processor executes from (debugger window regions).
    public override MemoryPart[] Parts(int processor) => processor switch
    {
        0 =>
        [
            new("main-ram", "Main RAM", 0x02000000, RAM.SIZE_MAIN_RAM, 1), new("shared-wram", "Shared WRAM", 0x03000000, RAM.SIZE_SHARED_WRAM, 2),
            new("bios", "ARM9 BIOS", 0xFFFF0000, RAM.SIZE_ARM9_BIOS, 4)
        ],
        1 =>
        [
            new("main-ram", "Main RAM", 0x02000000, RAM.SIZE_MAIN_RAM, 5), new("shared-wram", "Shared WRAM", 0x03000000, RAM.SIZE_SHARED_WRAM, 6),
            new("arm7-wram", "ARM7 WRAM", 0x03800000, RAM.SIZE_ARM7_WRAM, 7)
        ],
        _ => []
    };

    public override MemorySpace[] Spaces { get; } =
    [
        new("arm9", 0, 1UL << 32, true),
        new("main-ram", 0, RAM.SIZE_MAIN_RAM, true, 0x02000000, false),
        new("shared-wram", 0, RAM.SIZE_SHARED_WRAM, true, 0x03000000, false),
        new("itcm", 0, RAM.SIZE_ITCM, true, 0, false),
        new("arm9-bios", 0, RAM.SIZE_ARM9_BIOS, false, 0xFFFF0000, false),
        new("arm7-main-ram", 1, RAM.SIZE_MAIN_RAM, true, 0x02000000, false),
        new("arm7-shared-wram", 1, RAM.SIZE_SHARED_WRAM, true, 0x03000000, false),
        new("arm7-wram", 1, RAM.SIZE_ARM7_WRAM, true, 0x03800000, false),
        new("arm7-bios", 1, RAM.SIZE_ARM7_BIOS, false, 0, false),
        new("arm9-io", 0, RAM.SIZE_ARM9_HW_REGS, false, 0x04000000, false),
        // Memories by their own offsets (VRAM: banks A-I in order, A at 0).
        new("dtcm", 0, RAM.SIZE_DTCM, true, 0, false),
        new("vram", 0, RAM.SIZE_VRAM, true, 0, false),
        new("palette", 0, RAM.SIZE_PALETTE, true, 0x05000000, false),
        new("oam", 0, RAM.SIZE_OAM, true, 0x07000000, false)
    ];
    // Spaces index -> the window region holding it.
    private static readonly int[] SpaceRegion = [-1, 0, 1, 2, 3, 0, 1, 4, 5, -1, 6, 7, 8, 9];

    // A physical space's memory (main RAM and shared WRAM are one memory for both CPUs).
    private static (IntPtr Memory, int Size) Physical(int space) => space switch
    {
        1 or 5 => ((IntPtr)RAM.MainRAM, RAM.SIZE_MAIN_RAM),
        2 or 6 => ((IntPtr)RAM.SharedWRAM, RAM.SIZE_SHARED_WRAM),
        3 => ((IntPtr)RAM.ITCM, RAM.SIZE_ITCM),
        4 => ((IntPtr)RAM.ARM9_BIOS, RAM.SIZE_ARM9_BIOS),
        7 => ((IntPtr)RAM.ARM7_WRAM, RAM.SIZE_ARM7_WRAM),
        8 => ((IntPtr)RAM.ARM7_BIOS, RAM.SIZE_ARM7_BIOS),
        10 => ((IntPtr)RAM.DTCM, RAM.SIZE_DTCM),
        11 => ((IntPtr)RAM.VRAM, RAM.SIZE_VRAM),
        12 => ((IntPtr)RAM.Palette, RAM.SIZE_PALETTE),
        13 => ((IntPtr)RAM.OAM, RAM.SIZE_OAM),
        _ => (IntPtr.Zero, 0)
    };

    // By the maps the CPU's data accesses go through; its instruction fetches see no DTCM.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = 0;
        offset = 0;
        if (backend.arm9 == null || (uint)processor > 1 ||
            !(processor == 0 ? backend.arm9.tlb : backend.arm7.tlb).Locate(address, write, out long at, out bool io)) return false;
        offset = (ulong)at;
        space = io ? 9 : 0;
        for (int i = processor == 0 ? 1 : 5; space == 0 && i < Spaces.Length; i++)
        {
            var (memory, size) = Physical(i);
            long start = (byte*)memory - RAM.MainRAM;
            if (memory == IntPtr.Zero || at < start || at >= start + size) continue;
            space = i;
            offset = (ulong)(at - start);
        }
        return space != 0;
    }

    // The ARM9's bus as its loads see it (I/O as last written: no register is read).
    public override bool TryReadBlock(uint address, Span<byte> destination)
    {
        for (int done = 0; done < destination.Length;)
        {
            uint at = address + (uint)done;
            int part = Math.Min(destination.Length - done, 0x800 - (int)(at & 0x7FF));
            if (at < address || !Translate(0, at, false, out int space, out ulong offset) || !ReadPhysical(space, offset, destination.Slice(done, part))) return false;
            done += part;
        }
        return true;
    }

    // Memory watches: by ARM9 address (each page through its map as it stands, every VRAM bank
    // of an overlapped page), or by offset in a memory; watched on every alias of those bytes,
    // for both CPUs, their DMA, the sound channels and display capture.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        if (backend.arm9 == null || length == 0) return false;
        List<MemoryWatches.Range> ranges = new();
        void Add(long offset, uint bytes, ulong at)
        {
            if (ranges.Count != 0 && ranges[^1].Offset + ranges[^1].Length == offset)
                ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + bytes };
            else ranges.Add(new((uint)offset, bytes, at));
        }
        if (space == 0)
        {
            if (address + length > 1UL << 32) return false;
            Span<long> hosts = stackalloc long[9];
            for (ulong at = address, end = address + length; at < end;)
            {
                int count = backend.arm9.tlb.WatchHosts((uint)at, hosts, out uint run);
                if (count == 0) return false;
                ulong next = Math.Min(at + run, end);
                for (int i = 0; i < count; i++) Add(hosts[i], (uint)(next - at), at);
                at = next;
            }
        }
        else
        {
            var (memory, size) = Physical(space);
            if (memory == IntPtr.Zero || address + length > (ulong)size) return false;
            Add((byte*)memory + (long)address - RAM.MainRAM, (uint)length, address);
        }
        return MemoryWatches.Add(new(id, space, address, length, read, write, ranges.ToArray()));
    }
    public override bool RemoveWatch(ulong id) => MemoryWatches.Remove(id);
    public override (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() =>
        MemoryWatches.Snapshot().Select(w => (w.Id, w.Space, w.Address, w.Length, w.Read, w.Write)).ToArray();
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value) => MemoryWatches.HitValue(value);
    public override bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }

    public override (string Console, (string Name, string Key, string? Enable)[] Files) Firmware =>
        (PX86.Menus.ConsoleSettings.NintendoDS.Console, [("arm9-bios", "bios9_file", "use_bios"), ("arm7-bios", "bios7_file", "use_bios"), ("firmware", "firmware_file", "use_bios")]);
    public override bool InstallsBreakpoints => true;
    public override int BreakpointCpu
    {
        get
        {
            if (!backend.paused || backend.arm9 == null) return -1;
            var arm9 = backend.arm9;
            if (arm9.BreakpointResume != null && arm9.BreakpointResume == arm9.BreakpointAt(arm9.Position)) return 0;
            var arm7 = backend.arm7;
            if (arm7.BreakpointResume != null && arm7.BreakpointResume == arm7.BreakpointAt(arm7.Position)) return 1;
            return -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    // The physical key of the halfword a processor fetches at an address now.
    public override ulong PhysicalKey(int processor, uint address)
    {
        if (backend.arm9 == null) return 0;
        BreakpointEntry* entry = processor == 0 ? backend.arm9.BreakpointAt(address) : processor == 1 ? backend.arm7.BreakpointAt(address) : null;
        if (entry == null) return 0;
        BreakpointEntry*[] regions = processor == 0 ? backend.arm9.RegionBreakpoints : backend.arm7.RegionBreakpoints;
        // Region -> space key (ARM9 regions 0, 1, 7, 3; ARM7 regions 0, 1, 2, 4, 9).
        ReadOnlySpan<int> keys = processor == 0 ? [2, 3, 0, 5, 0, 0, 0, 4, 0] : [6, 7, 8, 0, 9, 0, 0, 0, 0, 12];
        for (int region = 0; region < regions.Length && region < keys.Length; region++)
        {
            BreakpointEntry* first = regions[region];
            if (first == null || keys[region] == 0 || entry < first) continue;
            long index = entry - first;
            int entries = processor == 0 ? ARM9.ARM9.RegionEntries[region] : ARM7.ARM7.RegionEntries[region];
            if (index >= entries) continue;
            ulong offset = ((ulong)index << 1) + (keys[region] == 12 ? (ulong)RAM.ARM7_VRAM_OFFSET : 0);
            return ((ulong)keys[region] << 32) | offset;
        }
        return 0;
    }

    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
    public override bool Running => backend.running;
    public override bool SupportsStep => true;
    public override bool SupportsTrace(int processor) => (uint)processor < 2;
    public override void TraceExecution(int processor, bool on)
    {
        if (processor == 0) backend.arm9?.SetTracing(on);
        else backend.arm7?.SetTracing(on);
    }
    public override bool SupportsGameplayControls => true;
    public override bool SupportsStack => true;
    public override string Title => System.IO.Path.GetFileNameWithoutExtension(backend.loadedGameFile);
    public override string GamePath => backend.loadedGameFile;
    public override string StatePath(int slot) =>
        PX86.SidePanel.StateSlotPath(PX86.Menus.ConsoleSettings.NintendoDS.Console, backend.loadedGameFile, slot);
    public override string Isa(int processor) => backend.arm9 != null &&
        (processor == 0 ? *backend.arm9.CPSR & ARM9.ARM9.T : *backend.arm7.CPSR & ARM7.ARM7.T) != 0 ? "thumb" : Processors[processor].Isa;
    public override bool Step(int processor) => Debugger.CpuStep(processor);

    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (backend.arm9 == null) return false;
        if (processor == 0) backend.arm9.StackTrace(frames);
        else if (processor == 1) backend.arm7.StackTrace(frames);
        else return false;
        return true;
    }

    // The ARM9's executable memories by its fetch map; never a device register.
    public override byte[] Read(uint address, byte length)
    {
        byte[] data = backend.DebuggerWindow.ReadExecution(0, address, length);
        return data.Length == length ? data : [];
    }

    public override (int Region, uint Offset) WriteRegion(int space, uint offset) =>
        (space < SpaceRegion.Length ? SpaceRegion[space] : -1, offset);
    public override bool Write(uint address, byte[] data)
    {
        var regions = backend.DebuggerWindow.MemoryRegions();
        for (int i = 0; i < regions.Length; i++)
        {
            var region = regions[i];
            if (region.Processor != 0 || region.Name is "DTCM" or "VRAM" || address < region.Start) continue;
            ulong offset = address - (ulong)region.Start;
            if (offset + (ulong)data.Length <= (ulong)region.Length)
                return backend.DebuggerWindow.WriteMemory(i, (uint)offset, data);
        }
        return false;
    }

    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        // The I/O page as last written (no register is read, so nothing changes).
        Span<byte> memory = space == 9 ? new Span<byte>(RAM.ARM9_HW_REGS, RAM.SIZE_ARM9_HW_REGS)
            : space >= 10 ? new Span<byte>((byte*)Physical(space).Memory, Physical(space).Size)
            : (uint)space < (uint)SpaceRegion.Length && SpaceRegion[space] >= 0 ? Program.DebugRegion(SpaceRegion[space]) : default;
        if (memory.IsEmpty) return false;
        if (offset > (ulong)memory.Length || (ulong)destination.Length > (ulong)memory.Length - offset) return false;
        memory.Slice((int)offset, destination.Length).CopyTo(destination);
        return true;
    }

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        if (backend.arm9 == null || (uint)processor > 1) return false;
        if (writing)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            string name = reg.Index switch { 13 => "r13", 14 => "r14", _ => reg.Id };
            return backend.DebuggerWindow.WriteRegister(processor, name, value.ToString("X8", CultureInfo.InvariantCulture));
        }
        uint read = processor == 0
            ? reg.Index switch { 15 => backend.arm9.Position, 16 => *backend.arm9.CPSR, _ => backend.arm9.GPr[reg.Index].u32 }
            : reg.Index switch { 15 => backend.arm7.Position, 16 => *backend.arm7.CPSR, _ => backend.arm7.GPr[reg.Index].u32 };
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, read);
        return true;
    }

    // The keypad, then the touchscreen: touch (contact) and touch_x/touch_y (screen pixels).
    private static readonly int[] ControlBits =
        [Controller.A, Controller.B, Controller.X, Controller.Y, Controller.L, Controller.R,
         Controller.Select, Controller.Start, Controller.Up, Controller.Down, Controller.Left, Controller.Right];
    public override int Ports => 1;
    public override Control[] Controls { get; } =
    [
        new("a"), new("b"), new("x"), new("y"), new("l"), new("r"),
        new("select"), new("start"), new("up"), new("down"), new("left"), new("right"),
        new("touch"), new("touch_x", true), new("touch_y", true)
    ];
    private const int Touch = 12, TouchX = 13, TouchY = 14;
    public override string Device => "nds-keypad";
    public override (string Id, string Screen, int Width, int Height, string Touch, string X, string Y)? Pointer =>
        ("touchscreen", "bottom", 256, 192, "touch", "touch_x", "touch_y");
    public override bool Connected(int port) => port == 0 && backend.hw != null;

    public override bool ReadInput(int port, Span<byte> values)
    {
        if (!Connected(port)) return false;
        var controller = backend.hw.controller;
        int pressed = (controller.buttons & ~controller.InjectedMask) | (controller.InjectedPressed & controller.InjectedMask);
        for (int i = 0; i < ControlBits.Length; i++) values[i] = (pressed & ControlBits[i]) != 0 ? (byte)255 : (byte)0;
        var (touched, x, y) = backend.hw.spi.touchscreen.CurrentContact;
        values[Touch] = touched ? (byte)255 : (byte)0;
        values[TouchX] = (byte)x;
        values[TouchY] = (byte)y;
        return true;
    }

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if (!Connected(port)) return false;
        int bits = 0, pressed = 0;
        for (int i = 0; i < ControlBits.Length && i < values.Length; i++)
        {
            if (release || (mask & (1u << i)) == 0) continue;
            bits |= ControlBits[i];
            if (values[i] != 0) pressed |= ControlBits[i];
        }
        var controller = backend.hw.controller;
        controller.InjectedPressed = pressed;
        controller.InjectedMask = bits;
        // Any touch control held takes the panel; release (or none named) gives it back.
        bool touch = !release && (mask & (7u << Touch)) != 0;
        var (_, heldX, heldY) = backend.hw.spi.touchscreen.CurrentContact;
        int x = (mask & (1u << TouchX)) != 0 && values.Length > TouchX ? values[TouchX] : heldX;
        int y = (mask & (1u << TouchY)) != 0 && values.Length > TouchY ? Math.Min((int)values[TouchY], 191) : heldY;
        bool contact = touch && ((mask & (1u << Touch)) == 0 || (values.Length > Touch && values[Touch] != 0));
        backend.hw.spi.touchscreen.Inject(touch, contact, x, y);
        return true;
    }
}
