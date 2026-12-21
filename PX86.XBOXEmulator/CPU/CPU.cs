using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    public sealed unsafe partial class CPU : IDisposable
    {
        internal const int SliceCycles = 5106;
        public readonly TLB memory;
        public CPU()
        {
            memory = new TLB(this);
        }
        private void* stateBacking;
        internal RuntimeState* runState;
        private void* fpBacking;
        public delegate* unmanaged<int, int> RunX86Chain;
        internal int RunSlice(int budget, HWController.HWController hw)
        {
            bool metrics = SystemMetrics.Enabled;
            if (runState->FastLogCount >= FastLogCapacity) JITx86_x86ia32.CompactFastLog();
            int cycles = RunChain(budget, 0, hw);
            // Exactly like a DSP DMA boundary: only a real external device
            // request returns early. Keep the original fixed slice budget.
            while (cycles >= 0 && runState->HardwareRequest != 0)
            {
                long busStart = 0;
                if (metrics)
                {
                    switch (runState->HardwareRequest)
                    {
                        case BusRead: SystemMetrics.BusReads++; break;
                        case BusWrite: SystemMetrics.BusWrites++; break;
                        case PortRead: SystemMetrics.PortReads++; break;
                        case PortWrite: case PortWriteResume: SystemMetrics.PortWrites++; break;
                        case InterruptBoundary: SystemMetrics.InterruptAcks++; break;
                    }
                    if ((SystemMetrics.BusServiceRequests++ & 255) == 0)
                    {
                        if (runState->HardwareRequest == BusRead)
                            SystemMetrics.SampleBusRead(runState->PC, runState->BusAddress);
                        busStart = Stopwatch.GetTimestamp();
                    }
                }
                int bus = hw.ServiceNativeBus(this, cycles);
                if (busStart != 0)
                {
                    SystemMetrics.BusServiceTicks += Stopwatch.GetTimestamp() - busStart;
                    SystemMetrics.BusServiceSamples++;
                }
                if (bus < 0) { cycles = bus; break; }
                if (cycles >= budget) break;
                cycles = RunChain(budget, cycles, hw);
            }
            return cycles;
        }
        // A string element with a device operand leaves the chain unexecuted
        // (NativeMemoryUnavailable); the bus performs it and the slice goes on.
        private int RunChain(int budget, int cycles, HWController.HWController hw)
        {
            while (true)
            {
                ulong before = runState->TotalCycles;
                // Fast entries of pages GPU tracking marked since the chain last ran.
                JITx86_x86ia32.FlushFastClears();
                int ran = RunX86Chain(budget - cycles);
                if (ran >= 0) return cycles + ran;
                int spent = (int)(runState->TotalCycles - before);
                if (runState->NativeFailure != NativeMemoryUnavailable || !hw.StringDeviceElement(this, cycles + spent)) return ran;
                cycles += spent + 1;
                if (cycles >= budget || runState->HardwareRequest != 0) return cycles;
            }
        }
        public string LastError = string.Empty;
        internal readonly ulong[] ExceptionCounts = GC.AllocateArray<ulong>(256, pinned: true);
        internal uint LastExceptionPC => runState->LastExceptionPC;
        internal int LastExceptionVector => runState->LastExceptionVector;
        public ulong RetiredInstructions => runState->RetiredInstructions;
        public ulong TotalCycles => runState->TotalCycles;
        public bool Initialized => runState != null;
        internal bool NativeDataAligned => ((runState->MainRAM | runState->FlashBacking) & 15) == 0;

        // Allocate pinned CPU/physical memory and native code cache. Firmware
        // selection and reset occur at Start, not during backend registration.
        public int Init()
        {
            if (Initialized) return 0;
            if (memory.ram.MainAddress == 0)
            { LastError = "Xbox UMA backing must be initialized before the CPU."; return HardwareUnavailable; }
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            { LastError = "Xbox native chain requires Windows x64."; return HardwareUnavailable; }
            if (!X86Base.IsSupported || (uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax < 0x80000001u ||
                (X86Base.CpuId(unchecked((int)0x80000001), 0).Ecx & 1) == 0)
            { LastError = "Xbox native chain requires long-mode LAHF/SAHF."; return HardwareUnavailable; }
            if (NativeDMA.Init() < 0)
            { LastError = "Xbox native DMA copier initialization failed."; return HardwareUnavailable; }
            // RuntimeState and the fast translation tables share one zeroed
            // allocation so emitted code reaches both from R12.
            stateBacking = NativeMemory.AlignedAlloc(StateAllocation, 64);
            if (stateBacking == null) { LastError = "Xbox CPU state allocation failed."; return HardwareUnavailable; }
            NativeMemory.Clear(stateBacking, StateAllocation);
            runState = (RuntimeState*)stateBacking;
            fpBacking = NativeMemory.AlignedAlloc(1536, 16);
            if (fpBacking == null) { LastError = "Xbox floating-point state allocation failed."; Dispose(); return HardwareUnavailable; }
            runState->HostFP = (nint)fpBacking; runState->GuestFP = (nint)((byte*)fpBacking + 512); runState->TempFP = (nint)((byte*)fpBacking + 1024);
            GPr = runState->GPR;
            memory.Init(runState);
            if (JITx86_x86ia32.Init(this) < 0) { Dispose(); return HardwareUnavailable; }
            Reset();
            return 0;
        }
        public void Reset(bool firmware = false)
        {
            JITx86_x86ia32.Invalidate();
            nint mainRAM = runState->MainRAM, ramCache = runState->RAMCache,
                romCache = runState->ROMCache, flash = runState->FlashBacking,
                map = runState->TLB, code = runState->CodePages, recovery = runState->RecoveryBase,
                heads = runState->JitHeads, owners = runState->JitOwners;
            *runState = default;
            NativeMemory.Clear((byte*)runState + FastReadOffset, (nuint)(FastLogOffset - FastReadOffset));
            JITx86_x86ia32.ClearReturnStack(runState);
            JITx86_x86ia32.ClearTargetCache(runState);
            runState->HostFP = (nint)fpBacking; runState->GuestFP = (nint)((byte*)fpBacking + 512); runState->TempFP = (nint)((byte*)fpBacking + 1024);
            NativeMemory.Clear(fpBacking, 1536);
            *(ushort*)runState->GuestFP = 0x037F; // all x87 exceptions masked, extended precision
            *(uint*)((byte*)runState->GuestFP + 24) = 0x1F80; // architectural MXCSR reset
            runState->MainRAM = mainRAM;
            runState->RAMCache = ramCache;
            runState->ROMCache = romCache;
            runState->FlashBacking = flash;
            runState->TLB = map;
            runState->CodePages = code;
            runState->RecoveryBase = recovery;
            runState->JitHeads = heads;
            runState->JitOwners = owners;
            memory.Reset();
            ResetSystem(firmware);
            EFLAGS = 2; LastError = string.Empty;
            Array.Clear(ExceptionCounts);
            fixed (ulong* counters = ExceptionCounts) runState->ExceptionCounters = (nint)counters;
            runState->LastExceptionVector = -1;
            runState->AcknowledgedIRQ = -1;
            runState->NativeFirmware = firmware ? 1 : 0;
            runState->NativeROMReady = firmware && HasROM ? 1 : 0;
            JITx86_x86ia32.ResetCodeWriteHistory();
            JITx86_x86ia32.ClearHookState();
            JITx86_x86ia32.ResetCompileMetrics();
            HWController.HWController.instance?.pic.Bind(runState);
        }
        public void Dispose()
        {
            RunX86Chain = null;
            if (runState != null) HWController.HWController.instance?.pic.Bind(null);
            JITx86_x86ia32.Dispose(this);
            memory.Dispose();
            GPr = null;
            runState = null;
            if (fpBacking != null) { NativeMemory.AlignedFree(fpBacking); fpBacking = null; }
            if (stateBacking != null) { NativeMemory.AlignedFree(stateBacking); stateBacking = null; }
        }
    }
}
