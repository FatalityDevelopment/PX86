using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;

namespace PX86.NESEmulator.Debugger;

public sealed unsafe class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "nes";
    public override string Name => "NES";
    public override Processor[] Processors { get; } =
    [
        new("cpu", "RP2A03", "6502", 16, [new("a", 8, 0), new("x", 8, 1), new("y", 8, 2),
            new("sp", 8, 3), new("p", 8, 4), new("pc", 16, 32)])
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
        if (processor != 0 || category != 0 || cpu == null || cpu.runState == null)
            return false;
        if (writing)
        {
            switch (index)
            {
                case 0: cpu.A = (byte)value; break;
                case 1: cpu.X = (byte)value; break;
                case 2: cpu.Y = (byte)value; break;
                case 3: cpu.SP = (byte)value; break;
                case 4: cpu.P = (byte)((value | CPU.CPU.Unused) & ~(ulong)CPU.CPU.Break); break;
                case 32: cpu.PC = (ushort)value; cpu.runState->GlobalIndex = cpu.PC; break;
                default: valid = false; break;
            }
        }
        else
        {
            value = index switch
            {
                0 => cpu.A, 1 => cpu.X, 2 => cpu.Y, 3 => cpu.SP, 4 => cpu.P, 32 => cpu.PC,
                _ => ulong.MaxValue
            };
            valid = value != ulong.MaxValue;
        }

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 2;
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
        int buttons = pad.buttons[port];
        if (replacement.IsEmpty)
        {
            for (int i = 0; i < masks.Length; i++)
                values[i] = (buttons & masks[i]) != 0 ? (byte)255 : (byte)0;
            return true;
        }
        buttons = 0;
        for (int i = 0; i < masks.Length; i++)
            if (replacement[i] != 0) buttons |= masks[i];
        pad.SetButtons((byte)port, (byte)buttons);
        return true;
    }
}
