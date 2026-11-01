using PX86;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    // Canonical IPU state image. Both the managed/interpreted implementation and the
    // x86 backend operate directly on this exact storage. Everything before VlcMbAddr
    // is emulated/logical state and is the save-state payload. Everything from
    // VlcMbAddr onward is host acceleration/runtime state and is rebuilt, never saved.
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct IPUState
    {
        internal const int FifoQwords = 8;
        internal const int ReaderCapacity = 4096;
        internal const int StagingQwords = 64;

        // Raw x64 ABI-visible offsets. These are asserted by the builder against the managed
        // layout before x86 mode can run.
        internal const int LogicalBytes = 9168;
        internal const int EventFlagsOffset = 42092;

        // Register-visible state.
        public uint Command;
        public uint Control;
        public uint BitPointer;
        public uint Top;
        public uint ControlOptions;
        public uint CodedBlockPattern;
        public byte StartCodeDetected;
        public byte Busy;
        public byte Error;
        public byte CmdBusy;
        public byte TopBusy;

        // IPU command/resume state.
        public uint PendingCommand;
        public uint LastCmdOp;
        public uint VdecPendingResult;
        public byte CommandPending;
        // Serialized compatibility slot retained at the same native ABI offset.
        // Now used as the IDEC/BDEC deferred-start latch (next HW scheduler tick).
        public byte PendingNeedsFbAdvance;
        public byte CommandStalled;
        public byte InputDataRequested;
        public byte FbConsumed;
        public byte DecodeGatedOnOutput;
        public byte BdecFinishPending;
        public byte DecodeTopPending;
        public byte VdecTopPending;

        // SETVQ / SETIQ command scratch which is architecturally live while stalled.
        public fixed uint VqClut[16];
        public fixed byte QuantMatrix[64];

        // Physical input FIFO.
        public int InputHead;
        public int InputTail;
        public int InputCount;
        public fixed ulong InputFifo[FifoQwords * 2];
        // Retired FIFO-local reader words retained for state compatibility/identity.
        public ulong InputBitBuffer;
        public int InputBitCount;
        public uint InputBitsConsumed;

        // Physical output FIFO.
        public int OutputHead;
        public int OutputTail;
        public int OutputCount;
        public fixed ulong OutputFifo[FifoQwords * 2];
        public ulong OutputBitBuffer;
        public int OutputBitCount;
        public uint OutputBitsConsumed;

        // Shared MPEG2 bitreader state.
        public int ReaderBufferStart;
        public int ReaderBufferBase;
        public int ReaderBufferCount;
        public int ReaderByteHead;
        public int ReaderBitInByte;
        public long ReaderBitsConsumed;
        public long ReaderHardwareBitsConsumed;
        public byte ReaderCheckpointUnderflow;
        public byte ReaderUnderflowed;
        public byte ReaderStartCodeScanActive;
        public byte ReaderPinned;
        public int ReaderCpByteHead;
        public int ReaderCpBitInByte;
        public long ReaderCpBitsConsumed;
        public byte ReaderCpUnderflowed;
        public fixed byte ReaderBytes[ReaderCapacity];

        // MPEG2 decoder persistent state.
        public fixed byte IntraMatrix[64];
        public fixed byte NonIntraMatrix[64];
        public fixed int VqR[16];
        public fixed int VqG[16];
        public fixed int VqB[16];

        public int Th0;
        public int Th1;
        public fixed int DcPred[3];
        public fixed int Block[64];
        public fixed short Macroblock[384];
        public fixed uint Pixels[256];
        public fixed ushort Pixels16[256];
        public fixed ushort PackPixels[256];

        public int StagingHead;
        public int StagingCount;
        public fixed ulong Staging[StagingQwords * 2];
        public byte CommandEmitting;
        public byte OutputStalled;
        public byte InputStalled;
        public byte IsIntraMb;
        public byte FieldDct;
        public int LastCodedBlockPattern;

        // CSC streaming state.
        public int CscM;
        public int CscMbc;
        public int CscInputIndex;
        public byte CscRgb16;
        public byte CscDither;
        public byte CscActive;

        // PACK streaming state.
        public int PackM;
        public int PackMbc;
        public int PackInputIndex;
        public byte PackActive;

        // IDEC state: 0 Start, 1 Macroblock, 2 Output, 3 AddressIncrement.
        public int IdecPhase;
        public int IdecQscale;

        // ---------------- HOST-ONLY TAIL: NEVER SERIALIZE ----------------
        // VlcMbAddr is deliberately the first host-only member; State.cs uses its offset
        // as the exact canonical save-state byte count.
        public nuint VlcMbAddr;
        public nuint VlcMbTypeI;
        public nuint VlcMbTypeP;
        public nuint VlcMbTypeB;
        public nuint VlcMotion;
        public nuint VlcDmVector;
        public nuint VlcCbp;
        public nuint VlcDcLuma;
        public nuint VlcDcChroma;
        public nuint DctLut0;
        public nuint DctLut1;
        public fixed byte VqNearest[32768];
        public fixed int DitherMatrix[16];

        public byte InResume;
        public byte ResumeRequested;

        public uint EventFlags;
        public byte FromIpuReady;
        // Host-only runtime SIMD selector. Lives in existing tail padding and is never serialized.
        public byte HostAvx2;

        // Host/backend selection state. These bytes consume existing tail padding, so
        // sizeof(IPUState) and every native offset remain unchanged. They are deliberately
        // outside the serialized logical prefix.
        public byte RunX86Mode;
        public byte X86Ready;
    }
}
