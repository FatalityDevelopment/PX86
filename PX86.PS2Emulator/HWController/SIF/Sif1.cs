using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    // SIF1: EE -> IOP.
    // Its state is SifNative.State->S1 (blittable, saved field by field in the
    // established layout); the handshake itself is emitted (SifNative).
    internal unsafe partial class Sif1
    {
        private readonly Sif sif;
        private static SifChannelNative* N => &SifNative.State->S1;
        private SifWords fifo => new SifWords(N->Fifo, Sif.FIFO_SIZE);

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
        private bool eeStalled { get => N->EeStalled != 0; set => N->EeStalled = value ? 1 : 0; }
        private uint lastIopPacketStart { get => N->PacketStart; set => N->PacketStart = value; }
        private uint lastIopPacketWords { get => N->PacketWords; set => N->PacketWords = value; }
        private bool lastIopTagIrq { get => N->LastTagIrq != 0; set => N->LastTagIrq = value ? 1 : 0; }
        public Sif1(Sif sif)
        {
            this.sif = sif;
        }

        public void Reset()
        {
            // Retain FIFO storage; discard both halves of an incomplete handshake.
            *N = default;
        }

        public void StartEe(uint eeMadr, uint eeQwc, uint chcr) => SifNative.Sif1StartEe(eeMadr, eeQwc, chcr);
        public void ResumeEe() => SifNative.Sif1ResumeEe();
        public void StartIop(uint iopMadr, uint bcr, uint chcr) => SifNative.Sif1StartIop(iopMadr, bcr, chcr);
        public void ResumeIop() => SifNative.Sif1ResumeIop();

        internal bool EeEndpointBusy => eeBusy;
        internal bool IopEndpointBusy => iopBusy;
        internal int BufferedWords => fifoCount;
    }
}
