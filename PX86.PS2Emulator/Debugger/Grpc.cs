using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PX86.Grpc;
using System.Text;
using System.Linq;
using System.IO;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.SIO2;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.Debugger;

public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "ps2";
    public override string[] CheatFormats => ["ps2-raw", "raw"];
    public override string Name => "PlayStation 2";
    public override Processor[] Processors { get; } =
    [
        new("ee", "Emotion Engine", "mips-r5900", 32, [.. Mips(128),
            new("pc", 32, 32, Group: "special"), new("hi", 128, 33, Group: "special"),
            new("lo", 128, 34, Group: "special"), .. Cop0(),
            .. Bank("f", 32, 32, 2, "fpu"), new("fpu-acc", 32, 32, 2, "fpu"),
            .. Bank("fcr", 32, 32, 3, "fpu"), .. Bank("vf", 32, 128, 4, "vu0").Select(r => r with { Id = $"{r.Id[..2]}{r.Index:00}", Writable = r.Index != 0 }),
            new("vu0-acc", 128, 32, 4, "vu0"), .. Bank("vi", 16, 16, 5, "vu0").Select(r => r with { Id = $"{r.Id[..2]}{r.Index:00}", Writable = r.Index != 0 }),
            .. Named("vu0", 5, 32, 16, "vu0-status mac clip - r i q p - - tpc cmsar0 fbrst vpu_stat - cmsar1"),
            .. Named("gs", 6, 64, 0, "pmode smode1 smode2 srfsh synch1 synch2 syncv dispfb1 display1 dispfb2 display2 extbuf extdata extwrite bgcolor csr imr busdir siglblid")], InstructionBytes: 4),
        new("iop", "IOP", "mips-r3000", 32, [.. Mips(32), new("pc", 32, 32, Group: "special"),
            new("hi", 32, 33, Group: "special"), new("lo", 32, 34, Group: "special")], 3, InstructionBytes: 4)
    ];

    public override (string Console, (string Name, string Key, string? Enable)[] Files) Firmware =>
        ("Playstation 2", [("bios", "bios_file", null)]);
    public override bool InstallsBreakpoints => true;
    public override bool CanBreak(int processor) => processor is 0 or 1;
    public override int BreakpointCpu
    {
        get
        {
            if (!backend.paused) return -1;
            var ee = EE.EE.instance;
            if (ee != null && ee.runState != null && ee.BreakpointResume != null &&
                ee.BreakpointResume == ee.Breakpoints + ee.runState->GlobalIndex)
                return 0;
            var iop = IOP.IOP.instance;
            if (iop != null && iop.runState != null && iop.BreakpointResume != null &&
                iop.BreakpointResume == iop.Breakpoints + iop.runState->GlobalIndex)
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
        uint bAddr = 0, pAddr = 0;
        uint* backing = null;
        if (processor == 0 && EE.EE.instance is { } ee && ee.tlb.TranslateAddress(address, ref bAddr, ref pAddr, ref backing) == 0 &&
            backing == RAM.EE)
            return (2UL << 32) | pAddr;
        if (processor == 1 && IOP.IOP.instance is { } iop && iop.tlb.TranslateAddress(address, ref bAddr, ref pAddr, ref backing) == 0 &&
            backing == RAM.IOP)
            return (3UL << 32) | pAddr;
        return 0;
    }

    public override bool Running => backend.running;

    // Memory watches: by EE address (ee: through its mapping as it stands) or by offset in a
    // RAM; watched on every EE and IOP alias of those bytes.
    public override bool SupportsWatches => true;
    public override unsafe bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        if (backend.ee == null || length > uint.MaxValue) return false;
        nint memory;
        uint offset;
        switch (space)
        {
            case 0:
                if (!MemoryWatches.Resolve(backend.ee, (uint)address, out memory, out offset)) return false;
                if (offset + length > backend.ee.tlb.table[(uint)address >> 12].size) return false;
                break;
            case 1: memory = (nint)RAM.EE; offset = (uint)address; break;
            case 2: memory = (nint)RAM.IOP; offset = (uint)address; break;
            case 3: memory = (nint)RAM.EE_SCRATCHPAD; offset = (uint)address; break;
            default: return false;
        }
        return MemoryWatches.Add(new MemoryWatches.Watch(id, memory, offset, (uint)length, read, write, space, address));
    }
    public override bool RemoveWatch(ulong id) => MemoryWatches.Remove(id);
    public override (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() =>
        MemoryWatches.Snapshot().Select(w => (w.Id, w.Space, w.Address, (ulong)w.Length, w.Read, w.Write)).ToArray();
    public override bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public override string Title => backend.gameTitle ?? "";
    public override string GamePath => backend.gameFile ?? "";
    public override string StatePath(int slot) => Program.StatePath(GamePath, slot);

    public override bool Step(int processor) => Debugger.CpuStep(processor);

    public override MemorySpace[] Spaces { get; } = [new("ee", 0, 1UL << 32, true), new("ee-ram", 0, RAM.SIZE_EE, true, 0, false),
        new("iop-ram", 1, RAM.SIZE_IOP, true, 0x1C000000, false), new("scratchpad", 0, RAM.SIZE_EE_SCRATCHPAD, true, 0x70000000, false),
        new("bios", -1, RAM.SIZE_ROM0, false, 0, false), new("iop-scratchpad", -1, 0x400, true, 0, false), new("spu2-ram", -1, RAM.SIZE_SPU2_RAM, true, 0, false),
        new("vu0-code", -1, RAM.SIZE_VU0_CODE, true, 0, false), new("vu0-data", -1, RAM.SIZE_VU0_DATA, true, 0, false),
        new("vu1-code", -1, RAM.SIZE_VU1_CODE, true, 0, false), new("vu1-data", -1, RAM.SIZE_VU1_DATA, true, 0, false)];

    public override MemoryPart[] Parts(int processor) => processor switch
    {
        0 =>
        [
            new("ram", "EE RAM", 0, RAM.SIZE_EE, 1, "kuseg"), new("iop-ram", "IOP RAM", 0x1C000000, RAM.SIZE_IOP, 2, "physical"),
            new("bios", "BIOS", 0x1FC00000, RAM.SIZE_ROM0, 4, "physical"),
            new("ram-uncached", "EE RAM (uncached)", 0x20000000, RAM.SIZE_EE, 1, "uncached"),
            new("ram-accelerated", "EE RAM (uncached, accelerated)", 0x30000000, RAM.SIZE_EE, 1, "uncached accelerated"),
            new("scratchpad", "Scratchpad", 0x70000000, RAM.SIZE_EE_SCRATCHPAD, 3),
            new("ram-kseg0", "EE RAM (kseg0)", 0x80000000, RAM.SIZE_EE, 1, "kseg0, cached"),
            new("bios-kseg0", "BIOS (kseg0)", 0x9FC00000, RAM.SIZE_ROM0, 4, "kseg0, cached"),
            new("ram-kseg1", "EE RAM (kseg1)", 0xA0000000, RAM.SIZE_EE, 1, "kseg1, uncached"),
            new("bios-kseg1", "BIOS (kseg1)", 0xBFC00000, RAM.SIZE_ROM0, 4, "kseg1, uncached")
        ],
        1 =>
        [
            new("ram", "IOP RAM", 0, RAM.SIZE_IOP, 2, "kuseg"), new("scratchpad", "IOP Scratchpad", 0x1F800000, 0x400, 5),
            new("bios", "BIOS", 0x1FC00000, RAM.SIZE_ROM0, 4, "physical"),
            new("ram-kseg0", "IOP RAM (kseg0)", 0x80000000, RAM.SIZE_IOP, 2, "kseg0, cached"),
            new("ram-kseg1", "IOP RAM (kseg1)", 0xA0000000, RAM.SIZE_IOP, 2, "kseg1, uncached"),
            new("bios-kseg1", "BIOS (kseg1)", 0xBFC00000, RAM.SIZE_ROM0, 4, "kseg1, uncached")
        ],
        _ => []
    };

    public override unsafe bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        ReadOnlySpan<byte> memory = space switch
        {
            1 => RAM.Bytes(RAM.EE, RAM.SIZE_EE),
            2 => RAM.Bytes(RAM.IOP, RAM.SIZE_IOP),
            3 => RAM.Bytes(RAM.EE_SCRATCHPAD, RAM.SIZE_EE_SCRATCHPAD),
            4 => RAM.Bytes(RAM.ROM0, RAM.SIZE_ROM0),
            5 => RAM.Bytes(RAM.IOP_SCRATCHPAD, 0x400),
            6 => RAM.Bytes(RAM.SPU2_RAM, RAM.SIZE_SPU2_RAM),
            7 => MemoryMarshal.AsBytes(RAM.VU0_CODE.AsSpan()),
            8 => MemoryMarshal.AsBytes(RAM.VU0_DATA.AsSpan()),
            9 => MemoryMarshal.AsBytes(RAM.VU1_CODE.AsSpan()),
            10 => MemoryMarshal.AsBytes(RAM.VU1_DATA.AsSpan()),
            _ => default
        };
        if (offset > (ulong)memory.Length || (ulong)destination.Length > (ulong)memory.Length - offset) return false;
        memory.Slice((int)offset, destination.Length).CopyTo(destination);
        return true;
    }

    // These by the debugger window's own edit; the RAMs go through the bus.
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => space switch
    {
        5 => (25, offset), 6 => (27, offset), 7 => (15, offset), 8 => (16, offset), 9 => (17, offset), 10 => (18, offset), _ => (-1, 0)
    };
    public override bool CanWatch(int space) => space <= 3;

    public override bool TryReadBlock(uint address, Span<byte> destination)
    {
        // Only plain RAM is contiguous. Keep aliases, MMIO and cross-region
        // requests on the debugger bus so unmapped bytes stay visible.
        ulong end = (ulong)address + (uint)destination.Length;
        if (end > RAM.SIZE_EE && !(address >= 0x1C000000u && end <= 0x1C000000u + RAM.SIZE_IOP))
            return false;
        byte* source = Debugger.TranslateMemPtr(address);
        if (source == null) return false;
        new ReadOnlySpan<byte>(source, destination.Length).CopyTo(destination);
        return true;
    }

    public override byte[] Read(uint address, byte length) => Debugger.Read(address, length);
    public override bool Write(uint address, byte[] data) => Debugger.Write(address, data, (byte)data.Length);

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        var ee = EE.EE.instance;
        var iop = IOP.IOP.instance;
        if (processor == 0 ? ee == null || ee.runState == null : iop == null || iop.runState == null)
            return false;

        if (category == 0 && index == 32)
        {
            uint pc = processor == 0 ? (uint)ee.Position : (uint)iop.Position;
            if (writing)
            {
                pc = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                if ((pc & 3) != 0)
                    return false;
                uint baseAddress = 0, offset = 0;
                uint* backing = null;
                uint* memory = null;
                var tlb = processor == 0 ? ee.tlb : iop.tlb;
                if (tlb.TranslateAddress(pc, ref baseAddress, ref offset, ref backing, ref memory) != 0 ||
                    backing == null || offset / 4 >= RAM.Words(backing))
                    return false;
                if (processor == 0)
                {
                    ee.Position = (int)pc;
                    ee.runState->isBranching = 0;
                    ee.runState->PollingMode = false;
                }
                else
                {
                    iop.Position = (int)pc;
                    iop.runState->isBranching = 0;
                    iop.runState->isParked = false;
                }
            }
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, pc);
        }
        else if (processor == 0 && category == 0 && (index == 33 || index == 34))
        {
            if (ee.HIloSA == null || ee.HIloSA1 == null)
                return false;
            int accumulator = index - 33;
            if (writing)
            {
                ee.HIloSA[accumulator].u64_1 = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
                ee.HIloSA1[accumulator].u64_1 = BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
            }
            else
            {
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, ee.HIloSA[accumulator].u64_1);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], ee.HIloSA1[accumulator].u64_1);
            }
        }
        else if (processor == 0 && category == 6)
        {
            var renderer = PS2Vulkan.instance;
            if (renderer == null || index >= 19)
                return false;
            ReadOnlySpan<uint> addresses =
            [
                0x00, 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90,
                0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0x1000, 0x1010, 0x1040, 0x1080
            ];
            if (writing)
                renderer.Write64(0x12000000u | addresses[index],
                    BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            else
            {
                var gs = renderer.state;
                // PMODE, DISPFB, DISPLAY, EXT* and BGCOLOR: the latest writes, not the ones the
                // graphics thread has reached.
                var display = renderer.PcrtcView;
                ulong value = index switch
                {
                    0 => display.PMODE, 1 => gs.SMODE1, 2 => gs.SMODE2,
                    3 => gs.SRFSH, 4 => gs.SYNCH1, 5 => gs.SYNCH2, 6 => gs.SYNCV,
                    7 => display.Display[0].DISPFB, 8 => display.Display[0].DISPLAY,
                    9 => display.Display[1].DISPFB, 10 => display.Display[1].DISPLAY,
                    11 => display.EXTBUF, 12 => display.EXTDATA, 13 => display.EXTWRITE,
                    14 => display.BGCOLOR, 15 => renderer.CSR, 16 => gs.IMR,
                    17 => gs.BUSDIR, _ => gs.SIGLBLID
                };
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
            }
        }
        else
        {
            void* register = null;
            int width = 4;
            bool readOnly = false;
            if (processor == 1)
            {
                if (category != 0 || index > 34)
                    return false;
                if (index < 32 && iop.GPr != null)
                    register = &iop.GPr[index];
                else if (index >= 33 && iop.HIloSA != null)
                    register = &iop.HIloSA[index - 33];
                readOnly = index == 0;
            }
            else
            {
                var vu = ee.VectorUnit0;
                switch (category)
                {
                    case 0 when index < 32 && ee.GPr != null:
                        register = &ee.GPr[index]; width = 16; readOnly = index == 0; break;
                    case 1 when index < 32 && ee.CPr != null:
                        register = &ee.CPr[index]; break;
                    case 2 when index < 32 && ee.FPr != null:
                        register = &ee.FPr[index]; break;
                    case 2 when index == 32 && ee.FAcc != null:
                        register = ee.FAcc; break;
                    case 3 when index < 32 && ee.FCr != null:
                        register = &ee.FCr[index]; break;
                    case 4 when index <= 32 && vu != null && vu.v0registers != null:
                        register = index == 32 ? &vu.v0registers->ACC : &vu.v0registers->VF[index];
                        width = 16; readOnly = index == 0; break;
                    case 5 when index < 32 && vu != null && vu.v0registers != null:
                        if (index < 16)
                        {
                            register = &vu.v0registers->VI[index];
                            width = 2; readOnly = index == 0;
                            break;
                        }
                        switch (index)
                        {
                            case 16: register = &vu.v0registers->STATUS; break;
                            case 17: register = &vu.v0registers->MAC; break;
                            case 18: register = &vu.v0registers->CLIP; break;
                            case 20: register = &vu.v0registers->R; break;
                            case 21: register = &vu.v0registers->IRaw; break;
                            case 22: register = &vu.v0registers->Q; break;
                            case 23: register = &vu.v0registers->P; break;
                            case 26: register = &vu.v0registers->TPC; break;
                            case 27: register = &vu.v0registers->CMSAR0; break;
                            case 28: register = &vu.v0registers->FBRST; break;
                            case 29: register = &vu.v0registers->VPU_STAT; break;
                            case 31: register = &vu.v0registers->CMSAR1; break;
                            default: return false;
                        }
                        break;
                }
            }
            if (register == null || (writing && readOnly))
                return false;
            if (writing)
            {
                bytes[..width].CopyTo(new Span<byte>(register, width));
                if (processor == 0 && category == 5)
                {
                    var vu = ee.VectorUnit0;
                    if (index == 16) vu.StatusFlag = vu.v0registers->STATUS;
                    if (index == 17) vu.MACFlag = vu.v0registers->MAC;
                    if (index == 21) vu.v0registers->I = BitConverter.UInt32BitsToSingle(vu.v0registers->IRaw);
                }
            }
            else
                new ReadOnlySpan<byte>(register, width).CopyTo(bytes);
        }
        return true;
    }

    private static IEnumerable<Register> Cop0()
    {
        string[] ids = ["index", "random", "entrylo0", "entrylo1", "context", "pagemask", "wired", "",
            "badvaddr", "count", "entryhi", "compare", "status", "cause", "epc", "prid", "config",
            "", "", "", "", "", "", "badpaddr", "debug", "perf", "", "", "taglo", "taghi", "errorepc", ""];
        for (int i = 0; i < ids.Length; i++)
            yield return new Register(ids[i].Length == 0 ? $"cop0-{i}" : ids[i], 32, i, 1, "cop0");
    }

    private static IEnumerable<Register> Named(string group, int bank, int bits, int start, string names) =>
        names.Split(' ').Select((name, i) => new Register(name, bits, i + start, bank, group))
            .Where(r => r.Id != "-");

    public override bool SupportsDiscInfo => true;
    public override string Serial => Cdvd.instance?.GetDiscSerialForKey() ?? "";
    public override float? Fps => (float?)PS2Vulkan.instance?.CurrentGeneratedFps;
    public override float? Vbs => (float?)PS2Vulkan.instance?.CurrentVblankRate;
    public override bool SupportsStack => true;
    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor == 0 && EE.EE.instance != null) EE.EE.instance.StackTrace(frames);
        else if (processor == 1 && IOP.IOP.instance != null) IOP.IOP.instance.StackTrace(frames);
        else return false;
        return true;
    }

    public override int Ports => 8;
    public override string Device => "dualshock2";
    public override Control[] Controls { get; } =
    [
        new("up", Pressure: true), new("right", Pressure: true), new("down", Pressure: true), new("left", Pressure: true), new("triangle", Pressure: true), new("circle", Pressure: true),
        new("cross", Pressure: true), new("square", Pressure: true), new("select"), new("start"), new("l1", Pressure: true), new("l2", Pressure: true),
        new("r1", Pressure: true), new("r2", Pressure: true), new("l3"), new("r3"), new("l-stick-x", true), new("l-stick-y", true),
        new("r-stick-x", true), new("r-stick-y", true)
    ];

    // First two ids are the physical ports. The rest address multitap slots.
    private static (int, int) Slot(int port) => port < 2 ? (port, 0) : ((port - 2) / 3, (port - 2) % 3 + 1);
    public override bool Connected(int port)
    {
        var (p, s) = Slot(port);
        return base.Connected(port) && Sio2.instance?.controllers[p, s]?.Inserted == true;
    }

    public override bool ReadInput(int port, Span<byte> values)
    {
        if (!Connected(port)) return false;
        var (p, s) = Slot(port);
        PadSnapshot snapshot = Sio2.instance.controllers[p, s].GetInput(values[..16]);
        values[16] = snapshot.LeftX;
        values[17] = snapshot.LeftY;
        values[18] = snapshot.RightX;
        values[19] = snapshot.RightY;
        return true;
    }

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if (!Connected(port)) return false;
        var (p, s) = Slot(port);
        var pad = Sio2.instance.controllers[p, s];
        if (!release)
            return pad.SetInputState(values[16], values[17], values[18], values[19], values[..16], mask);
        pad.ReleaseInput();
        return true;
    }

    public override string GameVersion()
    {
        if (Cdvd.instance != null && Cdvd.instance.TryReadIsoFile("SYSTEM.CNF;1", out byte[] configuration))
            foreach (string line in Encoding.ASCII.GetString(configuration).Split('\n'))
            {
                int equals = line.IndexOf('=');
                if (equals >= 0 && line[..equals].Trim().Equals("VER", StringComparison.OrdinalIgnoreCase))
                    return line[(equals + 1)..].Trim();
            }
        return "";
    }

    public override string? ExecutableId()
    {
        byte[] executable = [];
        var cdvd = Cdvd.instance;
        if (cdvd != null && cdvd.TryGetDiscBootPath(out string bootPath))
        {
            if (!cdvd.TryReadIsoFile(bootPath, out executable)) return null;
        }
        else if (Path.GetExtension(GamePath).Equals(".elf", StringComparison.OrdinalIgnoreCase))
            executable = File.ReadAllBytes(GamePath);
        uint crc = 0;
        for (int i = 0; i <= executable.Length - 4; i += 4)
            crc ^= BinaryPrimitives.ReadUInt32LittleEndian(executable.AsSpan(i));
        return crc.ToString("x8");
    }

    public override string? DecodeFrame(byte[] frame)
    {
        if (frame.Length < 14) return null;

        ushort etherType = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(12));
        StringBuilder description = new();
        description.Append($"Ethernet {Convert.ToHexString(frame.AsSpan(6, 6))} -> " +
            $"{Convert.ToHexString(frame.AsSpan(0, 6))}, type=0x{etherType:X4}, length={frame.Length}");
        if (etherType == IPv4.EtherTypeIPv4)
        {
            if (!IPv4.TryParse(frame, frame.Length, out var ip))
                return null;
            description.Append($"\nIPv4 {IPv4.ReadAddress(frame, 26)} -> {IPv4.ReadAddress(frame, 30)}, " +
                $"protocol={ip.Protocol}, length={ip.TotalLength}");
            ushort fragment = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(20));
            if ((fragment & 0x1FFF) != 0)
                description.Append($", fragment offset={(fragment & 0x1FFF) * 8}");
            else if (ip.Protocol == IPv4.ProtocolTcp || ip.Protocol == IPv4.ProtocolUdp)
            {
                int minimum = ip.Protocol == IPv4.ProtocolTcp ? 20 : 8;
                if (ip.PayloadLength < minimum)
                    return null;
                int offset = ip.PayloadOffset;
                ushort source = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(offset));
                ushort destination = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(offset + 2));
                description.Append($"\n{(ip.Protocol == IPv4.ProtocolTcp ? "TCP" : "UDP")} {source} -> {destination}");
                if (ip.Protocol == IPv4.ProtocolTcp)
                    description.Append($", seq={BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(offset + 4))}, flags=0x{frame[offset + 13]:X2}");
                else
                    description.Append($", length={BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(offset + 4))}");
            }
            else if (ip.Protocol == IPv4.ProtocolIcmp)
            {
                if (ip.PayloadLength < 4)
                    return null;
                description.Append($"\nICMP type={frame[ip.PayloadOffset]}, code={frame[ip.PayloadOffset + 1]}");
            }
        }
        else if (etherType == IPv4.EtherTypeArp)
        {
            if (frame.Length < 22 || frame.Length < 22 + 2 * (frame[18] + frame[19]))
                return null;
            description.Append($"\nARP operation={BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(20))}");
            if (frame[18] == 6 && frame[19] == 4)
                description.Append($", {IPv4.ReadAddress(frame, 28)} -> {IPv4.ReadAddress(frame, 38)}");
        }
        return description.ToString();
    }
}
