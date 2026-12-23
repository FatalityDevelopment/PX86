using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.Debugger;

public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "n64";
    public override string Name => "Nintendo 64";
    public override Processor[] Processors { get; } =
    [
        new("vr4300", "VR4300", "mips-vr4300", 32, [.. Mips(64), new("pc", 64, 32, Group: "special"),
            new("hi", 64, 33, Group: "special"), new("lo", 64, 34, Group: "special"),
            .. Bank("cop0.", 32, 64, 1, "cop0", 0), .. Bank("f", 32, 64, 2, "fpu"),
            new("fcr31", 32, 31, 3, "fpu")], 0, true, 4),
        new("rsp", "RSP", "rsp", 12, [.. Mips(32), new("pc", 32, 32, Group: "special"),
            .. Bank("vec", 32, 128, 2, "vector")], 1, true, 4)
    ];

    public override bool InstallsBreakpoints => true;
    public override bool CanBreak(int processor) => processor is 0 or 1;
    public override int BreakpointCpu
    {
        get
        {
            if (!backend.paused) return -1;
            var cpu = Debugger.cpu;
            if (cpu != null && cpu.runState != null && cpu.BreakpointResume != null)
            {
                int index = cpu.BreakpointIndex(cpu.runState->GlobalIndex << 2);
                if (index >= 0 && cpu.BreakpointResume == cpu.Breakpoints + index) return 0;
            }
            var rsp = Debugger.rsp;
            return rsp != null && rsp.BreakpointResume != null && rsp.BreakpointResume == rsp.Breakpoints + ((rsp.State->PC >> 2) & 1023) ? 1 : -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    public override bool Running => backend.running;
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public override bool SupportsStack => true;
    // The RSP keeps no stack: where it is, and its link register.
    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor == 0 && Debugger.cpu != null && Debugger.cpu.runState != null) Debugger.cpu.StackTrace(frames);
        else if (processor == 1 && Debugger.rsp != null && Debugger.rsp.State != null)
        {
            frames.Add((0, Debugger.rsp.State->PC, 0, 0));
            frames.Add((0, Debugger.rsp.State->Gpr[31] & 0xFFC, 0, 0));
        }
        else return false;
        return true;
    }
    public override string Title => Debugger.cpu?.bus.cartridge.Title ?? "";
    public override string GamePath => backend.loadedGameFile ?? "";
    public override string StatePath(int slot)
    {
        string directory = SaveStates.SaveState.StateDirectory(GamePath);
        return directory.Length == 0 ? "" : System.IO.Path.Combine(directory, $"Slot{slot}.sav");
    }

    public override bool Step(int processor) => Debugger.CpuStep(processor);

    // The CPUs' buses, then the memories the VR4300 executes from.
    public override MemorySpace[] Spaces { get; } =
        [new("vr4300", 0, 1UL << 32, true), new("rsp", 1, 4096, true, 0x04001000),
         new("rdram", 0, RAM.RDRAMSize, true, 0, false), new("sp", 0, (ulong)CPU.SPICacheEntries << 2, true, CPU.SPPhysicalBase, false)];
    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        // RDRAM and the SP memories, in guest byte order.
        byte* memory = space == 2 ? RAM.RDRAMPtr : space == 3 ? UnifiedMemory.Base + MemoryLayout.SP_DMEM : null;
        ulong size = space == 2 ? RAM.RDRAMSize : (ulong)CPU.SPICacheEntries << 2;
        if (memory == null || offset > size || (ulong)destination.Length > size - offset) return false;
        for (int i = 0; i < destination.Length; i++)
            destination[i] = memory[(offset + (ulong)i) ^ 3];
        return true;
    }
    // RDRAM; the SP space is DMEM, then IMEM.
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => space switch
    {
        2 => (0, offset), 3 => (offset < 4096 ? 1 : 2, offset & 4095), _ => (-1, 0)
    };
    // The RSP's own bus is IMEM at its physical address.
    public override bool Write(uint address, byte[] data) => address >= 0x04001000 && address + (uint)data.Length <= 0x04002000
        ? backend.DebuggerWindow!.WriteMemory(2, address & 4095, data) : base.Write(address, data);
    public override ulong PhysicalKey(int processor, uint address)
    {
        // The RSP runs from IMEM, the upper half of the SP memories.
        if (processor == 1) return address < RAM.SPMemorySize ? (4UL << 32) | (RAM.SPMemorySize + address) : 0;
        var cpu = Debugger.cpu;
        if (processor != 0 || cpu == null) return 0;
        int index = cpu.BreakpointIndex(unchecked((ulong)(long)(int)address));
        return index < 0 ? 0 : index < CPU.RDRAMICacheEntries ? (3UL << 32) | ((ulong)index << 2)
            : (4UL << 32) | ((ulong)(index - CPU.RDRAMICacheEntries) << 2);
    }
    public override byte[] Read(uint address, byte length) => Debugger.Read(address, length);

    // Memory watches: by VR4300 address (each page through the TLB map as it stands), or by
    // RDRAM offset; watched on every alias of those bytes, for the CPU and the devices. The SP
    // memories take none.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        var cpu = Debugger.cpu;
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
                for (ulong at = address, end = address + length; at < end;)
                {
                    ulong next = Math.Min((at | 0xFFF) + 1, end);
                    if (!cpu.tlb.Peek(unchecked((ulong)(long)(int)(uint)at), out uint physical) ||
                        physical >= RAM.RDRAMSize)
                        return false;
                    Add(physical, (uint)(next - at), at);
                    at = next;
                }
                break;
            case 2:
                if (address + length > RAM.RDRAMSize) return false;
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
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value) => MemoryWatches.HitValue(value);

    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        if (!base.Translate(processor, address, write, out space, out offset)) return false;
        // Not RDRAM the console does not have, nor a page mapped only for reading.
        return processor != 0 || (space != 2 || offset < RAM.InstalledRDRAMSize) &&
            Debugger.cpu!.tlb.Peek(unchecked((ulong)(long)(int)address), out _, write);
    }

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        bool valid = true;
        if (processor == 0 && Debugger.cpu != null && Debugger.cpu.runState != null)
        {
            var cpu = Debugger.cpu;
            if (category == 0 && index < 32 && cpu.GPr != null)
            {
                if (writing && index != 0) cpu.GPr[index].u64 = value;
                else if (writing) valid = false;
                else value = index == 0 ? 0 : cpu.GPr[index].u64;
            }
            else if (category == 0 && index == 32)
            {
                if (writing)
                {
                    if ((value & 3) != 0) return false;
                    cpu.runState->GlobalIndex = value >> 2;
                    cpu.runState->BranchPending = 0;
                    cpu.runState->SkipDelay = 0;
                    cpu.runState->ExecRAM = null;
                }
                else value = cpu.runState->GlobalIndex << 2;
            }
            else if (category == 0 && (index == 33 || index == 34) && cpu.HIlo != null)
            {
                if (writing) cpu.HIlo[index - 33].u64 = value;
                else value = cpu.HIlo[index - 33].u64;
            }
            else if (category == 1 && index < 32 && !writing && cpu.CPr != null)
                value = cpu.CPr[index];
            else if (category == 2 && index < 32)
            {
                if (writing) cpu.FPU_REGISTERS[index] = value;
                else value = cpu.FPU_REGISTERS[index];
            }
            else if (category == 3 && index == 31)
            {
                if (writing) cpu.runState->FCR31 = (uint)value & 0x0183FFFF;
                else value = cpu.runState->FCR31;
            }
            else valid = false;
        }
        else if (processor == 1 && Debugger.rsp != null && Debugger.rsp.State != null)
        {
            var state = Debugger.rsp.State;
            if (category == 0 && index < 32)
            {
                if (writing && index != 0) state->Gpr[index] = (uint)value;
                else if (writing) valid = false;
                else value = index == 0 ? 0 : state->Gpr[index];
            }
            else if (category == 0 && index == 32)
            {
                if (writing)
                {
                    if ((value & 3) != 0 || value > 0xFFC) return false;
                    state->PC = (uint)value;
                    state->IsBranching = 0;
                }
                else value = state->PC;
            }
            else if (category == 2 && index < 32)
            {
                if (writing) bytes[..16].CopyTo(new Span<byte>(state->Vector + index * 8, 16));
                else new ReadOnlySpan<byte>(state->Vector + index * 8, 16).CopyTo(bytes);
                return true;
            }
            else valid = false;
        }
        else valid = false;

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 1;
    public override Control[] Controls { get; } =
        [new("up"), new("right"), new("down"), new("left"), new("cup"), new("b"), new("a"), new("cleft"), new("start"), new("l"), new("z"), new("r"), new("cdown"), new("cright"), new("stick-x", true), new("stick-y", true)];

    private static readonly ushort[] ControlBits =
    [
        HWController.Controller.Up, HWController.Controller.Right, HWController.Controller.Down, HWController.Controller.Left,
        HWController.Controller.CUp, HWController.Controller.B, HWController.Controller.A, HWController.Controller.CLeft,
        HWController.Controller.Start, HWController.Controller.L, HWController.Controller.Z, HWController.Controller.R,
        HWController.Controller.CDown, HWController.Controller.CRight
    ];
    private const int StickX = 14, StickY = 15;

    // The stick reports up as positive; axes here have down positive, on every console.
    public override bool ReadInput(int port, Span<byte> values)
    {
        if (port != 0 || Debugger.cpu == null) return false;
        int state = Debugger.cpu.bus.pif.controller.LastState;
        for (int i = 0; i < ControlBits.Length; i++) values[i] = (state & ControlBits[i]) != 0 ? (byte)255 : (byte)0;
        values[StickX] = (byte)((sbyte)(state >> 16) + 128);
        values[StickY] = (byte)Math.Clamp(128 - (sbyte)(state >> 24), 0, 255);
        return true;
    }

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if (port != 0 || Debugger.cpu == null) return false;
        int bits = 0, value = 0;
        if (!release)
        {
            for (int i = 0; i < ControlBits.Length; i++)
                if ((mask & (1u << i)) != 0)
                {
                    bits |= ControlBits[i];
                    if (values[i] != 0) value |= ControlBits[i];
                }
            if ((mask & (1u << StickX)) != 0)
            {
                bits |= 0xFF << 16;
                value |= (byte)(values[StickX] - 128) << 16;
            }
            if ((mask & (1u << StickY)) != 0)
            {
                bits |= 0xFF << 24;
                value |= (byte)Math.Min(127, 128 - values[StickY]) << 24;
            }
        }
        Debugger.cpu.bus.pif.controller.Inject(bits, value);
        return true;
    }
}
