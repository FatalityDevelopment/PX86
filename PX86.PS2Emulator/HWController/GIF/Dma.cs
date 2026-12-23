using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Gif
    {
        public bool DmaGif(uint madr, uint qwc, uint chcr)
        {
            return DmaPath3(madr, qwc, chcr);
        }

        public bool DmaPath3(uint madr, uint qwc, uint chcr)
        {
            if (qwc == 0)
            {
                RAM.HW_REGS[0xA020 >> 2] = 0;
                return true;
            }

            int qwordCount = checked((int)qwc);

            if (UseWorker && !IsWorkerThread)
            {
                // Worker ownership requires an immutable snapshot. This branch is
                // disabled in the current architecture, but remains correct if the
                // worker is re-enabled later.
                int wordCount = checked(qwordCount << 2);
                uint[] copy = ArrayPool<uint>.Shared.Rent(wordCount);

                uint remaining = qwc;
                uint addr = AlignDmaAddress(madr);
                int dstWord = 0;
                while (remaining != 0)
                {
                    if (IsSprDmaAddress(addr))
                    {
                        uint byteOffset = addr & DmaScratchMask;
                        uint contiguousQwc = (DmaScratchMask + 1u - byteOffset) >> 4;
                        uint chunk = remaining < contiguousQwc ? remaining : contiguousQwc;
                        NativeHelpers.CopyUnmanaged(
                            RAM.EE_SCRATCHPAD, byteOffset,
                            copy, checked((uint)dstWord * sizeof(uint)),
                            checked(chunk * 16u));
                        dstWord += checked((int)chunk << 2);
                        addr = IncrementDmaAddress(addr, chunk * 16u);
                        remaining -= chunk;
                    }
                    else
                    {
                        uint byteOffset = addr & DmaMainMask;
                        uint contiguousQwc = (DmaMainMask + 1u - byteOffset) >> 4;
                        uint chunk = remaining < contiguousQwc ? remaining : contiguousQwc;
                        NativeHelpers.CopyUnmanaged(
                            RAM.EE, byteOffset,
                            copy, checked((uint)dstWord * sizeof(uint)),
                            checked(chunk * 16u));
                        dstWord += checked((int)chunk << 2);
                        addr = IncrementDmaAddress(addr, chunk * 16u);
                        remaining -= chunk;
                    }
                }

                RAM.HW_REGS[0xA010 >> 2] = addr;
                RAM.HW_REGS[0xA020 >> 2] = 0;

                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand
                {
                    Type = WorkerCommandType.Path3BulkWords,
                    Sequence = seq,
                    Words = copy,
                    Count = qwordCount,
                });
                return true;
            }

            uint inlineRemaining = qwc;
            uint inlineAddr = AlignDmaAddress(madr);
            while (inlineRemaining != 0)
            {
                if (IsSprDmaAddress(inlineAddr))
                {
                    uint byteOffset = inlineAddr & DmaScratchMask;
                    uint contiguousQwc = (DmaScratchMask + 1u - byteOffset) >> 4;
                    uint chunk = inlineRemaining < contiguousQwc ? inlineRemaining : contiguousQwc;
                    ulong enqueueSeqSpr = ReserveEnqueueSequence(checked((int)chunk));
                    path3Queue.EnqueueBulkFromPointer(RAM.EE_SCRATCHPAD + (byteOffset >> 2), checked((int)chunk), ref enqueueSeqSpr);
                    inlineAddr = IncrementDmaAddress(inlineAddr, chunk * 16u);
                    inlineRemaining -= chunk;
                }
                else
                {
                    uint byteOffset = inlineAddr & DmaMainMask;
                    uint contiguousQwc = (DmaMainMask + 1u - byteOffset) >> 4;
                    uint chunk = inlineRemaining < contiguousQwc ? inlineRemaining : contiguousQwc;
                    global::PX86.PS2Emulator.GS.PS2Vulkan.FinishDownloads();
                    ulong enqueueSeqMain = ReserveEnqueueSequence(checked((int)chunk));
                    path3Queue.EnqueueBulkFromPointer(RAM.EE + (byteOffset >> 2), checked((int)chunk), ref enqueueSeqMain);
                    inlineAddr = IncrementDmaAddress(inlineAddr, chunk * 16u);
                    inlineRemaining -= chunk;
                }
            }

            RAM.HW_REGS[0xA010 >> 2] = inlineAddr;
            RAM.HW_REGS[0xA020 >> 2] = 0;
            FinishPath3BulkEnqueue();
            return true;
        }
    }
}
