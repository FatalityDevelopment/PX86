using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Runtime.CompilerServices;


namespace PX86.PS2Emulator.HWController
{
    internal sealed partial class Vif
    {
        private sealed unsafe partial class VifUnit
        {
            public void WriteFifoWord(uint value)
            {
                fifoPartial[fifoPartialWords++] = value;

                if (fifoPartialWords == 4)
                {
                    WriteFifo128(fifoPartial[0], fifoPartial[1], fifoPartial[2], fifoPartial[3]);
                    fifoPartialWords = 0;
                }
            }

            public void WriteFifoWords(uint w0, uint w1)
            {
                WriteFifoWord(w0);
                WriteFifoWord(w1);
            }

            public void WriteFifo128(uint w0, uint w1, uint w2, uint w3)
            {
                // VIF0 writes VU0 data memory.
                if (runState->Id == 0)
                    Vif.SyncVu0ToEe();
                fqc = fqc + 1 > maxFqc ? maxFqc : fqc + 1;
                vps = (int)STAT_VPS_DECODE;
                // CPU writes share the stream with retained DMA input. Leave the
                // existing drain owner responsible for consuming both in order.
                if (deferredInputRead < deferredInputCount || queueProcessing || microLaunchJustStarted)
                {
                    EnsureDeferredCapacity(4);
                    int tail = deferredInputCount;
                    deferredInputWords[tail] = w0;
                    deferredInputWords[tail + 1] = w1;
                    deferredInputWords[tail + 2] = w2;
                    deferredInputWords[tail + 3] = w3;
                    deferredInputSlots[tail] = 0;
                    deferredInputSlots[tail + 1] = 1;
                    deferredInputSlots[tail + 2] = 2;
                    deferredInputSlots[tail + 3] = 3;
                    deferredInputCount = tail + 4;
                    goto Fifo128Done;
                }

                ProcessWord(w0, 0);
                if (microLaunchJustStarted)
                {
                    AppendDeferredWord(w1, 1);
                    AppendDeferredWord(w2, 2);
                    AppendDeferredWord(w3, 3);
                    microLaunchJustStarted = false;
                    goto Fifo128Done;
                }

                ProcessWord(w1, 1);
                if (microLaunchJustStarted)
                {
                    AppendDeferredWord(w2, 2);
                    AppendDeferredWord(w3, 3);
                    microLaunchJustStarted = false;
                    goto Fifo128Done;
                }

                ProcessWord(w2, 2);
                if (microLaunchJustStarted)
                {
                    AppendDeferredWord(w3, 3);
                    microLaunchJustStarted = false;
                    goto Fifo128Done;
                }

                ProcessWord(w3, 3);
                microLaunchJustStarted = false;

            Fifo128Done:
                fqc = fqc > 0 ? fqc - 1 : 0;
                vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                    ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                Commit();
            }

            public void ReadFifo128(out ulong lo, out ulong hi)
            {
                lo = 0;
                hi = 0;

                if (id != 1 || !fifoDirectionRead)
                {
                    Commit();
                    return;
                }

                PX86.PS2Emulator.GS.PS2Vulkan gs = PX86.PS2Emulator.GS.PS2Vulkan.instance;
                if (gs == null)
                {
                    Commit();
                    return;
                }

                fifoReadScratch[0] = 0;
                fifoReadScratch[1] = 0;
                fifoReadScratch[2] = 0;
                fifoReadScratch[3] = 0;
                gs.ReadImageDownloadQwords(fifoReadScratch, 0, 1);

                lo = ((ulong)fifoReadScratch[1] << 32) | fifoReadScratch[0];
                hi = ((ulong)fifoReadScratch[3] << 32) | fifoReadScratch[2];
                Commit();
            }

        }
    }
}
