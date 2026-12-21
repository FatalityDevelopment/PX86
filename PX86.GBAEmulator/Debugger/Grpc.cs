using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;

namespace PX86.GBAEmulator.Debugger;

public sealed unsafe class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "gba";
    public override string Name => "Game Boy Advance";
    public override Processor[] Processors { get; } =
    [
        new("arm7", "ARM7TDMI", "arm-v4t", 32, [.. Bank("r", 13, 32), new("sp", 32, 13, Alias: "r13"),
            new("lr", 32, 14, Alias: "r14"), new("pc", 32, 32, Alias: "r15"),
            new("cpsr", 32, 0, 1, "status"), new("spsr", 32, 1, 1, "status")], InstructionBytes: 4)
    ];

    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<uint, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, uint address) => Debugger.SetBreakPoint(processor, address, 1, 8);
    public override bool RemoveBreakpoint(int processor, uint address) => Debugger.ClearBreakPoint(processor, address);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    public override bool Running => backend.running;
    public override bool SupportsStep => true;
    public override bool SupportsStepOver => true;
    public override bool SupportsGameplayControls => true;
    public override string Title => Debugger.cpu?.bus.cartridge.Title ?? "";
    public override string GamePath => backend.loadedGameFile ?? "";
    public override string StatePath(int slot)
    {
        string directory = SaveStates.SaveState.StateDirectory(GamePath);
        return directory.Length == 0 ? "" : System.IO.Path.Combine(directory, $"Slot{slot}.sav");
    }

    public override bool Step(int processor, bool over)
    {
        if (!over) return Debugger.CpuStep(processor);
        Debugger.CpuStepOver(processor);
        return true;
    }

    public override MemorySpace[] Spaces { get; } = [new("arm7", 0, 1UL << 32, true)];
    public override byte[] Read(uint address, byte length) => Debugger.Read(address, length);
    public override bool Write(uint address, byte[] data) => Debugger.Write(address, data, (byte)data.Length);

    public override string Isa(int processor) => Debugger.cpu != null && Debugger.cpu.CPSR != null &&
        (*Debugger.cpu.CPSR & CPU.CPU.T) != 0 ? "thumb" : "arm-v4t";

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        bool valid = true;
        var cpu = Debugger.cpu;
        if (processor != 0 || cpu == null || cpu.runState == null || cpu.GPr == null || cpu.CPSR == null)
            return false;
        if (category == 0 && (index == 15 || index == 32))
        {
            if (writing)
            {
                uint alignment = (*cpu.CPSR & CPU.CPU.T) != 0 ? 1u : 3u;
                if ((value & alignment) != 0) return false;
                cpu.Position = (uint)value;
                cpu.runState->GlobalIndex = uint.MaxValue;
                cpu.runState->Sequential = false;
            }
            else value = cpu.Position;
        }
        else if (category == 0 && index < 15)
        {
            if (writing) cpu.GPr[index].u32 = (uint)value;
            else value = cpu.GPr[index].u32;
        }
        else if (category == 1 && index == 0)
        {
            if (writing)
            {
                if ((value & 31) is not (0x10 or 0x11 or 0x12 or 0x13 or 0x17 or 0x1B or 0x1F))
                    return false;
                cpu.SetStatus((uint)value);
                cpu.runState->GlobalIndex = uint.MaxValue;
                cpu.runState->Sequential = false;
            }
            else value = *cpu.CPSR;
        }
        else if (category == 1 && index == 1 && cpu.SPSR != null)
        {
            if (writing) *cpu.SPSR = (uint)value;
            else value = *cpu.SPSR;
        }
        else valid = false;

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 1;
    public override Control[] Controls { get; } =
        [new("up"), new("right"), new("down"), new("left"), new("b"), new("a"), new("select"), new("start"), new("l"), new("r")];

    public override bool ReadInput(int port, Span<byte> values) => Input(port, values, default);

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release) =>
        Input(port, default, values);

    private static bool Input(int port, Span<byte> values, ReadOnlySpan<byte> replacement)
    {
        if (Debugger.cpu == null) return false;
        var pad = Debugger.cpu.bus.controllers;
        ReadOnlySpan<ushort> masks = [HWController.Controller.Up,
            HWController.Controller.Right,
            HWController.Controller.Down,
            HWController.Controller.Left,
            HWController.Controller.B,
            HWController.Controller.A,
            HWController.Controller.Select,
            HWController.Controller.Start,
            HWController.Controller.L,
            HWController.Controller.R];
        int buttons = ~pad.Keys & 0x3FF;
        if (replacement.IsEmpty)
        {
            for (int i = 0; i < masks.Length; i++)
                values[i] = (buttons & masks[i]) != 0 ? (byte)255 : (byte)0;
            return true;
        }
        buttons = 0;
        for (int i = 0; i < masks.Length; i++)
            if (replacement[i] != 0) buttons |= masks[i];
        pad.SetButtons((byte)port, (ushort)buttons);
        return true;
    }
}
