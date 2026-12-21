using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;

namespace PX86.GBASPEmulator.Debugger;

public sealed unsafe class Grpc : GrpcAdapter
{
    public override string SystemId => "gbasp";
    public override string Name => "Game Boy Advance SP";
    public override Processor[] Processors { get; } =
    [
        new("arm7", "ARM7TDMI", "arm-v4t", 32, [])
    ];

    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<uint, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, uint address) => Debugger.SetBreakPoint(processor, address, 1, 8);
    public override bool RemoveBreakpoint(int processor, uint address) => Debugger.ClearBreakPoint(processor, address);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);
}
