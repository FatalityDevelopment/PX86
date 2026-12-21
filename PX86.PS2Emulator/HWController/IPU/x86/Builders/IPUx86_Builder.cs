using PX86;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.HWController.X86;
using static PX86.PS2Emulator.EE.JITx86;

namespace PX86.PS2Emulator.HWController
{
    internal readonly struct IPUX86Entrypoints
    {
        internal readonly nint Read32;
        internal readonly nint Read64;
        internal readonly nint Read128;
        internal readonly nint Write32;
        internal readonly nint Write64;
        internal readonly nint Write128;
        internal readonly nint DmaTo;
        internal readonly nint DmaFrom;

        internal IPUX86Entrypoints(
            nint read32, nint read64, nint read128,
            nint write32, nint write64, nint write128,
            nint dmaTo, nint dmaFrom)
        {
            Read32 = read32;
            Read64 = read64;
            Read128 = read128;
            Write32 = write32;
            Write64 = write64;
            Write128 = write128;
            DmaTo = dmaTo;
            DmaFrom = dmaFrom;
        }
    }

    internal static unsafe class IPUx86_Builder
    {
        internal static IPUx86BuildContext Init(IPU ipu)
        {
            if (ipu == null) throw new ArgumentNullException(nameof(ipu));
            if (ipu.x86CodeBase != 0) throw new InvalidOperationException("IPU x64 code has already been generated.");
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("IPU x86 backend requires Windows x64.");
            return new IPUx86BuildContext(ipu);
        }

        internal static IPUX86Entrypoints Finish(IPU ipu, IPUx86BuildContext context)
        {
            if (ipu == null || context == null || context.Ipu != ipu)
                throw new InvalidOperationException("Invalid IPU x64 build context.");

            context.EmitAll();
            byte[] codeBytes = context.Assembler.ToArray();
            nint code = (nint)JITx86ExecutableMemory.AllocateRaw(codeBytes);
            if (code == 0) throw new InvalidOperationException("Unable to allocate emitted IPU x64 code.");

            ipu.x86CodeBase = code;
            ipu.x86CodeSize = codeBytes.Length;

            nint Entry(string label) => code + context.Assembler.OffsetOf(label);

            nint read32 = Entry("IPU_Read32");
            nint read64 = Entry("IPU_Read64");
            nint read128 = Entry("IPU_Read128");
            nint write32 = Entry("IPU_Write32");
            nint write64 = Entry("IPU_Write64");
            nint write128 = Entry("IPU_Write128");
            nint dmaTo = Entry("IPU_DmaTo");
            nint dmaFrom = Entry("IPU_DmaFrom");

            ipu.X86Read32 = (delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, uint>)(void*)read32;
            ipu.X86Read64 = (delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, ulong>)(void*)read64;
            ipu.X86Write32 = (delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, uint, uint>)(void*)write32;
            ipu.X86Write64 = (delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, ulong, uint>)(void*)write64;
            ipu.X86Write128 = (delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, ulong, ulong, uint>)(void*)write128;
            ipu.X86Read128 = (delegate* unmanaged[SuppressGCTransition]<IPUState*, uint, ulong*, ulong*, uint>)(void*)read128;
            ipu.X86DmaTo = (delegate* unmanaged[SuppressGCTransition]<IPUState*, byte*, uint, uint, uint>)(void*)dmaTo;
            ipu.X86DmaFrom = (delegate* unmanaged[SuppressGCTransition]<IPUState*, byte*, uint, uint, uint>)(void*)dmaFrom;
            // The native DMAC's IPU channels run these straight.
            DmacNative.IpuCells[1] = (long)dmaTo;
            DmacNative.IpuCells[2] = (long)dmaFrom;
            DmacNative.IpuCells[0] = (long)ipu.state;
            ipu.X86NotifyFromReady = (delegate* unmanaged[SuppressGCTransition]<IPUState*, uint>)(void*)Entry("IPU_NotifyFromReady");
            ipu.X86ResumeCommand = (delegate* unmanaged[SuppressGCTransition]<IPUState*, uint>)(void*)Entry("IPU_ResumeCommand");
            ipu.X86RebuildVq = (delegate* unmanaged[SuppressGCTransition]<IPUState*, void>)(void*)Entry("IPU_RebuildVq");

            var getAbi = (delegate* unmanaged[SuppressGCTransition]<uint>)(void*)Entry("IPU_GetAbiVersion");
            var getStateSize = (delegate* unmanaged[SuppressGCTransition]<uint>)(void*)Entry("IPU_GetStateSize");
            if (getAbi() != 0x00010002u) throw new InvalidOperationException("IPU emitted x64 ABI version mismatch.");
            uint emittedStateSize = getStateSize();
            if (emittedStateSize != (uint)sizeof(IPUState))
                throw new InvalidOperationException($"IPU emitted x64 state layout mismatch: emitted={emittedStateSize} managed={sizeof(IPUState)}.");
            IPUX86Layout.Validate();

            return new IPUX86Entrypoints(
                read32, read64, read128,
                write32, write64, write128,
                dmaTo, dmaFrom);
        }
    }
}
