using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal sealed partial class Sif2
    {
        private readonly Sif sif;

        public Sif2(Sif sif)
        {
            this.sif = sif;
        }

        public void Reset()
        {
            eeBusy = false;
            pendingQwc = 0;
        }

        // EE arms SIF2 (DMA7). No peer-side SIF2 data path is wired (SIF2 is unused
        // during PS2 boot), so this latches the transfer and schedules a device-owned
        // completion as an event. Fully event-driven: no periodic tick.
        private bool eeBusy;
        private uint pendingQwc;

        public void StartEe(uint eeMadr, uint eeQwc, uint chcr)
        {
            eeBusy = true;
            pendingQwc = eeQwc == 0 ? 1u : eeQwc;
        }

        public bool PumpEe(ref ulong byteBudget)
        {
            if (!eeBusy)
                return true;

            uint qwcBudget = (uint)Math.Min(byteBudget >> 4, (ulong)uint.MaxValue);
            if (qwcBudget == 0)
                return false;

            uint chunk = Math.Min(pendingQwc, qwcBudget);
            pendingQwc -= chunk;
            byteBudget -= (ulong)chunk * 16ul;
            if (pendingQwc != 0)
                return false;

            eeBusy = false;
            return true;
        }

    }
}
