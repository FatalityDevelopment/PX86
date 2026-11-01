using PX86;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController.X86
{
    // Offsets are derived from the canonical blittable IPUState at runtime.  The native
    // builders never maintain a parallel struct definition, so C# and emitted x64 cannot
    // silently drift to different register/FIFO/MPEG layouts.
    internal static class IPUX86Layout
    {
        private static int O(string field) => (int)Marshal.OffsetOf<IPUState>(field);

        internal static readonly int Command = O(nameof(IPUState.Command));
        internal static readonly int Control = O(nameof(IPUState.Control));
        internal static readonly int BitPointer = O(nameof(IPUState.BitPointer));
        internal static readonly int Top = O(nameof(IPUState.Top));
        internal static readonly int ControlOptions = O(nameof(IPUState.ControlOptions));
        internal static readonly int CodedBlockPattern = O(nameof(IPUState.CodedBlockPattern));
        internal static readonly int StartCodeDetected = O(nameof(IPUState.StartCodeDetected));
        internal static readonly int Busy = O(nameof(IPUState.Busy));
        internal static readonly int Error = O(nameof(IPUState.Error));
        internal static readonly int CmdBusy = O(nameof(IPUState.CmdBusy));
        internal static readonly int TopBusy = O(nameof(IPUState.TopBusy));

        internal static readonly int PendingCommand = O(nameof(IPUState.PendingCommand));
        internal static readonly int LastCmdOp = O(nameof(IPUState.LastCmdOp));
        internal static readonly int VdecPendingResult = O(nameof(IPUState.VdecPendingResult));
        internal static readonly int CommandPending = O(nameof(IPUState.CommandPending));
        internal static readonly int PendingNeedsFbAdvance = O(nameof(IPUState.PendingNeedsFbAdvance));
        internal static readonly int CommandStalled = O(nameof(IPUState.CommandStalled));
        internal static readonly int InputDataRequested = O(nameof(IPUState.InputDataRequested));
        internal static readonly int FbConsumed = O(nameof(IPUState.FbConsumed));
        internal static readonly int DecodeGatedOnOutput = O(nameof(IPUState.DecodeGatedOnOutput));
        internal static readonly int BdecFinishPending = O(nameof(IPUState.BdecFinishPending));
        internal static readonly int DecodeTopPending = O(nameof(IPUState.DecodeTopPending));
        internal static readonly int VdecTopPending = O(nameof(IPUState.VdecTopPending));
        internal static readonly int VqClut = O(nameof(IPUState.VqClut));
        internal static readonly int QuantMatrix = O(nameof(IPUState.QuantMatrix));

        internal static readonly int InputHead = O(nameof(IPUState.InputHead));
        internal static readonly int InputTail = O(nameof(IPUState.InputTail));
        internal static readonly int InputCount = O(nameof(IPUState.InputCount));
        internal static readonly int InputFifo = O(nameof(IPUState.InputFifo));
        internal static readonly int InputBitBuffer = O(nameof(IPUState.InputBitBuffer));
        internal static readonly int InputBitCount = O(nameof(IPUState.InputBitCount));
        internal static readonly int InputBitsConsumed = O(nameof(IPUState.InputBitsConsumed));
        internal static readonly int OutputHead = O(nameof(IPUState.OutputHead));
        internal static readonly int OutputTail = O(nameof(IPUState.OutputTail));
        internal static readonly int OutputCount = O(nameof(IPUState.OutputCount));
        internal static readonly int OutputFifo = O(nameof(IPUState.OutputFifo));
        internal static readonly int OutputBitBuffer = O(nameof(IPUState.OutputBitBuffer));
        internal static readonly int OutputBitCount = O(nameof(IPUState.OutputBitCount));
        internal static readonly int OutputBitsConsumed = O(nameof(IPUState.OutputBitsConsumed));

        internal static readonly int ReaderBufferStart = O(nameof(IPUState.ReaderBufferStart));
        internal static readonly int ReaderBufferBase = O(nameof(IPUState.ReaderBufferBase));
        internal static readonly int ReaderBufferCount = O(nameof(IPUState.ReaderBufferCount));
        internal static readonly int ReaderByteHead = O(nameof(IPUState.ReaderByteHead));
        internal static readonly int ReaderBitInByte = O(nameof(IPUState.ReaderBitInByte));
        internal static readonly int ReaderBitsConsumed = O(nameof(IPUState.ReaderBitsConsumed));
        internal static readonly int ReaderHardwareBitsConsumed = O(nameof(IPUState.ReaderHardwareBitsConsumed));
        internal static readonly int ReaderCheckpointUnderflow = O(nameof(IPUState.ReaderCheckpointUnderflow));
        internal static readonly int ReaderUnderflowed = O(nameof(IPUState.ReaderUnderflowed));
        internal static readonly int ReaderStartCodeScanActive = O(nameof(IPUState.ReaderStartCodeScanActive));
        internal static readonly int ReaderPinned = O(nameof(IPUState.ReaderPinned));
        internal static readonly int ReaderCpByteHead = O(nameof(IPUState.ReaderCpByteHead));
        internal static readonly int ReaderCpBitInByte = O(nameof(IPUState.ReaderCpBitInByte));
        internal static readonly int ReaderCpBitsConsumed = O(nameof(IPUState.ReaderCpBitsConsumed));
        internal static readonly int ReaderCpUnderflowed = O(nameof(IPUState.ReaderCpUnderflowed));
        internal static readonly int ReaderBytes = O(nameof(IPUState.ReaderBytes));

        internal static readonly int IntraMatrix = O(nameof(IPUState.IntraMatrix));
        internal static readonly int NonIntraMatrix = O(nameof(IPUState.NonIntraMatrix));
        internal static readonly int VqR = O(nameof(IPUState.VqR));
        internal static readonly int VqG = O(nameof(IPUState.VqG));
        internal static readonly int VqB = O(nameof(IPUState.VqB));
        internal static readonly int Th0 = O(nameof(IPUState.Th0));
        internal static readonly int Th1 = O(nameof(IPUState.Th1));
        internal static readonly int DcPred = O(nameof(IPUState.DcPred));
        internal static readonly int Block = O(nameof(IPUState.Block));
        internal static readonly int Macroblock = O(nameof(IPUState.Macroblock));
        internal static readonly int Pixels = O(nameof(IPUState.Pixels));
        internal static readonly int Pixels16 = O(nameof(IPUState.Pixels16));
        internal static readonly int PackPixels = O(nameof(IPUState.PackPixels));
        internal static readonly int StagingHead = O(nameof(IPUState.StagingHead));
        internal static readonly int StagingCount = O(nameof(IPUState.StagingCount));
        internal static readonly int Staging = O(nameof(IPUState.Staging));
        internal static readonly int CommandEmitting = O(nameof(IPUState.CommandEmitting));
        internal static readonly int OutputStalled = O(nameof(IPUState.OutputStalled));
        internal static readonly int InputStalled = O(nameof(IPUState.InputStalled));
        internal static readonly int IsIntraMb = O(nameof(IPUState.IsIntraMb));
        internal static readonly int FieldDct = O(nameof(IPUState.FieldDct));
        internal static readonly int LastCodedBlockPattern = O(nameof(IPUState.LastCodedBlockPattern));

        internal static readonly int CscM = O(nameof(IPUState.CscM));
        internal static readonly int CscMbc = O(nameof(IPUState.CscMbc));
        internal static readonly int CscInputIndex = O(nameof(IPUState.CscInputIndex));
        internal static readonly int CscRgb16 = O(nameof(IPUState.CscRgb16));
        internal static readonly int CscDither = O(nameof(IPUState.CscDither));
        internal static readonly int CscActive = O(nameof(IPUState.CscActive));
        internal static readonly int PackM = O(nameof(IPUState.PackM));
        internal static readonly int PackMbc = O(nameof(IPUState.PackMbc));
        internal static readonly int PackInputIndex = O(nameof(IPUState.PackInputIndex));
        internal static readonly int PackActive = O(nameof(IPUState.PackActive));
        internal static readonly int IdecPhase = O(nameof(IPUState.IdecPhase));
        internal static readonly int IdecQscale = O(nameof(IPUState.IdecQscale));

        internal static readonly int VlcMbAddr = O(nameof(IPUState.VlcMbAddr));
        internal static readonly int VlcMbTypeI = O(nameof(IPUState.VlcMbTypeI));
        internal static readonly int VlcMbTypeP = O(nameof(IPUState.VlcMbTypeP));
        internal static readonly int VlcMbTypeB = O(nameof(IPUState.VlcMbTypeB));
        internal static readonly int VlcMotion = O(nameof(IPUState.VlcMotion));
        internal static readonly int VlcDmVector = O(nameof(IPUState.VlcDmVector));
        internal static readonly int VlcCbp = O(nameof(IPUState.VlcCbp));
        internal static readonly int VlcDcLuma = O(nameof(IPUState.VlcDcLuma));
        internal static readonly int VlcDcChroma = O(nameof(IPUState.VlcDcChroma));
        internal static readonly int DctLut0 = O(nameof(IPUState.DctLut0));
        internal static readonly int DctLut1 = O(nameof(IPUState.DctLut1));
        internal static readonly int VqNearest = O(nameof(IPUState.VqNearest));
        internal static readonly int DitherMatrix = O(nameof(IPUState.DitherMatrix));
        internal static readonly int InResume = O(nameof(IPUState.InResume));
        internal static readonly int ResumeRequested = O(nameof(IPUState.ResumeRequested));
        internal static readonly int EventFlags = O(nameof(IPUState.EventFlags));
        internal static readonly int FromIpuReady = O(nameof(IPUState.FromIpuReady));
        internal static readonly int HostAvx2 = O(nameof(IPUState.HostAvx2));
        internal static readonly int RunX86Mode = O(nameof(IPUState.RunX86Mode));
        internal static readonly int X86Ready = O(nameof(IPUState.X86Ready));

        internal static unsafe void Validate()
        {
            if (sizeof(IPUState) != 42104)
                throw new System.InvalidOperationException($"IPUState size changed: {sizeof(IPUState)} != 42104.");

            static void Check(string name, int actual, int expected)
            {
                if (actual != expected)
                    throw new System.InvalidOperationException($"IPUState x64 ABI offset changed for {name}: {actual} != {expected}.");
            }

            Check(nameof(IPUState.Command), Command, 0);
            Check(nameof(IPUState.Control), Control, 4);
            Check(nameof(IPUState.BitPointer), BitPointer, 8);
            Check(nameof(IPUState.Top), Top, 12);
            Check(nameof(IPUState.ControlOptions), ControlOptions, 16);
            Check(nameof(IPUState.CodedBlockPattern), CodedBlockPattern, 20);
            Check(nameof(IPUState.StartCodeDetected), StartCodeDetected, 24);
            Check(nameof(IPUState.Busy), Busy, 25);
            Check(nameof(IPUState.Error), Error, 26);
            Check(nameof(IPUState.CmdBusy), CmdBusy, 27);
            Check(nameof(IPUState.TopBusy), TopBusy, 28);
            Check(nameof(IPUState.PendingCommand), PendingCommand, 32);
            Check(nameof(IPUState.LastCmdOp), LastCmdOp, 36);
            Check(nameof(IPUState.VdecPendingResult), VdecPendingResult, 40);
            Check(nameof(IPUState.CommandPending), CommandPending, 44);
            Check(nameof(IPUState.PendingNeedsFbAdvance), PendingNeedsFbAdvance, 45);
            Check(nameof(IPUState.CommandStalled), CommandStalled, 46);
            Check(nameof(IPUState.InputDataRequested), InputDataRequested, 47);
            Check(nameof(IPUState.FbConsumed), FbConsumed, 48);
            Check(nameof(IPUState.DecodeGatedOnOutput), DecodeGatedOnOutput, 49);
            Check(nameof(IPUState.BdecFinishPending), BdecFinishPending, 50);
            Check(nameof(IPUState.DecodeTopPending), DecodeTopPending, 51);
            Check(nameof(IPUState.VdecTopPending), VdecTopPending, 52);
            Check(nameof(IPUState.VqClut), VqClut, 56);
            Check(nameof(IPUState.QuantMatrix), QuantMatrix, 120);
            Check(nameof(IPUState.InputHead), InputHead, 184);
            Check(nameof(IPUState.InputTail), InputTail, 188);
            Check(nameof(IPUState.InputCount), InputCount, 192);
            Check(nameof(IPUState.InputFifo), InputFifo, 200);
            Check(nameof(IPUState.InputBitBuffer), InputBitBuffer, 328);
            Check(nameof(IPUState.InputBitCount), InputBitCount, 336);
            Check(nameof(IPUState.InputBitsConsumed), InputBitsConsumed, 340);
            Check(nameof(IPUState.OutputHead), OutputHead, 344);
            Check(nameof(IPUState.OutputTail), OutputTail, 348);
            Check(nameof(IPUState.OutputCount), OutputCount, 352);
            Check(nameof(IPUState.OutputFifo), OutputFifo, 360);
            Check(nameof(IPUState.OutputBitBuffer), OutputBitBuffer, 488);
            Check(nameof(IPUState.OutputBitCount), OutputBitCount, 496);
            Check(nameof(IPUState.OutputBitsConsumed), OutputBitsConsumed, 500);
            Check(nameof(IPUState.ReaderBufferStart), ReaderBufferStart, 504);
            Check(nameof(IPUState.ReaderBufferBase), ReaderBufferBase, 508);
            Check(nameof(IPUState.ReaderBufferCount), ReaderBufferCount, 512);
            Check(nameof(IPUState.ReaderByteHead), ReaderByteHead, 516);
            Check(nameof(IPUState.ReaderBitInByte), ReaderBitInByte, 520);
            Check(nameof(IPUState.ReaderBitsConsumed), ReaderBitsConsumed, 528);
            Check(nameof(IPUState.ReaderHardwareBitsConsumed), ReaderHardwareBitsConsumed, 536);
            Check(nameof(IPUState.ReaderCheckpointUnderflow), ReaderCheckpointUnderflow, 544);
            Check(nameof(IPUState.ReaderUnderflowed), ReaderUnderflowed, 545);
            Check(nameof(IPUState.ReaderStartCodeScanActive), ReaderStartCodeScanActive, 546);
            Check(nameof(IPUState.ReaderPinned), ReaderPinned, 547);
            Check(nameof(IPUState.ReaderCpByteHead), ReaderCpByteHead, 548);
            Check(nameof(IPUState.ReaderCpBitInByte), ReaderCpBitInByte, 552);
            Check(nameof(IPUState.ReaderCpBitsConsumed), ReaderCpBitsConsumed, 560);
            Check(nameof(IPUState.ReaderCpUnderflowed), ReaderCpUnderflowed, 568);
            Check(nameof(IPUState.ReaderBytes), ReaderBytes, 569);
            Check(nameof(IPUState.IntraMatrix), IntraMatrix, 4665);
            Check(nameof(IPUState.NonIntraMatrix), NonIntraMatrix, 4729);
            Check(nameof(IPUState.VqR), VqR, 4796);
            Check(nameof(IPUState.VqG), VqG, 4860);
            Check(nameof(IPUState.VqB), VqB, 4924);
            Check(nameof(IPUState.Th0), Th0, 4988);
            Check(nameof(IPUState.Th1), Th1, 4992);
            Check(nameof(IPUState.DcPred), DcPred, 4996);
            Check(nameof(IPUState.Block), Block, 5008);
            Check(nameof(IPUState.Macroblock), Macroblock, 5264);
            Check(nameof(IPUState.Pixels), Pixels, 6032);
            Check(nameof(IPUState.Pixels16), Pixels16, 7056);
            Check(nameof(IPUState.PackPixels), PackPixels, 7568);
            Check(nameof(IPUState.StagingHead), StagingHead, 8080);
            Check(nameof(IPUState.StagingCount), StagingCount, 8084);
            Check(nameof(IPUState.Staging), Staging, 8088);
            Check(nameof(IPUState.CommandEmitting), CommandEmitting, 9112);
            Check(nameof(IPUState.OutputStalled), OutputStalled, 9113);
            Check(nameof(IPUState.InputStalled), InputStalled, 9114);
            Check(nameof(IPUState.IsIntraMb), IsIntraMb, 9115);
            Check(nameof(IPUState.FieldDct), FieldDct, 9116);
            Check(nameof(IPUState.LastCodedBlockPattern), LastCodedBlockPattern, 9120);
            Check(nameof(IPUState.CscM), CscM, 9124);
            Check(nameof(IPUState.CscMbc), CscMbc, 9128);
            Check(nameof(IPUState.CscInputIndex), CscInputIndex, 9132);
            Check(nameof(IPUState.CscRgb16), CscRgb16, 9136);
            Check(nameof(IPUState.CscDither), CscDither, 9137);
            Check(nameof(IPUState.CscActive), CscActive, 9138);
            Check(nameof(IPUState.PackM), PackM, 9140);
            Check(nameof(IPUState.PackMbc), PackMbc, 9144);
            Check(nameof(IPUState.PackInputIndex), PackInputIndex, 9148);
            Check(nameof(IPUState.PackActive), PackActive, 9152);
            Check(nameof(IPUState.IdecPhase), IdecPhase, 9156);
            Check(nameof(IPUState.IdecQscale), IdecQscale, 9160);
            Check(nameof(IPUState.VlcMbAddr), VlcMbAddr, 9168);
            Check(nameof(IPUState.VlcMbTypeI), VlcMbTypeI, 9176);
            Check(nameof(IPUState.VlcMbTypeP), VlcMbTypeP, 9184);
            Check(nameof(IPUState.VlcMbTypeB), VlcMbTypeB, 9192);
            Check(nameof(IPUState.VlcMotion), VlcMotion, 9200);
            Check(nameof(IPUState.VlcDmVector), VlcDmVector, 9208);
            Check(nameof(IPUState.VlcCbp), VlcCbp, 9216);
            Check(nameof(IPUState.VlcDcLuma), VlcDcLuma, 9224);
            Check(nameof(IPUState.VlcDcChroma), VlcDcChroma, 9232);
            Check(nameof(IPUState.DctLut0), DctLut0, 9240);
            Check(nameof(IPUState.DctLut1), DctLut1, 9248);
            Check(nameof(IPUState.VqNearest), VqNearest, 9256);
            Check(nameof(IPUState.DitherMatrix), DitherMatrix, 42024);
            Check(nameof(IPUState.InResume), InResume, 42088);
            Check(nameof(IPUState.ResumeRequested), ResumeRequested, 42089);
            Check(nameof(IPUState.EventFlags), EventFlags, 42092);
            Check(nameof(IPUState.FromIpuReady), FromIpuReady, 42096);
            Check(nameof(IPUState.HostAvx2), HostAvx2, 42097);
            Check(nameof(IPUState.RunX86Mode), RunX86Mode, 42098);
            Check(nameof(IPUState.X86Ready), X86Ready, 42099);

            if (VlcMbAddr != IPUState.LogicalBytes)
                throw new System.InvalidOperationException($"IPUState logical/host boundary changed: {VlcMbAddr} != {IPUState.LogicalBytes}.");
            if (EventFlags != IPUState.EventFlagsOffset)
                throw new System.InvalidOperationException($"IPUState EventFlags constant mismatch: {EventFlags} != {IPUState.EventFlagsOffset}.");
        }
    }
}
