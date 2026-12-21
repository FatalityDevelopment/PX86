using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;

namespace PX86.SNESEmulator.Debugger;

public sealed unsafe class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "snes";
    public override string Name => "SNES";
    public override Processor[] Processors { get; } =
    [
        new("scpu", "S-CPU", "65816", 24, [new("a", 16, 0), new("x", 16, 1), new("y", 16, 2),
            new("s", 16, 3), new("d", 16, 4), new("pc16", 16, 5), new("pc", 24, 32),
            new("p", 8, 0, 1), new("pbr", 8, 1, 1), new("dbr", 8, 2, 1), new("e", 1, 3, 1, Writable: false)]),
        new("smp", "SMP", "spc700", 16, [new("a", 8, 0), new("x", 8, 1), new("y", 8, 2),
            new("sp", 8, 3), new("p", 8, 0, 1), new("pc", 16, 32)], 1, InstructionBytes: 1),
        new("gsu", "GSU", "gsu", 24, [.. Bank("r", 16, 16, writableCount: 14),
            new("pc", 24, 32, Writable: false)], 2)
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
    public override string Title => Debugger.scpu?.bus.cartridge.Title ?? "";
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

    public override MemorySpace[] Spaces { get; } = [new("scpu", 0, 1 << 24, true)];
    public override byte[] Read(uint address, byte length) => Debugger.Read(address, length);
    public override bool Write(uint address, byte[] data) => Debugger.Write(address, data, (byte)data.Length);

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        bool valid = true;
        if (processor == 0 && Debugger.scpu != null && Debugger.scpu.runState != null)
        {
            var cpu = Debugger.scpu;
            if (category == 0 && index <= 5)
            {
                if (writing)
                {
                    cpu.GPr[index].u16 = (ushort)value;
                    if (index == SCPU.SCPU.S && cpu.runState->Emulation)
                        cpu.GPr[index].u16 = (ushort)(0x100 | (byte)value);
                    if ((index == SCPU.SCPU.X || index == SCPU.SCPU.Y) && (*cpu.P & SCPU.SCPU.FLAG_X) != 0)
                        cpu.GPr[index].u8H = 0;
                    cpu.runState->GlobalIndex = uint.MaxValue;
                }
                else value = cpu.GPr[index].u16;
            }
            else if (category == 0 && index == 32)
            {
                if (writing) { cpu.Position = (uint)value; cpu.runState->GlobalIndex = uint.MaxValue; }
                else value = cpu.Position;
            }
            else if (category == 1 && index <= 3)
            {
                if (writing)
                {
                    switch (index)
                    {
                        case 0:
                            *cpu.P = (byte)value;
                            if (cpu.runState->Emulation) *cpu.P |= SCPU.SCPU.FLAG_M | SCPU.SCPU.FLAG_X;
                            if ((*cpu.P & SCPU.SCPU.FLAG_X) != 0)
                            {
                                cpu.GPr[SCPU.SCPU.X].u8H = 0;
                                cpu.GPr[SCPU.SCPU.Y].u8H = 0;
                            }
                            break;
                        case 1: *cpu.PBR = (byte)value; break;
                        case 2: *cpu.DBR = (byte)value; break;
                        default: valid = false; break;
                    }
                    cpu.runState->GlobalIndex = uint.MaxValue;
                }
                else value = index switch { 0 => *cpu.P, 1 => *cpu.PBR, 2 => *cpu.DBR, _ => cpu.runState->Emulation ? 1u : 0u };
            }
            else valid = false;
        }
        else if (processor == 1 && Debugger.smp != null && Debugger.smp.runState != null)
        {
            var cpu = Debugger.smp;
            if (category == 0 && (index <= 4 || index == 32))
            {
                int register = index == 32 ? SMP.SMP.PC : index;
                if (writing)
                {
                    if (register == SMP.SMP.PC) cpu.GPr[register].u16 = (ushort)value;
                    else cpu.GPr[register].u8 = (byte)value;
                    cpu.runState->GlobalIndex = cpu.GPr[SMP.SMP.PC].u16;
                }
                else value = register == SMP.SMP.PC ? cpu.GPr[register].u16 : cpu.GPr[register].u8;
            }
            else if (category == 1 && index == 0)
            {
                if (writing) *cpu.P = (byte)value;
                else value = *cpu.P;
            }
            else valid = false;
        }
        else if (processor == 2 && Debugger.gsu != null && Debugger.gsu.GPr != null)
        {
            var cpu = Debugger.gsu;
            if (category == 0 && index < 16)
            {
                if (writing && index < 14) cpu.GPr[index].u16 = (ushort)value;
                else if (writing) valid = false; // R14/R15 alter the fetch pipelines.
                else value = cpu.GPr[index].u16;
            }
            else if (category == 0 && index == 32 && !writing)
                value = ((uint)cpu.programBank << 16) | (ushort)(cpu.GPr[15].u16 - 1);
            else valid = false;
        }
        else valid = false;

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 2;
    public override Control[] Controls { get; } =
        [new("up"), new("right"), new("down"), new("left"), new("x"), new("a"), new("b"), new("y"), new("select"), new("start"), new("l"), new("r")];

    public override bool ReadInput(int port, Span<byte> values) => Input(port, values, default);

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release) =>
        Input(port, default, values);

    private static bool Input(int port, Span<byte> values, ReadOnlySpan<byte> replacement)
    {
        if (Debugger.scpu == null) return false;
        var pad = Debugger.scpu.bus.controllers;
        ReadOnlySpan<ushort> masks = [HWController.Controller.Up,
            HWController.Controller.Right,
            HWController.Controller.Down,
            HWController.Controller.Left,
            HWController.Controller.X,
            HWController.Controller.A,
            HWController.Controller.B,
            HWController.Controller.Y,
            HWController.Controller.Select,
            HWController.Controller.Start,
            HWController.Controller.L,
            HWController.Controller.R];
        int buttons = pad.Buttons[port];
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
