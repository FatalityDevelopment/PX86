using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    // SIF0: IOP -> EE.
    // Its state is SifNative.State->S0 (blittable, saved field by field in the
    // established layout); the handshake itself is emitted (SifNative).
    internal unsafe partial class Sif0
    {
        private readonly Sif sif;
        private static SifChannelNative* N => &SifNative.State->S0;
        private SifWords fifo => new SifWords(N->Fifo, Sif.FIFO_SIZE);
        private SifWords junk => new SifWords(N->Junk, 4);
        private int fifoHead { get => N->Head; set => N->Head = value; }
        private int fifoTail { get => N->Tail; set => N->Tail = value; }
        private int fifoCount { get => N->Count; set => N->Count = value; }
        private bool eeBusy { get => N->EeBusy != 0; set => N->EeBusy = value ? 1 : 0; }
        private bool eeEnd { get => N->EeEnd != 0; set => N->EeEnd = value ? 1 : 0; }
        private int eeCycles { get => N->EeCycles; set => N->EeCycles = value; }
        private bool iopBusy { get => N->IopBusy != 0; set => N->IopBusy = value ? 1 : 0; }
        private bool iopEnd { get => N->IopEnd != 0; set => N->IopEnd = value ? 1 : 0; }
        private int iopCycles { get => N->IopCycles; set => N->IopCycles = value; }
        private uint iopCounter { get => N->IopCounter; set => N->IopCounter = value; }
        private uint iopWriteJunk { get => N->IopWriteJunk; set => N->IopWriteJunk = value; }
        // RPC/debug observation of the EE destination packet currently being filled.
        private uint eePacketStart { get => N->PacketStart; set => N->PacketStart = value; }
        private uint eePacketWords { get => N->PacketWords; set => N->PacketWords = value; }
        public Sif0(Sif sif)
        {
            this.sif = sif;
        }

        public void Reset()
        {
            // Retain FIFO storage; discard both halves of an incomplete handshake.
            *N = default;
        }

        public void StartEe(uint eeMadr, uint eeQwc, uint chcr) => SifNative.Sif0StartEe(eeMadr, eeQwc, chcr);
        public void ResumeEe() => SifNative.Sif0ResumeEe();
        public void StartIop(uint iopMadr, uint bcr, uint chcr) => SifNative.Sif0StartIop(iopMadr, bcr, chcr);
        public void ResumeIop() => SifNative.Sif0ResumeIop();

        internal bool EeEndpointBusy => eeBusy;
        internal bool IopEndpointBusy => iopBusy;
        internal int BufferedWords => fifoCount;
    }

    // A native word array seen as the managed code indexed it.
    internal readonly unsafe struct SifWords
    {
        private readonly uint* p;
        private readonly int n;
        public SifWords(uint* p, int n) { this.p = p; this.n = n; }
        public ref uint this[int i] => ref p[i];
        public int Length => n;
    }
}
