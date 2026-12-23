using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Spr
    {
        private HWController hw;
        public static Spr instance;

        public const uint ScratchpadBase = 0x70000000;
        public const uint ScratchpadMask = 0x00003FFF; // 16KB
        private const uint DmaMainMask = 0x01FFFFFFu;
        private const uint DmaMainSize = DmaMainMask + 1u;
        private const uint DmaMainQwordMask = 0x1FFFFFF0u;
        private const uint ScratchpadSize = ScratchpadMask + 1u;
        private const uint DMA9_CHCR = 0xD400u;
        private const uint DMA9_MADR = 0xD410u;
        private const uint DMA9_QWC = 0xD420u;
        private const uint DMA9_TADR = 0xD430u;
        private const uint DMA9_ASR0 = 0xD440u;
        private const uint DMA9_ASR1 = 0xD450u;
        private const uint DMA9_SADR = 0xD480u;

        // In native memory: the emitted channel 9 keeps it too.
        internal static readonly unsafe int* ToSprTerminalCell = (int*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(4);
        private unsafe bool toSprChainTerminalAfterPayload { get => *ToSprTerminalCell != 0; set => *ToSprTerminalCell = value ? 1 : 0; }

        public Spr(HWController HW)
        {
            hw = HW;
            instance = this;
        }

        public void Reset()
        {
            toSprChainTerminalAfterPayload = false;
        }

        // F10 frame capture only: one line per transfer piece with the payload's first qwords.


        public bool DmaFromSpr(uint madr, uint qwc, uint sadr, uint chcr)
        {

            uint eeAddr = NormalizeFromSprDest(madr);
            uint sprAddr = sadr & ScratchpadMask;
            uint mode = (chcr >> 2) & 0x3u;
            if (mode == 2)
            {
                TransferFromSprInterleave(eeAddr, qwc, sprAddr);
                return true;
            }

            if (mode == 1)
            {
                // Atomic DMA model: a destination chain is one DMA transaction.
                // Keep consuming the current payload/tag state until a real chain
                // termination condition is reached; do not expose an in-progress
                // MADR/SADR/QWC state to the scheduler between tags.
                while (true)
                {
                    if (TransferFromSprChain(ref eeAddr, qwc, ref sprAddr, chcr))
                    {
                        Dmac.ResumeMfifoDrain();
                        return true;
                    }

                    eeAddr = NormalizeFromSprDest(RAM.HW_REGS[0xD010 >> 2]);
                    qwc = RAM.HW_REGS[0xD020 >> 2];
                    sprAddr = RAM.HW_REGS[0xD080 >> 2] & ScratchpadMask;
                    chcr = RAM.HW_REGS[0xD000 >> 2];
                }
            }

            FastCopySprToEe(ref eeAddr, qwc, ref sprAddr);

            RAM.HW_REGS[0xD010 >> 2] = eeAddr;   // DMA8 MADR
            RAM.HW_REGS[0xD080 >> 2] = sprAddr;  // DMA8 SADR
            RAM.HW_REGS[0xD020 >> 2] = 0;        // DMA8 QWC

            UpdateStadrIfFromSprStall(eeAddr);

            Dmac.ResumeMfifoDrain();
            return true;
        }

        // D_CTRL.STS (bits 4-5) value 2 selects fromSPR as the stall-control
        // source; the DMAC then paces drain channels against D_STADR (0xE060).
        private static void UpdateStadrIfFromSprStall(uint madr)
        {
            if (((RAM.HW_REGS[0xE000 >> 2] >> 4) & 0x3u) == 2u)
            {
                RAM.HW_REGS[0xE060 >> 2] = madr;
                Dmac.NotifyStallSourceProgress();
            }
        }

        private static bool TransferFromSprChain(ref uint eeAddr, uint initialQwc, ref uint sprAddr, uint chcr)
        {
            bool tie = (chcr & 0x80u) != 0;
            bool done;

            if (initialQwc != 0)
            {
                uint registerQwc = RAM.HW_REGS[0xD020 >> 2];
                uint transferQwc = registerQwc != 0 && registerQwc < initialQwc ? registerQwc : initialQwc;
                uint remainingQwc = registerQwc > transferQwc ? registerQwc - transferQwc : 0u;
                uint invStart = eeAddr;
                TransferFromSprQwordsNoInvalidate(ref eeAddr, transferQwc, ref sprAddr);

                uint latchedTag = RAM.HW_REGS[0xD000 >> 2];
                uint latchedId = (latchedTag >> 28) & 0x7u;
                bool writesMfifo = IsInMfifoRing(invStart);
                done = remainingQwc == 0 && (writesMfifo || latchedId == 7u);
                // CNTS stall control publishes the post-transfer MADR.
                if (remainingQwc == 0 && latchedId == 0u)
                    UpdateStadrIfFromSprStall(eeAddr);
                RAM.HW_REGS[0xD020 >> 2] = remainingQwc;
            }
            else
            {
                uint tagAddr = sprAddr & ScratchpadMask;
                global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.EE_SCRATCHPAD + tagAddr, 16, false);
                uint tag0 = RAM.EE_SCRATCHPAD[tagAddr >> 2];
                uint tag1 = RAM.EE_SCRATCHPAD[((tagAddr + 4u) & ScratchpadMask) >> 2];
                uint tag2 = RAM.EE_SCRATCHPAD[((tagAddr + 8u) & ScratchpadMask) >> 2];
                uint tag3 = RAM.EE_SCRATCHPAD[((tagAddr + 12u) & ScratchpadMask) >> 2];
                sprAddr = (sprAddr + 16u) & ScratchpadMask;

                uint tagQwc = tag0 & 0xFFFFu;
                uint tagId = (tag0 >> 28) & 0x7u;
                bool tagIrq = (tag0 & 0x80000000u) != 0;

                RAM.HW_REGS[0xD000 >> 2] =
                    (RAM.HW_REGS[0xD000 >> 2] & 0x0000FFFFu) | (tag0 & 0xFFFF0000u);

                // Destination from the tag: VU windows keep the full address,
                // RAM-class destinations fold to physical (see NormalizeFromSprDest).
                eeAddr = NormalizeFromSprDest(tag1);
                TransferFromSprQwordsNoInvalidate(ref eeAddr, tagQwc, ref sprAddr);

                // DMA8 destination chains define CNTS, CNT, and END. CNTS/CNT
                // continue with the next tag in scratchpad; END terminates.
                done = tagId == 7u || (tie && tagIrq);

                if (tagId == 0u)
                    UpdateStadrIfFromSprStall(eeAddr);
            }

            RAM.HW_REGS[0xD010 >> 2] = eeAddr;
            RAM.HW_REGS[0xD080 >> 2] = sprAddr;
            if (initialQwc == 0)
                RAM.HW_REGS[0xD020 >> 2] = 0;
            return done;
        }

        private static void TransferFromSprQwordsNoInvalidate(ref uint eeAddr, uint qwc, ref uint sprAddr)
        {
            FastCopySprToEe(ref eeAddr, qwc, ref sprAddr);
        }

        private static uint SelectVuWindowOffsetWords(uint addr)
        {
            SelectVuWindow(addr, out uint offset);
            return offset >> 2;
        }

        public bool DmaToSpr(uint madr, uint qwc, uint sadr, uint chcr)
        {

            // DMA9: EE RAM -> SPR
            uint mode = (chcr >> 2) & 0x3u;
            if (mode == 1u)
            {
                // Atomic DMA model: exhaust the complete source chain inside this
                // invocation. TransferToSprChain remains the authoritative single
                // tag/payload state machine; we simply keep feeding it the register
                // state it published until it reaches REFE/END/TIE termination.
                while (true)
                {
                    if (TransferToSprChain(madr, qwc, sadr, chcr))
                        return true;

                    madr = RAM.HW_REGS[DMA9_MADR >> 2];
                    qwc = RAM.HW_REGS[DMA9_QWC >> 2];
                    sadr = RAM.HW_REGS[DMA9_SADR >> 2] & ScratchpadMask;
                    chcr = RAM.HW_REGS[DMA9_CHCR >> 2];
                }
            }

            if (mode == 2u)
            {
                TransferToSprInterleave(madr, qwc, sadr);
                return true;
            }

            // Preserve the physical region, including VU readback windows.
            uint eeAddr = NormalizeFromSprDest(madr);
            uint sprAddr = sadr & ScratchpadMask;

            FastCopyEeToSpr(ref eeAddr, qwc, ref sprAddr);

            RAM.HW_REGS[0xD410 >> 2] = eeAddr;   // DMA9 MADR
            RAM.HW_REGS[0xD480 >> 2] = sprAddr;  // DMA9 SADR
            RAM.HW_REGS[0xD420 >> 2] = 0;        // DMA9 QWC

            return true;
        }

        private bool TransferToSprChain(uint madr, uint qwc, uint sadr, uint chcr)
        {
            uint eeAddr = madr;
            uint sprAddr = sadr & ScratchpadMask;

            if (qwc != 0)
            {
                bool terminalAfterPayload = toSprChainTerminalAfterPayload || InitialToSprChainPayloadIsTerminal(chcr);
                uint remaining = RAM.HW_REGS[DMA9_QWC >> 2];
                uint chunk = Math.Min(qwc, remaining == 0 ? qwc : remaining);

                FastCopyEeToSpr(ref eeAddr, chunk, ref sprAddr);

                remaining = remaining > chunk ? remaining - chunk : 0;
                // Preserve the address region across chunked resumes.
                RAM.HW_REGS[DMA9_MADR >> 2] = IsSprDmaAddress(eeAddr)
                    ? AlignDmaAddress(eeAddr)
                    : NormalizeFromSprDest(eeAddr);
                if (((RAM.HW_REGS[DMA9_CHCR >> 2] >> 28) & 0x7u) == 1u)
                    RAM.HW_REGS[DMA9_TADR >> 2] = AlignDmaAddress(eeAddr);
                RAM.HW_REGS[DMA9_SADR >> 2] = sprAddr & ScratchpadMask;
                RAM.HW_REGS[DMA9_QWC >> 2] = remaining;

                if (remaining != 0)
                    return false;

                bool done = terminalAfterPayload;
                toSprChainTerminalAfterPayload = false;
                return done;
            }

            uint tagAddr = AlignDmaAddress(RAM.HW_REGS[DMA9_TADR >> 2]);
            if (ClassifyFromSprDest(tagAddr) == FromSprDest.VuMem)
                SyncVu1BeforeSprAccess(tagAddr);

            uint tag0 = ReadDma32(tagAddr);
            uint tag1 = ReadDma32(tagAddr + 4u);
            uint tag2 = ReadDma32(tagAddr + 8u);
            uint tag3 = ReadDma32(tagAddr + 12u);
            uint tagQwc = tag0 & 0xFFFFu;
            uint tagId = (tag0 >> 28) & 0x7u;
            bool tagIrq = (tag0 & 0x80000000u) != 0;
            // REF/REFS source addresses may point at the VU windows (results
            // readback): keep those full; scratchpad and RAM normalize as before.
            uint addr = IsSprDmaAddress(tag1)
                ? AlignDmaAddress(tag1)
                : NormalizeFromSprDest(tag1);
            uint nextTag = IncrementDmaAddress(tagAddr, 16u);
            uint nextAfterPayload = IncrementDmaAddress(nextTag, tagQwc * 16u);
            uint asp = (chcr >> 4) & 0x3u;
            uint dataAddr;
            uint postTadr;
            bool terminal = false;

            switch (tagId)
            {
                case 0: // REFE
                    dataAddr = addr;
                    postTadr = nextTag;
                    terminal = true;
                    break;
                case 1: // CNT
                    dataAddr = nextTag;
                    postTadr = dataAddr;
                    break;
                case 2: // NEXT
                    dataAddr = nextTag;
                    postTadr = addr;
                    break;
                case 3: // REF
                case 4: // REFS
                    dataAddr = addr;
                    postTadr = nextTag;
                    break;
                case 5: 
                case 6: 
                    return true;
                case 7: // END
                    dataAddr = nextTag;
                    postTadr = tagAddr;
                    terminal = true;
                    break;
                default:
                    return true;
            }

            if (tagIrq && (chcr & 0x80u) != 0)
                terminal = true;

            RAM.HW_REGS[DMA9_CHCR >> 2] = (RAM.HW_REGS[DMA9_CHCR >> 2] & 0x0000FFFFu) | (chcr & 0x0000FFFFu) | (tag0 & 0xFFFF0000u);
            RAM.HW_REGS[DMA9_MADR >> 2] = dataAddr;
            RAM.HW_REGS[DMA9_TADR >> 2] = postTadr;
            RAM.HW_REGS[DMA9_QWC >> 2] = tagQwc;
            toSprChainTerminalAfterPayload = terminal;

            if ((chcr & 0x40u) != 0)
            {
                uint tagSprAddr = sprAddr;
                WriteDma32ToSpr(ref tagSprAddr, tag0);
                WriteDma32ToSpr(ref tagSprAddr, tag1);
                WriteDma32ToSpr(ref tagSprAddr, tag2);
                WriteDma32ToSpr(ref tagSprAddr, tag3);
                RAM.HW_REGS[DMA9_SADR >> 2] = tagSprAddr & ScratchpadMask;
            }

            return tagQwc == 0 && terminal;
        }

        private static bool InitialToSprChainPayloadIsTerminal(uint chcr)
        {
            uint latchedId = (chcr >> 28) & 0x7u;
            bool latchedIrq = (chcr & 0x80000000u) != 0;
            return latchedId == 0u || latchedId == 7u || (latchedIrq && (chcr & 0x80u) != 0);
        }

        private static uint GetToSprAsr(uint index)
        {
            return RAM.HW_REGS[(index == 0 ? DMA9_ASR0 : DMA9_ASR1) >> 2];
        }

        private static void SetToSprAsr(uint index, uint value)
        {
            RAM.HW_REGS[(index == 0 ? DMA9_ASR0 : DMA9_ASR1) >> 2] = AlignDmaAddress(value);
        }

        // A word of a VU window (the emitted toSPR's tag read).
        internal static uint ReadVuWindow32(uint addr) => ReadDma32(addr);

        private static uint ReadDma32(uint addr)
        {
            switch (ClassifyFromSprDest(addr))
            {
                case FromSprDest.Ram:
                    return global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.EE[(addr & 0x1FFFFFFCu) >> 2]);
                case FromSprDest.Scratchpad:
                    return global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.EE_SCRATCHPAD[(addr & ScratchpadMask) >> 2]);
                case FromSprDest.VuMem:
                    uint[] memory = SelectVuWindow(addr, out uint offset);
                    return memory[(offset + (addr & 0xCu)) >> 2];
                case FromSprDest.Discard:
                    return 0;
                default:
                    throw new Dmac.DmaBusErrorException();
            }
        }

        private static bool IsSprDmaAddress(uint addr)
        {
            return (addr & 0x70000000u) == 0x70000000u;
        }

        private static uint AlignDmaAddress(uint addr)
        {
            return IsSprDmaAddress(addr)
                ? (ScratchpadBase | (addr & ScratchpadMask & 0x3FF0u))
                : (addr & DmaMainQwordMask);
        }

        internal static uint IncrementDmaAddress(uint addr, uint bytes)
        {
            return IsSprDmaAddress(addr)
                ? (ScratchpadBase | ((addr + bytes) & ScratchpadMask & 0x3FF0u))
                : ((addr + bytes) & DmaMainQwordMask);
        }

        private static void WriteDma32ToSpr(ref uint sprAddr, uint value)
        {
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.EE_SCRATCHPAD + (sprAddr & ScratchpadMask & ~3u), 4, true);
            RAM.EE_SCRATCHPAD[(sprAddr & ScratchpadMask) >> 2] = value;
            DmaTrace.NoteWord(RAM.EE_SCRATCHPAD, sprAddr & ScratchpadMask, 4, value);
            sprAddr = (sprAddr + 4u) & ScratchpadMask;
        }

        private static void TransferToSprInterleave(uint eeAddr, uint qwc, uint sprAddr)
        {
            uint sqwc = RAM.HW_REGS[0xE030 >> 2];
            uint skipQwc = sqwc & 0xFFu;
            uint transferQwc = (sqwc >> 16) & 0xFFu;

            if (transferQwc == 0)
                transferQwc = qwc;

            uint remaining = qwc;
            while (remaining != 0)
            {
                uint chunk = Math.Min(remaining, transferQwc);
                FastCopyEeToSpr(ref eeAddr, chunk, ref sprAddr);
                remaining -= chunk;
                eeAddr += skipQwc * 16u;
            }

            RAM.HW_REGS[DMA9_MADR >> 2] = AlignDmaAddress(eeAddr);
            RAM.HW_REGS[DMA9_SADR >> 2] = sprAddr & ScratchpadMask;
            RAM.HW_REGS[DMA9_QWC >> 2] = 0;
        }

        private static void TransferFromSprInterleave(uint eeAddr, uint qwc, uint sprAddr)
        {
            uint sqwc = RAM.HW_REGS[0xE030 >> 2];
            uint skipQwc = sqwc & 0xFFu;
            uint transferQwc = (sqwc >> 16) & 0xFFu;

            if (transferQwc == 0)
                transferQwc = qwc;

            uint remaining = qwc;
            while (remaining != 0)
            {
                uint chunk = Math.Min(remaining, transferQwc);
                // Routed copy: destination may be RAM, scratchpad, VU memory, or
                // the discard page (see ClassifyFromSprDest).
                FastCopySprToEe(ref eeAddr, chunk, ref sprAddr);
                remaining -= chunk;
                eeAddr += skipQwc * 16u;
            }

            RAM.HW_REGS[0xD010 >> 2] = eeAddr;
            RAM.HW_REGS[0xD080 >> 2] = sprAddr;
            RAM.HW_REGS[0xD020 >> 2] = 0;

            UpdateStadrIfFromSprStall(eeAddr);

            Dmac.ResumeMfifoDrain();
        }

        private enum FromSprDest { Ram, Scratchpad, VuMem, Discard, Invalid }

        // SPR has a different map from VIF/GIF: VU windows are valid, but the
        // ordinary DMA scratchpad alias at 0x10000000 is not.
        private static uint NormalizeFromSprDest(uint addr)
        {
            return AlignDmaAddress(addr);
        }

        private static FromSprDest ClassifyFromSprDest(uint addr)
        {
            if ((addr & 0x70000000u) == 0x70000000u)
                return FromSprDest.Scratchpad;

            uint physical = addr & 0x1FFFFFF0u;
            if (physical < DmaMainSize)
                return FromSprDest.Ram;
            if (physical < 0x10000000u)
                return FromSprDest.Discard;
            if (physical >= 0x11000000u && physical < 0x11010000u)
                return FromSprDest.VuMem;
            return FromSprDest.Invalid;
        }

        internal static unsafe void SyncVu1BeforeSprAccess(uint physAddr)
        {
            // A VU0 window is only accessible while VU0 is stopped: the program runs to its
            // E-bit before the transfer reads or writes its memory, and the EE pays that
            // time. Levelling to EE time is not enough -- our EE gets more done per cycle
            // than the real one, so the EE can kick the next fromSPR batch (e.g. to
            // 0x11004A00 straight before VCALLMS) while the program that reads the
            // previous batch is still running, and the program's input is overwritten mid-run.
            // Each finish entry is one bounded slice that answers non-zero while the
            // program still runs.
            var vu0 = PX86.PS2Emulator.VU.VU0.VU0.instance;
            if (physAddr < 0x11008000u && vu0.Running)
            {
                if (Vif.instance.vu0SmartV2Mode)
                {
                    while (vu0.Running && vu0.SmartV2FinishX86() != 0) { }
                }
                else if (Vif.instance.vu0RecompilerMode)
                {
                    while (vu0.Running && vu0.FinishX86() != 0) { }
                }
                else
                {
                    while (!vu0.FinishProgram(HWController.instance.ee)) { }
                }
            }

            if (PX86.PS2Emulator.VU.VU0.VU0.instance.Running &&
                (int)(HWController.instance.ee.CPr[9] - PX86.PS2Emulator.VU.VU0.VU0.instance.runState->Count) > 0)
            {
                if (Vif.instance.vu0SmartV2Mode)
                    PX86.PS2Emulator.VU.VU0.VU0.instance.SmartV2SyncX86();
                else if (Vif.instance.vu0RecompilerMode)
                    PX86.PS2Emulator.VU.VU0.VU0.instance.SyncX86();
                else
                    PX86.PS2Emulator.VU.VU0.VU0.SyncToEe();
            }
            PX86.PS2Emulator.HWController.Vif.SyncVu1ToEe();

            if (physAddr < 0x11008000u)
                return; // VU0 windows: level is enough; VU0 has no XGKICK/GIF side to drain.

            var v1 = PX86.PS2Emulator.VU.VU1.VU1.instance;
            if (v1 != null && v1.Running)
            {
                if (Vif.instance.vu1Threaded)
                    return; // The consumer-side sync above waits on the owning worker.
                if (Vif.instance.vu1CdMode)
                    v1.RunX86Chain();
                else if (Vif.instance.vu1SmartVuMode)
                    v1.SmartRunX86Chain();
                else if (Vif.instance.vu1SmartV2Mode)
                    v1.SmartV2RunX86Chain();
                else
                {
                    int debt = unchecked((int)(HWController.instance.ee.CPr[9] - v1.runState->Count));
                    v1.Run(debt > 0 ? (uint)debt : 0u);
                }
            }
        }

        private static uint[] SelectVuWindow(uint addr, out uint offset)
        {
            switch (addr & 0x0000C000u)
            {
                case 0x0000u: offset = addr & 0xFF0u; return RAM.VU0_CODE;
                case 0x4000u: offset = addr & 0xFF0u; return RAM.VU0_DATA;
                case 0x8000u: offset = addr & 0x3FF0u; return RAM.VU1_CODE;
                default: offset = addr & 0x3FF0u; return RAM.VU1_DATA;
            }
        }

        internal static void CopyQwordBetweenVuMemAndSpr(uint addr, ref uint sprAddr, bool toSpr)
        {
            uint[] vuMem = SelectVuWindow(addr, out uint offset);

            uint spr = sprAddr & ScratchpadMask & ~0xFu;

            for (int w = 0; w < 4; w++)
            {
                uint sprIndex = ((spr + (uint)(w * 4)) & ScratchpadMask) >> 2;
                uint vuIndex = (offset >> 2) + (uint)w;
                global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.EE_SCRATCHPAD + (sprIndex << 2), 4, toSpr);
                if (toSpr)
                {
                    RAM.EE_SCRATCHPAD[sprIndex] = vuMem[vuIndex];
                    DmaTrace.NoteWord(RAM.EE_SCRATCHPAD, sprIndex << 2, 4, vuMem[vuIndex]);
                }
                else
                    vuMem[vuIndex] = RAM.EE_SCRATCHPAD[sprIndex];
            }


            sprAddr = (sprAddr + 16u) & ScratchpadMask;
        }

        // Micro memory written by an SPR transfer rather than an MPG. The words
        // land through the same window as everything else, so the range is collected
        // across the transfer and handed to VIF once, at the end -- VIF is what owns
        // compiling microcode, and one call per qword would make one program per qword.
        private static uint vu1CodeWriteFirst;
        private static uint vu1CodeWriteLast;
        private static bool vu1CodeWritten;
        private static uint vu0CodeWriteFirst;
        private static uint vu0CodeWriteLast;
        private static bool vu0CodeWritten;

        internal static void NoteVuCodeWrite(uint addr)
        {
            if ((addr & 0x0000C000u) == 0)
            {
                uint vu0Word = (addr & 0xFF0u) >> 2;
                if (!vu0CodeWritten)
                {
                    vu0CodeWritten = true;
                    vu0CodeWriteFirst = vu0Word;
                    vu0CodeWriteLast = vu0Word + 3u;
                }
                else
                {
                    if (vu0Word < vu0CodeWriteFirst) vu0CodeWriteFirst = vu0Word;
                    if (vu0Word + 3u > vu0CodeWriteLast) vu0CodeWriteLast = vu0Word + 3u;
                }
                return;
            }
            if ((addr & 0x0000C000u) != 0x8000u)
                return;

            uint word = (addr & 0x3FF0u) >> 2;
            if (!vu1CodeWritten)
            {
                vu1CodeWritten = true;
                vu1CodeWriteFirst = word;
                vu1CodeWriteLast = word + 3u;
                return;
            }
            if (word < vu1CodeWriteFirst) vu1CodeWriteFirst = word;
            if (word + 3u > vu1CodeWriteLast) vu1CodeWriteLast = word + 3u;
        }

        internal static void PublishVuCodeWrites()
        {
            if (vu0CodeWritten)
            {
                vu0CodeWritten = false;
                Vif.RecompileVu0CodeRange(vu0CodeWriteFirst, vu0CodeWriteLast - vu0CodeWriteFirst + 1u);
            }
            if (!vu1CodeWritten)
                return;
            vu1CodeWritten = false;
            Vif.RecompileVu1CodeRange(vu1CodeWriteFirst, vu1CodeWriteLast - vu1CodeWriteFirst + 1u);
        }

        private static void CopyQwordFromSprToVuMem(uint addr, uint sprAddr)
        {
            uint tmp = sprAddr;
            CopyQwordBetweenVuMemAndSpr(addr, ref tmp, toSpr: false);
        }

        private static void FastCopySprToEe(ref uint eeAddr, uint qwc, ref uint sprAddr)
        {
            if (qwc == 0)
                return;

            eeAddr = NormalizeFromSprDest(eeAddr);
            sprAddr &= ScratchpadMask & ~0xFu;
            if (ClassifyFromSprDest(eeAddr) == FromSprDest.VuMem)
                SyncVu1BeforeSprAccess(eeAddr & 0x1FFFFFF0u);
            uint bytes = qwc * 16u;
            uint dst = eeAddr & DmaMainQwordMask;
            uint src = sprAddr & ScratchpadMask;

            if (ClassifyFromSprDest(eeAddr) == FromSprDest.Ram &&
                !IsInMfifoRing(dst) && dst + bytes <= DmaMainSize && src + bytes <= ScratchpadSize)
            {
                NativeHelpers.CopyToEeRam(NativeHelpers.EeScratchpadPtr, src, dst, bytes);
                eeAddr = (dst + bytes) & DmaMainQwordMask;
                sprAddr = (src + bytes) & ScratchpadMask;
                return;
            }

            uint routedStartWord = (eeAddr & DmaMainMask) >> 2;

            // Into the MFIFO ring: every qword stays in the ring (each wraps to its start),
            // so the transfer is whole runs up to the ring's end or the scratchpad's, each
            // copied (and invalidated) at once instead of qword by qword.
            if (ClassifyFromSprDest(eeAddr) == FromSprDest.Ram && IsInMfifoRing(eeAddr))
            {
                uint ringEnd = (RAM.HW_REGS[0xE050 >> 2] & DmaMainQwordMask) +
                    (RAM.HW_REGS[0xE040 >> 2] & DmaMainQwordMask) + 16u;
                uint ringDst = WrapMfifoAddress(eeAddr) & DmaMainMask;
                uint ringSrc = src;
                uint remaining = bytes;
                while (remaining != 0)
                {
                    uint chunk = Math.Min(remaining, Math.Min(ringEnd - ringDst, ScratchpadSize - ringSrc));
                    NativeHelpers.CopyToEeRam(NativeHelpers.EeScratchpadPtr, ringSrc, ringDst, chunk);
                    remaining -= chunk;
                    ringSrc = (ringSrc + chunk) & ScratchpadMask;
                    ringDst = WrapMfifoAddress(ringDst + chunk) & DmaMainMask;
                }
                eeAddr = ringDst;
                sprAddr = ringSrc;
                NativeHelpers.InvalidateEeRam(routedStartWord, qwc * 4u);
                PublishVuCodeWrites();
                return;
            }

            for (uint q = 0; q < qwc; q++)
            {
                switch (ClassifyFromSprDest(eeAddr))
                {
                    case FromSprDest.Ram:
                        CopyQwordFromSprNoInvalidate(ref eeAddr, sprAddr);
                        break;
                    case FromSprDest.Scratchpad:
                        NativeHelpers.Move(NativeHelpers.EeScratchpadPtr, sprAddr,
                            NativeHelpers.EeScratchpadPtr, eeAddr & ScratchpadMask, 16u);
                        eeAddr = IncrementDmaAddress(eeAddr, 16u);
                        break;
                    case FromSprDest.VuMem:
                        CopyQwordFromSprToVuMem(eeAddr, sprAddr);
                        NoteVuCodeWrite(eeAddr);
                        eeAddr = IncrementDmaAddress(eeAddr, 16u);
                        break;
                    case FromSprDest.Discard:
                        eeAddr = IncrementDmaAddress(eeAddr, 16u);
                        break;
                    default:
                        throw new Dmac.DmaBusErrorException();
                }
                sprAddr = (sprAddr + 16u) & ScratchpadMask;
            }

            // One native InvalidateRange over the routed run's RAM words (MFIFO ring writes
            // invalidate through their chained copier).
            NativeHelpers.InvalidateEeRam(routedStartWord, qwc * 4u);
            PublishVuCodeWrites();
        }

        private static void FastCopyEeToSpr(ref uint eeAddr, uint qwc, ref uint sprAddr)
        {
            if (qwc == 0)
                return;

            eeAddr = NormalizeFromSprDest(eeAddr);
            sprAddr &= ScratchpadMask & ~0xFu;
            uint bytes = qwc * 16u;
            if (IsSprDmaAddress(eeAddr))
            {
                CopyScratchToSpr(ref eeAddr, bytes, ref sprAddr);
                return;
            }

            if (ClassifyFromSprDest(eeAddr) == FromSprDest.VuMem)
                SyncVu1BeforeSprAccess(eeAddr);

            uint src = eeAddr & DmaMainQwordMask;
            uint dst = sprAddr & ScratchpadMask;
            if (ClassifyFromSprDest(eeAddr) == FromSprDest.Ram &&
                src + bytes <= DmaMainSize && dst + bytes <= ScratchpadSize)
            {
                NativeHelpers.Copy(NativeHelpers.EeRamPtr, src, NativeHelpers.EeScratchpadPtr, dst, bytes);
                eeAddr = (src + bytes) & DmaMainQwordMask;
                sprAddr = (dst + bytes) & ScratchpadMask;
                return;
            }

            for (uint q = 0; q < qwc; q++)
            {
                switch (ClassifyFromSprDest(eeAddr))
                {
                    case FromSprDest.Ram:
                        NativeHelpers.Copy(NativeHelpers.EeRamPtr, eeAddr,
                            NativeHelpers.EeScratchpadPtr, sprAddr, 16u);
                        sprAddr = (sprAddr + 16u) & ScratchpadMask;
                        break;
                    case FromSprDest.VuMem:
                        CopyQwordBetweenVuMemAndSpr(eeAddr, ref sprAddr, toSpr: true);
                        break;
                    case FromSprDest.Discard:
                        new Span<uint>(RAM.EE_SCRATCHPAD + ((sprAddr & ScratchpadMask) >> 2), 4).Clear();
                        sprAddr = (sprAddr + 16u) & ScratchpadMask;
                        break;
                    default:
                        throw new Dmac.DmaBusErrorException();
                }
                eeAddr = IncrementDmaAddress(eeAddr, 16u);
            }

        }

        private static void CopyScratchToSpr(ref uint eeAddr, uint bytes, ref uint sprAddr)
        {
            uint src = eeAddr & ScratchpadMask;
            uint dst = sprAddr & ScratchpadMask;
            uint traceSrc = src;
            uint traceDst = dst;

            if (src + bytes <= ScratchpadSize && dst + bytes <= ScratchpadSize)
            {
                NativeHelpers.Move(NativeHelpers.EeScratchpadPtr, src, NativeHelpers.EeScratchpadPtr, dst, bytes);
                eeAddr = ScratchpadBase | ((src + bytes) & ScratchpadMask & 0x3FF0u);
                sprAddr = (dst + bytes) & ScratchpadMask;
                return;
            }

            uint remaining = bytes;
            while (remaining != 0)
            {
                uint chunk = Math.Min(remaining, Math.Min(ScratchpadSize - src, ScratchpadSize - dst));
                NativeHelpers.Move(NativeHelpers.EeScratchpadPtr, src, NativeHelpers.EeScratchpadPtr, dst, chunk);
                remaining -= chunk;
                src = (src + chunk) & ScratchpadMask;
                dst = (dst + chunk) & ScratchpadMask;
            }

            eeAddr = ScratchpadBase | (src & 0x3FF0u);
            sprAddr = dst & ScratchpadMask;
        }

        private static void CopyQwordFromSprNoInvalidate(ref uint eeAddr, uint sprAddr)
        {
            if (IsInMfifoRing(eeAddr))
            {
                WriteMfifoQword(eeAddr, sprAddr);
                eeAddr = WrapMfifoAddress(eeAddr + 16u);
                return;
            }

            uint dst = eeAddr & DmaMainMask;
            uint src = sprAddr & ScratchpadMask;
            if (src <= ScratchpadSize - 16u && dst <= DmaMainSize - 16u)
            {
                NativeHelpers.Copy(NativeHelpers.EeScratchpadPtr, src, NativeHelpers.EeRamPtr, dst, 16u);
            }
            else
            {
                uint first = Math.Min(16u, ScratchpadSize - src);
                NativeHelpers.Copy(NativeHelpers.EeScratchpadPtr, src, NativeHelpers.EeRamPtr, dst, first);
                if (first != 16u)
                    NativeHelpers.Copy(NativeHelpers.EeScratchpadPtr, 0u, NativeHelpers.EeRamPtr, dst + first, 16u - first);
            }

            eeAddr = (eeAddr + 16u) & DmaMainQwordMask;
        }

        private static void WriteMfifoQword(uint addr, uint sprAddr)
        {
            uint dst = WrapMfifoAddress(addr) & DmaMainMask;
            uint src = sprAddr & ScratchpadMask;
            if (src <= ScratchpadSize - 16u)
            {
                NativeHelpers.CopyToEeRam(NativeHelpers.EeScratchpadPtr, src, dst, 16u);
            }
            else
            {
                uint first = ScratchpadSize - src;
                NativeHelpers.CopyToEeRam(NativeHelpers.EeScratchpadPtr, src, dst, first);
                NativeHelpers.CopyToEeRam(NativeHelpers.EeScratchpadPtr, 0u, dst + first, 16u - first);
            }
        }

        private static bool IsInMfifoRing(uint addr)
        {
            uint rbsr = RAM.HW_REGS[0xE040 >> 2];
            if (rbsr == 0)
                return false;

            uint baseAddr = RAM.HW_REGS[0xE050 >> 2] & DmaMainQwordMask;
            uint endExclusive = baseAddr + rbsr + 16u;
            uint physical = addr & DmaMainQwordMask;
            return physical >= baseAddr && physical < endExclusive;
        }

        private static uint WrapMfifoAddress(uint addr)
        {
            uint baseAddr = RAM.HW_REGS[0xE050 >> 2] & DmaMainQwordMask;
            uint mask = RAM.HW_REGS[0xE040 >> 2] & DmaMainQwordMask;
            return baseAddr + (addr & mask);
        }

    }
}
