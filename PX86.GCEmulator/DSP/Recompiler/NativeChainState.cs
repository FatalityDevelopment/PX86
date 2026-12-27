using System;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {
        private GCHandle dspNativeContextPin, dspStacksPin, dspDepthPin, dspControlPin;
        private readonly JITx86_DSP.ChainState[] dspNativeContext = new JITx86_DSP.ChainState[1];
        internal JITx86_DSP.ChainState* nativeState;
        internal delegate* unmanaged<nint, long, long> NativeChain;

        // This is an independent execution mode, not a replacement for RunX()
        // and never permitted to call the interpreter on a compilation miss.
        public long RunX86Chain(long cycles)
        {
            if (cycles <= 0) return 0;
            if (NativeChain == null && !InitializeNativeChain()) return HardwareUnavailable;
            long idle = JITx86_DSP.RunIdleTurns(this, cycles);
            if (idle < 0 || idle == cycles) return idle;
            long retired = NativeChain((nint)nativeState, cycles - idle);
            if (retired < 0 && retired != BreakPointOperation)
                LastError = string.IsNullOrEmpty(LastError) ?
                    $"DSP native recompiler error {retired} at 0x{unchecked((ushort)(runState->BaseAddress + runState->GlobalIndex)):X4}." : LastError;
            return retired < 0 ? retired : retired + idle;
        }

        private bool InitializeNativeChain()
        {
            if (nativeState == null)
            {
                dspStacksPin = GCHandle.Alloc(RAM.DSP_STACKS, GCHandleType.Pinned);
                dspDepthPin = GCHandle.Alloc(RAM.DSP_STACK_DEPTH, GCHandleType.Pinned);
                dspControlPin = GCHandle.Alloc(RAM.HW_REGS, GCHandleType.Pinned);
                dspNativeContextPin = GCHandle.Alloc(dspNativeContext, GCHandleType.Pinned);
                nativeState = (JITx86_DSP.ChainState*)dspNativeContextPin.AddrOfPinnedObject();
                nativeState->Registers = (nint)R;
                nativeState->Runtime = (nint)runState;
                nativeState->DataMap = (nint)tlb.dspDataMapPointer;
                nativeState->InstructionMap = (nint)tlb.dspInstructionMapPointer;
                nativeState->WidthTable = (nint)PX86.DSP16.NativeWidthTable;
                nativeState->HWRegisters = dspControlPin.AddrOfPinnedObject();
                nativeState->RamCache = (nint)ramInstructions;
                nativeState->RomCache = (nint)romInstructions;
                nativeState->Stacks = dspStacksPin.AddrOfPinnedObject();
                nativeState->StackDepth = dspDepthPin.AddrOfPinnedObject();
                JITx86_DSP.InitializeTargetMap(nativeState);
            }
            return JITx86_DSP.InitializeChain(this);
        }

        internal void ResetNativeCache()
        {
            if (nativeState != null)
            {
                JITx86_DSP.DisposeChain(this);
                NativeChain = null;
                *nativeState = default;
                nativeState->Registers = (nint)R;
                nativeState->Runtime = (nint)runState;
                nativeState->DataMap = (nint)tlb.dspDataMapPointer;
                nativeState->InstructionMap = (nint)tlb.dspInstructionMapPointer;
                nativeState->WidthTable = (nint)PX86.DSP16.NativeWidthTable;
                nativeState->HWRegisters = dspControlPin.AddrOfPinnedObject();
                nativeState->RamCache = (nint)ramInstructions;
                nativeState->RomCache = (nint)romInstructions;
                nativeState->Stacks = dspStacksPin.AddrOfPinnedObject();
                nativeState->StackDepth = dspDepthPin.AddrOfPinnedObject();
                JITx86_DSP.InitializeTargetMap(nativeState);
            }
            JITx86_DSP.ClearNativeCache(this);
        }

        private void DisposeNativeChain()
        {
            JITx86_DSP.DisposeChain(this);
            NativeChain = null;
            JITx86_DSP.ClearNativeCache(this);
            if (dspNativeContextPin.IsAllocated) dspNativeContextPin.Free();
            if (dspStacksPin.IsAllocated) dspStacksPin.Free();
            if (dspDepthPin.IsAllocated) dspDepthPin.Free();
            if (dspControlPin.IsAllocated) dspControlPin.Free();
            nativeState = null;
        }
    }
}
