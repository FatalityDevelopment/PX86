using PX86;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class IPU
    {
        internal nint x86CodeBase;
        internal int x86CodeSize;

        private bool x86Ready
        {
            get => state != null && state->X86Ready != 0;
            set => state->X86Ready = value ? (byte)1 : (byte)0;
        }

        internal const uint IPUX86_EVENT_IRQ = 1u << 0;
        internal const uint IPUX86_EVENT_DMA_TO = 1u << 1;
        internal const uint IPUX86_EVENT_DMA_FROM = 1u << 2;
        internal const uint IPUX86_EVENT_DECODE_START = 1u << 3;

        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, uint> X86Read32;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, ulong> X86Read64;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, uint, uint> X86Write32;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, ulong, uint> X86Write64;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, ulong, ulong, uint> X86Write128;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, ulong*, ulong*, uint> X86Read128;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, byte*, uint, uint, uint> X86DmaTo;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, byte*, uint, uint, uint> X86DmaFrom;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, uint> X86NotifyFromReady;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, uint> X86ResumeCommand;
        internal delegate* unmanaged[SuppressGCTransition]<IPUState*, void> X86RebuildVq;

        public bool X86Ready => x86Ready;

        // Direct EE-JIT ABI. These are immutable raw addresses, assigned exactly once by
        // the IPU constructor after the C# x64 emitter links the native slab. There are no
        // property getters in the JIT hot path: emitted EE code uses these cached addresses
        // directly.
        //   x86Read : RCX=IPUState*, EDX=offset                 -> EAX=value
        //   x86Write: RCX=IPUState*, EDX=offset, R8D=value      -> EAX=event mask
        public readonly nint x86State;
        public readonly nint x86Read;
        public readonly nint x86Write;
        public readonly nint x86EventFlags;

        public readonly nint x86Read64;
        public readonly nint x86Read128;
        public readonly nint x86Write64;
        public readonly nint x86Write128;
        public readonly nint x86DmaTo;
        public readonly nint x86DmaFrom;

        public const int x86EventFlagsOffset = IPUState.EventFlagsOffset;
        public const int x86LogicalStateBytes = IPUState.LogicalBytes;

        public void InitializeX86()
        {
            if (x86Ready)
                return;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("IPU x86 backend requires Windows x64.");

            if (x86CodeBase == 0)
                throw new InvalidOperationException("IPU x64 code was not emitted by the IPU constructor.");
            IPUx86InitializeTables(state);
            // Current emitted core is the portable x86-64/SSE2 tier.
            state->HostAvx2 = 0;
            x86Ready = true;
        }

        public void ShutdownX86()
        {
            RunX86Mode = false;
            if (!x86Ready)
                return;
            IPUx86FreeTables(state);
            x86Ready = false;
        }


    }
}
