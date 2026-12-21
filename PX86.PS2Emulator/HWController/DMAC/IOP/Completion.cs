using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Dmac_IOP
    {
        public static void CompleteDMA(int channel)
        {
            if (instance == null)
                return;
            IopDmacNative.MarkComplete(channel, 0);
        }

        public static void NotifyCdvdDataReadyStatic()
        {
            // CDVD DMA3 is advanced by IOPTick(cycles). Data-ready only makes
            // the next IOP DMA pump productive; it must not copy a whole block
            // from an async notification path.
        }
        private void MarkRequestComplete(int channel, int delayTicks) => IopDmacNative.MarkComplete(channel, delayTicks);

        // The completion event's managed name: save states written before the IOP DMAC
        // was native name it, and load it as the native kind (IopDmacNative.CompleteEventKind).
        private void CompleteScheduledEvent(ulong packed) => IopCompleteEvent(packed);
        private static void IopCompleteEvent(ulong packed) =>
            ((delegate* unmanaged<ulong, void>)IopDmacNative.CompleteEventEntry)(packed);




        public static void SignalSifTagInterrupt(int channel) => IopDmacNative.SignalSifTag(channel);


        // Use this from your IOP HW write path for writes to 0x1F8010F4.
    }
}
