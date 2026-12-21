using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;

namespace PX86.GBCEmulator.Debugger;

public sealed unsafe class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "gbc";
    public override string Name => "Game Boy Color";
    public override Processor[] Processors { get; } =
    [
        new("sm83", "SM83", "sm83", 16, [new("b", 8, 0), new("c", 8, 1), new("d", 8, 2),
            new("e", 8, 3), new("h", 8, 4), new("l", 8, 5), new("a", 8, 7), new("f", 8, 8),
            new("sp", 16, 9), new("pc", 16, 32)])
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

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        bool valid = true;
        var cpu = Debugger.cpu;
        if (processor != 0 || category != 0 || cpu == null || cpu.runState == null || cpu.GPr == null)
            return false;
        if (index <= 5 || index == 7 || index == 8)
        {
            if (writing) cpu.GPr[index] = index == 8 ? (byte)(value & 0xF0) : (byte)value;
            else value = cpu.GPr[index];
        }
        else if (index == 9)
        {
            if (writing) cpu.SP = (ushort)value;
            else value = cpu.SP;
        }
        else if (index == 32)
        {
            if (writing)
            {
                cpu.Position = (ushort)value;
                cpu.runState->GlobalIndex = cpu.Position;
                cpu.HaltBug = false;
            }
            else value = cpu.Position;
        }
        else valid = false;

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 1;
    public override Control[] Controls { get; } =
        [new("up"), new("right"), new("down"), new("left"), new("b"), new("a"), new("select"), new("start")];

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
            HWController.Controller.Start];
        int buttons = System.Threading.Volatile.Read(ref pad.buttons);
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
