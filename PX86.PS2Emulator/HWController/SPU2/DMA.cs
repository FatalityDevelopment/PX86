using PX86;
using System;
using System.IO;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class SPU2
    {
        public void Dma4(uint madr, uint bcr, uint chcr)
        {
            RunSpuDma(Core0, madr, bcr, chcr, 4);
        }

        public void Dma7(uint madr, uint bcr, uint chcr)
        {
            RunSpuDma(Core1, madr, bcr, chcr, 7);
        }

        private void RunSpuDma(SPU2Core core, uint madr, uint bcr, uint chcr, int dmaChannel)
        {
            uint wordsPerBlock = bcr & 0xFFFF;
            uint blocks = (bcr >> 16) & 0xFFFF;

            uint words = wordsPerBlock * blocks;
            uint halfwords = words * 2;
            uint dir = chcr & 1u;
            bool adma = dir != 0 && IsAdmaEnabled(core.CoreId);

            int coreId = core.CoreId;
            uint dmaBase = coreId == 0 ? 0x0C0u : 0x500u;

            if (coreId == 0) plainDmaCounter0 = 0; else plainDmaCounter1 = 0;

            if (words == 0)
            {
                REGS16[(coreId == 0 ? CORE0_STATUS : CORE1_STATUS) >> 1] &= unchecked((ushort)~0x0080);
                RAM.IOP_HW_REGS[(dmaBase + 0x0Cu) >> 2] = madr & 0x001FFFFFu;
                if (coreId == 0) plainDmaCounter0 = DmaCyclesPerWord; else plainDmaCounter1 = DmaCyclesPerWord;
                return;
            }

            if (dir != 0)
            {
                if (adma)
                {
                    RAM.IOP_HW_REGS[(dmaBase + 0x0Cu) >> 2] = (madr + (halfwords << 1)) & 0x001FFFFFu;

                    if (halfwords >= AdmaStartThresholdHalfwords)
                    {
                        StartAdmaTransfer(coreId, madr, halfwords);
                    }
                    else
                    {
                        if (coreId == 0) { admaPendingBytes0 = 0; plainDmaCounter0 = (int)halfwords * DmaCyclesPerWord; }
                        else { admaPendingBytes1 = 0; plainDmaCounter1 = (int)halfwords * DmaCyclesPerWord; }
                    }
                }
                else
                {
                    RunDmaToSpu(core, madr, halfwords);
                    StartPlainDmaTimer(coreId, dmaBase, madr, halfwords);
                }
            }
            else
            {
                RunDmaFromSpu(core, madr, halfwords);
                StartPlainDmaTimer(coreId, dmaBase, madr, halfwords);
            }
        }

        private void StartPlainDmaTimer(int coreId, uint dmaBase, uint madr, uint halfwords)
        {
            RAM.IOP_HW_REGS[(dmaBase + 0x0Cu) >> 2] = (madr + (halfwords << 1)) & 0x001FFFFFu;
            AdvanceIopDmaMadr(coreId == 0 ? 4 : 7, madr, halfwords << 1);
            int cycles = (int)Math.Min((ulong)halfwords * DmaCyclesPerWord, int.MaxValue);
            if (coreId == 0) plainDmaCounter0 = cycles; else plainDmaCounter1 = cycles;
        }

        public void Spu2DmaInterrupt(int coreId)
        {
            SPU2Core core = coreId == 0 ? Core0 : Core1;
            if (coreId == 0) plainDmaCounter0 = 0; else plainDmaCounter1 = 0;
            EndSpuDma(core);
        }

        private void RunDmaToSpu(SPU2Core core, uint madr, uint halfwords)
        {
            int coreId = core.CoreId;
            BeginSpuDma(core);

            uint tsa = GetTransferAddress(coreId);
            CheckIrqRange(tsa, halfwords);

            uint byteCount = checked(halfwords << 1);
            NativeHelpers.CopyWrapped(
                NativeHelpers.IopRamPtr,
                checked((uint)RAM.IOP.Length << 2),
                madr & 0x001FFFFFu,
                (nuint)SPU_RAM8,
                SPU_RAM_MASK + 1u,
                (tsa << 1) & SPU_RAM_MASK,
                byteCount);

            SetTransferAddress(coreId, (tsa + halfwords) & SPU_ADDR_MASK);
        }

        private void StartAdmaTransfer(int coreId, uint madr, uint halfwords)
        {
            if (coreId == 0)
            {
                admaPendingMadr0 = madr & 0x001FFFFFu;
                admaPendingBytes0 = halfwords;
                admaInProgress0 = true;
            }
            else
            {
                admaPendingMadr1 = madr & 0x001FFFFFu;
                admaPendingBytes1 = halfwords;
                admaInProgress1 = true;
            }

            ContinueAdmaTransfer(coreId);
        }

        private void ContinueAdmaTransfer(int coreId)
        {
            uint pendingMadr = coreId == 0 ? admaPendingMadr0 : admaPendingMadr1;
            uint pendingBytes = coreId == 0 ? admaPendingBytes0 : admaPendingBytes1;
            uint inputPosWrite = coreId == 0 ? admaInputPosWrite0 : admaInputPosWrite1;
            uint dataTransferred = coreId == 0 ? admaDataTransferred0 : admaDataTransferred1;

            if (inputPosWrite == Spu2RuntimeState.AdmaNoRefill)
                return;

            int admasOff = coreId == 0 ? CORE0_AUTODMA_STAT : CORE1_AUTODMA_STAT;
            REGS16[admasOff >> 1] &= 0x0003;

            uint startPos = inputPosWrite & 0x100u;
            bool leftBuffer = (inputPosWrite & 0x80u) == 0;
            uint halfwordsToCopy = Math.Min(pendingBytes, 0x200u);
            if (!leftBuffer)
                halfwordsToCopy = Math.Min(halfwordsToCopy, 0x100u);

            while (halfwordsToCopy >= 0x100u && pendingBytes >= 0x100u)
            {
                uint coreBase = coreId == 0 ? 0x2000u : 0x2400u;
                uint target = coreBase + startPos + (leftBuffer ? 0u : 0x200u);

                NativeHelpers.CopyWrapped(
                    NativeHelpers.IopRamPtr,
                    checked((uint)RAM.IOP.Length << 2),
                    pendingMadr & 0x001FFFFFu,
                    (nuint)SPU_RAM8,
                    SPU_RAM_MASK + 1u,
                    (target << 1) & SPU_RAM_MASK,
                    0x200u);

                pendingMadr = (pendingMadr + 0x200u) & 0x001FFFFFu;
                pendingBytes -= 0x100u;
                dataTransferred += 0x200u;
                inputPosWrite += 0x80u;
                leftBuffer = !leftBuffer;
                halfwordsToCopy -= 0x100u;
            }

            if ((inputPosWrite & 0x80u) == 0)
                inputPosWrite = Spu2RuntimeState.AdmaNoRefill;

            if (coreId == 0)
            {
                admaPendingMadr0 = pendingMadr;
                admaPendingBytes0 = pendingBytes;
                admaInputPosWrite0 = inputPosWrite;
                admaDataTransferred0 = dataTransferred;
            }
            else
            {
                admaPendingMadr1 = pendingMadr;
                admaPendingBytes1 = pendingBytes;
                admaInputPosWrite1 = inputPosWrite;
                admaDataTransferred1 = dataTransferred;
            }
        }

        private void KillAdma(int coreId)
        {
            if (coreId == 0)
            {
                admaInProgress0 = false;
                admaPendingBytes0 = 0;
                admaDataTransferred0 = 0;
                plainDmaCounter0 = 0;
            }
            else
            {
                admaInProgress1 = false;
                admaPendingBytes1 = 0;
                admaDataTransferred1 = 0;
                plainDmaCounter1 = 0;
            }

            ClearAdmaMemin(coreId);
        }

        private void GetAdmaSample(int coreId, int currentPlayMode, out short left, out short right)
        {
            left = 0;
            right = 0;

            uint read = mixer.OutPos & 0x1FFu;
            uint refillRead = currentPlayMode == 2 && coreId == 0 ? (read * 2u) & 0x1FFu : read;

            {
                uint baseL = coreId == 0 ? 0x2000u : 0x2400u;
                uint baseR = coreId == 0 ? 0x2200u : 0x2600u;

                CheckAdmaReadIrq(baseL + read);
                if (!(coreId == 0 && (currentPlayMode & 2) != 0))
                {
                    left = unchecked((short)ReadSpuRam16(((baseL + read) << 1) & SPU_RAM_MASK));
                    right = unchecked((short)ReadSpuRam16(((baseR + read) << 1) & SPU_RAM_MASK));
                }
            }

            AdvanceAdmaInput(coreId, refillRead);
        }

        private void GetAdmaSampleHiFi(int coreId, out short left, out short right)
        {
            left = 0;
            right = 0;

            uint read = (mixer.OutPos * 2u) & 0x1FFu;

            {
                uint baseL = coreId == 0 ? 0x2000u : 0x2400u;
                uint baseR = coreId == 0 ? 0x2200u : 0x2600u;

                uint lAddr = ((baseL + read) << 1) & SPU_RAM_MASK;
                uint rAddr = ((baseR + read) << 1) & SPU_RAM_MASK;
                left = unchecked((short)ReadSpuRam16((lAddr + 2u) & SPU_RAM_MASK));
                right = unchecked((short)ReadSpuRam16((rAddr + 2u) & SPU_RAM_MASK));
            }

            AdvanceAdmaInput(coreId, read);
        }

        private void AdvanceAdmaInput(int coreId, uint refillRead)
        {
            int dmaChannel = coreId == 0 ? 4 : 7;
            uint dataTransferred = coreId == 0 ? admaDataTransferred0 : admaDataTransferred1;
            if (dataTransferred != 0)
            {
                uint amount = Math.Min(dataTransferred, 0x180u);
                dataTransferred -= amount;
                uint dmaBase = coreId == 0 ? 0x0C0u : 0x500u;
                AdvanceIopDmaMadr(dmaChannel, RAM.IOP_HW_REGS[dmaBase >> 2], amount);

                if (coreId == 0)
                    admaDataTransferred0 = dataTransferred;
                else
                    admaDataTransferred1 = dataTransferred;

                if (dataTransferred == 0 && (coreId == 0 ? admaPendingBytes0 : admaPendingBytes1) == 0)
                {
                    EndSpuDma(coreId == 0 ? Core0 : Core1);
                    ScheduleDmaComplete(dmaChannel);
                }
            }

            if (refillRead == 0x100u)
            {
                if (coreId == 0) admaInputPosWrite0 = 0; else admaInputPosWrite1 = 0;
            }
            else if (refillRead == 0)
            {
                if (coreId == 0) admaInputPosWrite0 = 0x100u; else admaInputPosWrite1 = 0x100u;
            }

            if (refillRead == 0x100u || refillRead == 0 || refillRead == 0x80u || refillRead == 0x180u)
            {
                uint pendingBytes = coreId == 0 ? admaPendingBytes0 : admaPendingBytes1;
                if (pendingBytes >= 0x100u)
                {
                    ContinueAdmaTransfer(coreId);
                    if (coreId == 0)
                    {
                        admaInProgress0 = true;
                        if (admaPendingBytes0 < 0x100u)
                            admaPendingBytes0 = 0;
                    }
                    else
                    {
                        admaInProgress1 = true;
                        if (admaPendingBytes1 < 0x100u)
                            admaPendingBytes1 = 0;
                    }
                }
                else if (IsAdmaEnabled(coreId))
                {
                    REGS16[(coreId == 0 ? CORE0_AUTODMA_STAT : CORE1_AUTODMA_STAT) >> 1] |= 0xFFFC;
                }
            }
        }

        private void ClearAdmaMemin(int coreId)
        {
            uint baseL = coreId == 0 ? 0x2000u : 0x2400u;
            uint baseR = coreId == 0 ? 0x2200u : 0x2600u;

            for (uint i = 0; i < 0x200u; i++)
            {
                WriteSpuRam16(((baseL + i) << 1) & SPU_RAM_MASK, 0);
                WriteSpuRam16(((baseR + i) << 1) & SPU_RAM_MASK, 0);
            }
        }

        private void CheckAdmaReadIrq(uint meminAddress)
        {
            uint maskedAddress = meminAddress & 0xFFFFFDFFu;

            if ((REGS16[CORE0_ATTR >> 1] & 0x0040) != 0 && (GetIrqAddress(0) & 0xFFFFFDFFu) == maskedAddress)
                SetSpu2Irq(0);

            if ((REGS16[CORE1_ATTR >> 1] & 0x0040) != 0 && (GetIrqAddress(1) & 0xFFFFFDFFu) == maskedAddress)
                SetSpu2Irq(1);
        }

        private static void AdvanceIopDmaMadr(int channel, uint madr, uint bytes)
        {
            uint baseOffset = channel == 4 ? 0x0C0u : 0x500u;
            RAM.IOP_HW_REGS[(baseOffset + 0x00) >> 2] = (madr + bytes) & 0x001FFFFFu;
        }

        private void RunDmaFromSpu(SPU2Core core, uint madr, uint halfwords)
        {
            int coreId = core.CoreId;
            BeginSpuDma(core);

            uint tsa = GetTransferAddress(coreId);
            CheckIrqRange(tsa, halfwords);

            uint byteCount = checked(halfwords << 1);
            uint iopWriteBase = madr & 0x001FFFFFu;
            NativeHelpers.CopyWrapped(
                (nuint)SPU_RAM8,
                SPU_RAM_MASK + 1u,
                (tsa << 1) & SPU_RAM_MASK,
                NativeHelpers.IopRamPtr,
                checked((uint)RAM.IOP.Length << 2),
                iopWriteBase,
                byteCount);
            InvalidateIopRamWrite(iopWriteBase, byteCount);

            SetTransferAddress(coreId, (tsa + halfwords) & SPU_ADDR_MASK);
        }

        private static void InvalidateIopRamWrite(uint addr, uint byteCount)
        {
            if (byteCount == 0)
                return;

            const uint ramBytes = 0x00200000u;
            uint startByte = addr & (ramBytes - 1u);
            uint firstBytes = Math.Min(byteCount, ramBytes - startByte);
            int start = (int)(startByte >> 2);
            int words = (int)((firstBytes + 3u) >> 2);
            instance.hw.iop.InvalidateICacheWriteRange(start, words, RAM.IOP);

            uint remaining = byteCount - firstBytes;
            if (remaining != 0)
            {
                words = (int)((remaining + 3u) >> 2);
                instance.hw.iop.InvalidateICacheWriteRange(0, words, RAM.IOP);
            }
        }

        private void UpdateStatxOnAttrWrite(int coreId, ushort oldAttr, ushort newAttr)
        {
            int statOff = coreId == 0 ? CORE0_STATUS : CORE1_STATUS;
            ushort stat = REGS16[statOff >> 1];

            bool oldDmaMode = (oldAttr & 0x0030) != 0;
            bool newDmaMode = (newAttr & 0x0030) != 0;

            if (!newDmaMode && (stat & 0x0400) == 0)
                stat &= unchecked((ushort)~0x0080);
            else if (!oldDmaMode && newDmaMode)
                stat |= 0x0080;

            REGS16[statOff >> 1] = stat;

            if (Diagnostics.SpuDebug) Diagnostics.Spu2StatAttr(coreId, oldAttr, newAttr, oldDmaMode, newDmaMode, stat); // DIAG
        }

        private void BeginSpuDma(SPU2Core core)
        {
            int statOff = core.CoreId == 0 ? CORE0_STATUS : CORE1_STATUS;

            ushort stat = REGS16[statOff >> 1];

            stat &= unchecked((ushort)~0x0080); ; // clear 0x0080 ready
            stat |= 0x0400; // set 0x0400 busy/transfer

            REGS16[statOff >> 1] = stat;

            if (Diagnostics.SpuDebug) Diagnostics.Spu2StatDma(core.CoreId, "BeginSpuDma", REGS16[(core.CoreId == 0 ? CORE0_ATTR : CORE1_ATTR) >> 1], stat); // DIAG
        }

        private void EndSpuDma(SPU2Core core)
        {
            int statOff = core.CoreId == 0 ? CORE0_STATUS : CORE1_STATUS;
            int attrOff = core.CoreId == 0 ? CORE0_ATTR : CORE1_ATTR;

            ushort stat = REGS16[statOff >> 1];

            stat &= unchecked((ushort)~0x0400); ; // clear 0x0400 busy/transfer
            if ((REGS16[attrOff >> 1] & 0x0030) != 0)
                stat |= 0x0080; // set 0x0080 ready only while a DMA mode is selected

            REGS16[statOff >> 1] = stat;

            if (Diagnostics.SpuDebug) Diagnostics.Spu2StatDma(core.CoreId, "EndSpuDma", REGS16[attrOff >> 1], stat); // DIAG
        }
        private bool IsAdmaEnabled(int coreId)
        {
            ushort stat = REGS16[(coreId == 0 ? CORE0_AUTODMA_STAT : CORE1_AUTODMA_STAT) >> 1];
            return coreId == 0 ? (stat & 0x0001) != 0 : (stat & 0x0002) != 0;
        }

        internal bool CheckVoiceIrq(uint addr, uint size)
        {
            bool hit = false;

            if (CheckVoiceIrq(0, addr, size))
                hit = true;

            if (CheckVoiceIrq(1, addr, size))
                hit = true;

            return hit;
        }

        internal bool CheckVoiceIrq(int coreId, uint addr, uint size)
        {
            if (size == 0)
                return false;

            uint start = (addr >> 1) & SPU_ADDR_MASK;
            uint halfwordCount = (size + 1) >> 1;
            uint end = (start + halfwordCount) & SPU_ADDR_MASK;
            uint irqa = GetIrqAddress(coreId);
            int attr = coreId == 0 ? CORE0_ATTR : CORE1_ATTR;

            if ((REGS16[attr >> 1] & 0x0040) == 0)
                return false;

            bool hit = start <= end ? irqa >= start && irqa < end : irqa >= start || irqa < end;

            if (!hit)
                return false;

            SetSpu2Irq(coreId);
            return true;
        }

    }
}
