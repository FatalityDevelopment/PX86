using PX86.XBOXEmulator.SaveStates;
namespace PX86.XBOXEmulator.CPU;
public sealed unsafe partial class CPU
{
    internal void SaveState(BinaryWriter w)
    {
        if (runState->HardwareRequest != 0 || runState->BusPending != 0 || runState->PortPending != 0 || runState->FPLive != 0) throw new IOException("Xbox CPU is not at an architectural boundary.");
        w.Write(FirmwareMode);
        w.Write(runState->PC);
        w.Write(runState->PackedFlags);
        w.Write(runState->SystemFlags);
        w.Write(runState->CR0);
        w.Write(runState->CR2);
        w.Write(runState->CR3);
        w.Write(runState->CR4);
        w.Write(runState->GDTRBase);
        w.Write(runState->GDTRLimit);
        w.Write(runState->IDTRBase);
        w.Write(runState->IDTRLimit);
        w.Write(runState->RetiredInstructions);
        w.Write(runState->TotalCycles);
        w.Write(runState->ClockBase);
        w.Write(runState->TSCOffset);
        w.Write(runState->InterruptShadow);
        w.Write(runState->Halted);
        w.Write(runState->PendingIRQ);
        w.Write(runState->FPInstruction);
        w.Write(runState->FPSelectorOpcode);
        w.Write(runState->FPData);
        w.Write(runState->FPDataSelector);
        w.Write(runState->FPAddress);
        w.Write(runState->LastExceptionVector);
        w.Write(runState->LastExceptionPC);
        StateData.WriteSpan(w, new Span<uint>(runState->GPR, 8));
        StateData.WriteSpan(w, new Span<uint>(runState->DR, 8));
        StateData.WriteSpan(w, new Span<uint>(runState->Segment, 32));
        StateData.WriteSpan(w, new Span<ulong>(runState->MSR, 1044));
        StateData.WriteSpan(w, new Span<byte>(runState->MSRAccess, 1044));
        w.Write(new ReadOnlySpan<byte>((void*)runState->GuestFP, 512));
        StateData.Write(w, ExceptionCounts);
    }
    internal void LoadState(BinaryReader r)
    {
        Reset(r.ReadBoolean());
        runState->PC = r.ReadUInt32();
        runState->PackedFlags = r.ReadUInt32();
        runState->SystemFlags = r.ReadUInt32();
        runState->CR0 = r.ReadUInt32();
        runState->CR2 = r.ReadUInt32();
        runState->CR3 = r.ReadUInt32();
        runState->CR4 = r.ReadUInt32();
        runState->GDTRBase = r.ReadUInt32();
        runState->GDTRLimit = r.ReadUInt32();
        runState->IDTRBase = r.ReadUInt32();
        runState->IDTRLimit = r.ReadUInt32();
        runState->RetiredInstructions = r.ReadUInt64();
        runState->TotalCycles = r.ReadUInt64();
        runState->ClockBase = r.ReadUInt64();
        runState->TSCOffset = r.ReadUInt64();
        runState->InterruptShadow = r.ReadUInt64();
        runState->Halted = r.ReadUInt32();
        runState->PendingIRQ = r.ReadInt32();
        runState->FPInstruction = r.ReadUInt32();
        runState->FPSelectorOpcode = r.ReadUInt32();
        runState->FPData = r.ReadUInt32();
        runState->FPDataSelector = r.ReadUInt32();
        runState->FPAddress = r.ReadUInt32();
        runState->LastExceptionVector = r.ReadInt32();
        runState->LastExceptionPC = r.ReadUInt32();
        StateData.ReadSpan(r, new Span<uint>(runState->GPR, 8));
        StateData.ReadSpan(r, new Span<uint>(runState->DR, 8));
        StateData.ReadSpan(r, new Span<uint>(runState->Segment, 32));
        StateData.ReadSpan(r, new Span<ulong>(runState->MSR, 1044));
        StateData.ReadSpan(r, new Span<byte>(runState->MSRAccess, 1044));
        r.BaseStream.ReadExactly(new Span<byte>((void*)runState->GuestFP, 512));
        StateData.Read(r, ExceptionCounts);
    }
}
