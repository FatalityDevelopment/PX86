using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    // SIF2 (DMA7): no peer-side data path is wired; the EE side latches the transfer and
    // completes it (SifNative's DMA7 handler). Its state is SifNative.State's.
    internal sealed unsafe partial class Sif2
    {
        private readonly Sif sif;
        private static bool eeBusy { get => SifNative.State->Sif2EeBusy != 0; set => SifNative.State->Sif2EeBusy = value ? 1 : 0; }
        private static uint pendingQwc { get => SifNative.State->Sif2PendingQwc; set => SifNative.State->Sif2PendingQwc = value; }

        public Sif2(Sif sif)
        {
            this.sif = sif;
        }

        public void Reset()
        {
            eeBusy = false;
            pendingQwc = 0;
        }
    }
}
