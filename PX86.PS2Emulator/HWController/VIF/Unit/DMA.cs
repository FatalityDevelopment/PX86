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
            public bool DmaTransfer(uint madr, uint qwc, uint chcr)
            {
                // The GIF can resume this channel from inside CheckQueue's own processing
                // (its inline PATH2 drain ends in a VIF1 resume). A transfer nested there runs
                // against this unit's half-processed state, so it is refused like any other
                // not-yet-accepted transfer and resumed once that processing returns.
                if (queueProcessing)
                {
                    lastDmaAcceptedQwc = 0;
                    dmaSourceChainPause = true;
                    dmaRefusedDuringQueue = true;
                    return false;
                }

                dmaSourceChainPause = false;
                interruptLatchedThisInput = false;
                lastDmaAcceptedQwc = 0;

                if (qwc == 0)
                    return true;
                uint initialAcceptedQwc = 0;
                // Mid-DIRECT, this transfer may go straight to PATH2 only when no words of
                // an earlier transfer are still retained: those come first in the stream. Sending
                // this one ahead of them spent the DIRECT's count on the wrong data, and the
                // retained payload words were then parsed as VIFcodes (ER1, PATH2 left mid-packet).
                if (id == 1 && pendingDirect && directWordCount == 0 && deferredInputRead >= deferredInputCount &&
                    !stalledStop && !stalledForceBreak && !stalledInterrupt)
                {
                    uint directQwc = qwc < pendingDirectQwc ? qwc : pendingDirectQwc;
                    if (directQwc != 0 && TrySendDirectDmaBlockToGif(madr, directQwc, out uint sentQwc))
                    {
                        directQwordCount += sentQwc;
                        pendingDirectQwc -= sentQwc;
                        num = pendingDirectQwc > 0xFFu ? 0xFFu : pendingDirectQwc;
                        initialAcceptedQwc = sentQwc;
                        madr = IncrementDmaAddress(madr, sentQwc << 4);
                        qwc -= sentQwc;

                        if (pendingDirectQwc == 0)
                        {
                            pendingDirect = false;
                            pendingDirectHl = false;
                            parent.FinishPath2ToGif();
                        }

                        if (qwc == 0)
                        {
                            lastDmaAcceptedQwc = initialAcceptedQwc;
                            dmaCompletionPending = false;
                            dmaSourceChainPause = false;
                            vps = pendingCommandWords != 0 || pendingDirect ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                            Commit();
                            return true;
                        }
                    }
                }

                // Keep DMA delivery bounded by the retained-input capacity.
                uint addr = AlignDmaAddress(madr);
                uint accepted = 0;
                dmaCompletionPending = true;
                bool lastQwordFullyDrained = true;

                // Drain retained words from an earlier stalled transfer before
                // accepting bytes from this transfer.
                while (deferredInputRead < deferredInputCount)
                {
                    bool leftoverDrained = CheckQueueCore(completeDma: false);
                    lastQwordFullyDrained = leftoverDrained;
                    if (!leftoverDrained)
                    {
                        // This transfer has not been accepted yet.
                        lastDmaAcceptedQwc = 0;
                        dmaSourceChainPause = true;
                        return false;
                    }
                }

                // Common geometry path: parse a contiguous DMA transfer directly from
                // EE RAM/scratchpad. If parsing hits a real VIF boundary, only the
                // unconsumed tail is spilled into the retained FIFO.
                if (qwc <= (uint)(DeferredInputCapacityWords / 4) &&
                    TryProcessContiguousDmaDirect(addr, qwc, out bool directDrained))
                {
                    accepted = qwc;
                    addr = IncrementDmaAddress(addr, accepted * 16u);
                    lastQwordFullyDrained = directDrained;
                }
                // Capture a whole transfer only when it fits the fixed retained
                // buffer; larger transfers are delivered incrementally below.
                else if (qwc <= (uint)(DeferredInputCapacityWords / 4))
                {
                    AppendDeferredDma(addr, qwc);
                    bool fullyDrained = CheckQueueCore(completeDma: false);
                    lastQwordFullyDrained = fullyDrained;
                    // The transfer is already retained locally even if parser
                    // progress stopped mid-qword.
                    accepted = qwc;
                    addr = IncrementDmaAddress(addr, accepted * 16u);
                }
                else
                {
                    // Delivered a CHUNK at a time, not a qword at a time. This loop used to
                    // call AppendDeferredDma(addr, 1) and then a full CheckQueueCore pass for
                    // every single qword, so a 4096-qword geometry transfer -- an ordinary one
                    // -- paid 4096 capacity checks, 4096 compaction moves, 4096 sixteen-byte
                    // copies and 4096 whole drain passes, each ending in Commit. The qwc <=
                    // capacity path above already accepts an entire transfer with ONE copy and
                    // ONE drain, so chunking here is nothing more than that path repeated.
                    //
                    // The chunk is sized by the room actually left in the retained buffer, not
                    // by its capacity: a drain that reported progress may still be holding
                    // words, and asking for a full capacity's worth on top of those is exactly
                    // the overflow EnsureDeferredCapacity throws on.
                    while (accepted < qwc)
                    {
                        int live = deferredInputCount - deferredInputRead;
                        uint room = (uint)((DeferredInputCapacityWords - live) >> 2);
                        if (room == 0)
                            break;

                        uint chunk = Math.Min(room, qwc - accepted);

                        bool fullyDrained;
                        if (TryProcessContiguousDmaDirect(addr, chunk, out bool directChunkDrained))
                        {
                            fullyDrained = directChunkDrained;
                        }
                        else
                        {
                            AppendDeferredDma(addr, chunk);
                            // Try immediately when the VU is idle.  If a microprogram is
                            // launched, CheckQueueCore saves the parser position and returns;
                            // the EE DMAC remains active until a later SystemAdvance call
                            // drains the rest of this queued transfer.
                            fullyDrained = CheckQueueCore(completeDma: false);
                        }

                        accepted += chunk;
                        addr = IncrementDmaAddress(addr, chunk * 16u);
                        lastQwordFullyDrained = fullyDrained;

                        // Once parsed or retained locally the qwords belong to VIF even
                        // if parsing stops partway through one.
                        if (!fullyDrained)
                            break;
                    }
                }

                lastDmaAcceptedQwc = initialAcceptedQwc + accepted;

                // Completion requires both byte acceptance and retirement of any
                // synchronized command that stopped parser progress.
                if (accepted == qwc && lastQwordFullyDrained && !waitingExecCommandValid && !deferredWaitForVu && !gifWait)
                {
                    dmaCompletionPending = false;
                    dmaSourceChainPause = false;
                    return true;
                }

                // An incomplete transfer remains owned by DMAC and resumes from
                // the caller's committed cursor; do not infer completion from
                // transient stall flags.
                dmaSourceChainPause = true;
                return false;
            }

            private bool TryProcessContiguousDmaDirect(uint addr, uint qwc, out bool fullyDrained)
            {
                fullyDrained = false;
                if (qwc == 0 || qwc > (uint)(DeferredInputCapacityWords >> 2))
                    return false;

                // Only use the zero-copy parser when there is no older parser-side
                // boundary to retire first. The buffered path remains the exact
                // fallback for every synchronization-sensitive state.
                if (waitingExecCommandValid || microLaunchJustStarted || deferredWaitForVu || gifWait ||
                    stalledStop || stalledForceBreak || stalledInterrupt ||
                    deferredInputRead < deferredInputCount)
                    return false;

                bool scratch = IsSprDmaAddress(addr) || (addr >= 0x10000000u && addr < 0x10004000u);
                uint byteOffset = scratch ? addr & DmaScratchMask : addr;
                uint byteCount = qwc << 4;
                uint backingSize;
                nuint backing;

                if (scratch)
                {
                    backingSize = DmaScratchMask + 1u;
                    backing = NativeHelpers.EeScratchpadPtr;
                }
                else if (addr <= DmaMainMask)
                {
                    backingSize = DmaMainMask + 1u;
                    global::PX86.PS2Emulator.GS.PS2Vulkan.FinishDownloads();
                    backing = NativeHelpers.EeRamPtr;
                }
                else
                {
                    return false;
                }

                // Wrapping transfers stay on the existing buffered path. The common
                // geometry DMA is contiguous, which lets the parser consume EE RAM
                // directly without the EE-RAM -> deferred FIFO copy.
                if ((ulong)byteOffset + byteCount > backingSize)
                    return false;

                uint* source = (uint*)(backing + byteOffset);
                int startSlot = (int)((byteOffset >> 2) & 3u);
                int totalWords = checked((int)qwc << 2);
                int wordIndex = 0;

                vuExecuting = parent.IsVuMicroRunning(id);
                deferredResumeScheduled = false;
                fullyDrained = DirectLoop(source, scratch, byteOffset, startSlot, totalWords, wordIndex);
                return true;
            }

            // TryProcessContiguousDmaDirect's walk over the transfer from wordIndex on. The
            // emitted VIF1 MFIFO walk (GIFx86-style hand-over) re-enters here at the word it
            // did not take, with the unit state exactly as this loop leaves it there.
            private bool DirectLoop(uint* source, bool scratch, uint byteOffset, int startSlot, int totalWords, int wordIndex)
            {
                while (wordIndex < totalWords)
                {
                    if (stalledStop || stalledForceBreak || stalledInterrupt)
                    {
                        AppendDeferredPointer(source + wordIndex, startSlot + wordIndex, totalWords - wordIndex);
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        return false;
                    }

                    if (ShouldPauseDirectForGif())
                    {
                        AppendDeferredPointer(source + wordIndex, startSlot + wordIndex, totalWords - wordIndex);
                        return false;
                    }

                    // DIRECT/DIRECTHL encountered inside this same DMA can bypass
                    // ProcessWord entirely for complete qwords. The older bulk path
                    // only caught DIRECT that was already pending when DmaTransfer was
                    // entered; geometry streams commonly put the command and payload in
                    // one transfer.
                    if (id == 1 && pendingDirect && directWordCount == 0 && pendingDirectQwc != 0)
                    {
                        int availableQwc = (totalWords - wordIndex) >> 2;
                        int gifCreditQwc = parent.hw.gif?.GetPath2AdmissionQwc(pendingDirectHl) ?? availableQwc;
                        int sendQwc = Math.Min(availableQwc, checked((int)pendingDirectQwc));
                        if (sendQwc > gifCreditQwc)
                            sendQwc = gifCreditQwc;
                        if (sendQwc != 0)
                        {
                            int sourceWord = checked((int)(byteOffset >> 2)) + wordIndex;
                            int acceptedQwc = scratch
                                ? parent.hw.gif.WritePath2Fifo128BulkFromWords(RAM.EE_SCRATCHPAD, sourceWord, sendQwc, pendingDirectHl)
                                : parent.hw.gif.WritePath2Fifo128BulkFromWords(RAM.EE, sourceWord, sendQwc, pendingDirectHl);
                            if (acceptedQwc <= 0)
                                continue;

                            directQwordCount += (uint)acceptedQwc;
                            pendingDirectQwc -= (uint)acceptedQwc;
                            wordIndex += acceptedQwc << 2;
                            activeWordInQword = (startSlot + wordIndex - 1) & 3;
                            streamWordOffset = (activeWordInQword + 1) & 3;
                            num = pendingDirectQwc > 0xFFu ? 0xFFu : pendingDirectQwc;

                            if (pendingDirectQwc == 0)
                            {
                                pendingDirect = false;
                                pendingDirectHl = false;
                                parent.FinishPath2ToGif();
                            }
                            continue;
                        }
                    }

                    // An MPG payload run: its code words go through the per-word writer in
                    // order (the withdraw/publish ordering is the writer's), the VIF's own
                    // per-word bookkeeping once; the last word still completes the upload.
                    if (pendingMpg)
                    {
                        int took = DrainMpgPayload(source + wordIndex, totalWords - wordIndex);
                        if (took != 0)
                        {
                            wordIndex += took;
                            activeWordInQword = (startSlot + wordIndex - 1) & 3;
                            streamWordOffset = (activeWordInQword + 1) & 3;
                            continue;
                        }
                    }

                    // Whole UNPACK payload already lives contiguously in EE RAM.
                    // Decode it in place exactly like DrainUnpackPayloadNative does
                    // for a contiguous retained FIFO payload, but skip that FIFO copy
                    // entirely. This is the dominant geometry path.
                    if (pendingUnpack && !pendingDirect && unpackPayloadOffset == 0 &&
                        unpackWordsRemaining != 0 &&
                        pendingCommandWords == (int)unpackWordsRemaining &&
                        (long)unpackWordsRemaining * 4L <= unpackPayloadBytes &&
                        wordIndex + (int)unpackWordsRemaining <= totalWords)
                    {
                        // The emitted parser takes the open UNPACK and parses on from it. The frame
                        // is shifted back one word so the header's place (the word before the
                        // payload, never read) has a non-negative index; slots are unchanged.
                        if (parseOpenUnpackX86 != null && !pendingInterruptStall)
                        {
                            int parsedTo = parseOpenUnpackX86(source - 1, (startSlot + 3) & 3, totalWords + 1, wordIndex + 1, null) - 1;
                            if (PendingMpgCompletion[0] != 0)
                                CompletePendingMpg();
                            if (parsedTo >= wordIndex)
                            {
                                wordIndex = parsedTo;
                                if (waitingExecCommandValid || microLaunchJustStarted)
                                    return RetainAfterSynchronizedCommand(source, startSlot, totalWords, wordIndex);
                                continue;
                            }
                        }

                        int directWords = (int)unpackWordsRemaining;
                        unpackDecodeSource = (byte*)(source + wordIndex);
                        unpackPayloadOffset = directWords << 2;

                        wordIndex += directWords;
                        activeWordInQword = (startSlot + wordIndex - 1) & 3;
                        streamWordOffset = (activeWordInQword + 1) & 3;

                        pendingCommandWords = 0;
                        unpackWordsRemaining = 0;
                        num = 0u;
                        DecodeAndWriteUnpack();

                        unpackDecodeSource = null;
                        payloadIndex = 0;
                        pendingMpg = false;
                        mpgWordsRemaining = 0;
                        pendingUnpack = false;
                        vps = (int)STAT_VPS_IDLE;
                        continue;
                    }

                    // An UNPACK payload that runs past this transfer: stage what is here in one
                    // copy -- what ProcessPayloadWord does a word at a time -- stopping a word
                    // short of the end so the completing word still runs the completion.
                    if (parseCommandsX86 != null && pendingUnpack && !pendingDirect && unpackWordsRemaining > 1u &&
                        pendingCommandWords == (int)unpackWordsRemaining)
                    {
                        int take = Math.Min(totalWords - wordIndex, (int)unpackWordsRemaining - 1);
                        if (take > 0)
                        {
                            int room = (unpackPayloadBytes - unpackPayloadOffset) >> 2;
                            int staged = Math.Min(take, room > 0 ? room : 0);
                            if (staged > 0)
                            {
                                NativeHelpers.Copy((nuint)(source + wordIndex), 0u,
                                    (nuint)unpackPayload, (uint)unpackPayloadOffset, (uint)(staged << 2));
                                unpackPayloadOffset += staged << 2;
                            }
                            unpackWordsRemaining -= (uint)take;
                            pendingCommandWords -= take;
                            payloadIndex += take;
                            wordIndex += take;
                            activeWordInQword = (startSlot + wordIndex - 1) & 3;
                            streamWordOffset = (activeWordInQword + 1) & 3;
                            UpdatePayloadNum();
                            continue;
                        }
                    }

                    // No command open: the native parser runs every command it owns straight
                    // from the transfer and stops at the first one it does not.
                    if (parseCommandsX86 != null && !pendingDirect && pendingCommandWords == 0 &&
                        !pendingInterruptStall)
                    {
                        int parsedTo = parseCommandsX86(source, startSlot, totalWords, wordIndex, null);
                        if (PendingMpgCompletion[0] != 0)
                            CompletePendingMpg();
                        if (parsedTo != wordIndex)
                        {
                            wordIndex = parsedTo;
                            // The parser ran a VU-synchronised command: latched, or a launch.
                            if (waitingExecCommandValid || microLaunchJustStarted)
                                return RetainAfterSynchronizedCommand(source, startSlot, totalWords, wordIndex);
                            continue;
                        }
                    }

                    ProcessWord(source[wordIndex], (startSlot + wordIndex) & 3);
                    wordIndex++;

                    if (waitingExecCommandValid)
                    {
                        if (wordIndex < totalWords)
                            AppendDeferredPointer(source + wordIndex, startSlot + wordIndex, totalWords - wordIndex);
                        microLaunchJustStarted = false;
                        // ProcessCommand already recorded whether the hold is VU or GIF.
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        return false;
                    }

                    if (microLaunchJustStarted)
                    {
                        if (wordIndex < totalWords)
                            AppendDeferredPointer(source + wordIndex, startSlot + wordIndex, totalWords - wordIndex);
                        microLaunchJustStarted = false;
                        deferredWaitForVu = false;
                        vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                            ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                        Commit();
                        return false;
                    }
                }

                deferredWaitForVu = false;
                if (pendingInterruptStall && pendingCommandWords == 0 && !pendingDirect && !waitingExecCommandValid)
                    LatchPendingInterrupt(stallBeforeRetainedInput: false);

                vps = pendingCommandWords != 0 || pendingDirect
                    ? (int)STAT_VPS_WAIT
                    : (int)STAT_VPS_IDLE;
                Commit();
                return true;
            }

            // What DirectLoop does after a word left a VU-synchronised command latched or a
            // launch pending, for the same outcome reached inside the emitted parser.
            private bool RetainAfterSynchronizedCommand(uint* source, int startSlot, int totalWords, int wordIndex)
            {
                if (waitingExecCommandValid)
                {
                    if (wordIndex < totalWords)
                        AppendDeferredPointer(source + wordIndex, startSlot + wordIndex, totalWords - wordIndex);
                    microLaunchJustStarted = false;
                    vps = (int)STAT_VPS_WAIT;
                    Commit();
                    return false;
                }
                if (wordIndex < totalWords)
                    AppendDeferredPointer(source + wordIndex, startSlot + wordIndex, totalWords - wordIndex);
                microLaunchJustStarted = false;
                deferredWaitForVu = false;
                vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                    ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                Commit();
                return false;
            }

            // The rest of a DmaTransfer that took the direct path, from the word the emitted
            // VIF1 MFIFO walk did not parse itself: DirectLoop on, then DmaTransfer's tail.
            internal bool ContinueDirectTransfer(uint* source, bool scratch, uint byteOffset, int startSlot, int totalWords, int wordIndex, uint qwc)
            {
                bool drained = DirectLoop(source, scratch, byteOffset, startSlot, totalWords, wordIndex);
                lastDmaAcceptedQwc = qwc;
                if (drained && !waitingExecCommandValid && !deferredWaitForVu && !gifWait)
                {
                    dmaCompletionPending = false;
                    dmaSourceChainPause = false;
                    return true;
                }
                dmaSourceChainPause = true;
                return false;
            }

            // The rest of a DmaTransferWords whose two words the emitted walk appended and
            // began parsing: CheckQueueCore over what is left of them, then the tail.
            internal bool ContinueTransferWords(int remainingWords)
            {
                bool drained = CheckQueueCore(completeDma: false, maxWords: remainingWords);
                if (!drained)
                    dmaCompletionPending = true;
                dmaSourceChainPause = !drained;
                return drained;
            }

            private bool TrySendDirectDmaBlockToGif(uint addr, uint qwc, out uint sentQwc)
            {
                sentQwc = 0;
                if (qwc == 0)
                    return false;

                int gifCreditQwc = parent.hw.gif?.GetPath2AdmissionQwc(pendingDirectHl) ?? checked((int)qwc);
                if (gifCreditQwc <= 0)
                    return false;
                if (qwc > (uint)gifCreditQwc)
                    qwc = (uint)gifCreditQwc;

                uint aligned = AlignDmaAddress(addr);
                uint byteCount = qwc * 16u;

                if (!IsSprDmaAddress(aligned) && aligned <= DmaMainMask)
                {
                    uint byteOffset = aligned;
                    const uint mainSize = DmaMainMask + 1u;
                    if (byteOffset + byteCount <= mainSize)
                    {
                        global::PX86.PS2Emulator.GS.PS2Vulkan.FinishDownloads();
                        int accepted = parent.hw.gif.WritePath2Fifo128BulkFromWords(RAM.EE, (int)(byteOffset >> 2), (int)qwc, pendingDirectHl);
                        if (accepted <= 0)
                            return false;
                        sentQwc = (uint)accepted;
                        return true;
                    }
                }
                else if (IsSprDmaAddress(aligned) || (aligned >= 0x10000000u && aligned < 0x10004000u))
                {
                    uint byteOffset = aligned & DmaScratchMask;
                    const uint scratchSize = DmaScratchMask + 1u;
                    if (byteOffset + byteCount <= scratchSize)
                    {
                        int accepted = parent.hw.gif.WritePath2Fifo128BulkFromWords(RAM.EE_SCRATCHPAD, (int)(byteOffset >> 2), (int)qwc, pendingDirectHl);
                        if (accepted <= 0)
                            return false;
                        sentQwc = (uint)accepted;
                        return true;
                    }
                }

                return false;
            }

            public bool DmaTransferWords(uint w0, uint w1, uint tagAddr)
            {
                // Same rule as DmaTransfer: no transfer nested inside CheckQueue's processing.
                if (queueProcessing)
                {
                    lastDmaTagWordsAccepted = false;
                    dmaCompletionPending = true;
                    dmaSourceChainPause = true;
                    dmaRefusedDuringQueue = true;
                    return false;
                }

                interruptLatchedThisInput = false;
                lastDmaTagWordsAccepted = false;

                // Drain earlier retained words before accepting this tag's TTE words.
                while (deferredInputRead < deferredInputCount)
                {
                    if (!CheckQueueCore(completeDma: false))
                    {
                        // This tag has not been accepted yet; retry it later.
                        dmaCompletionPending = true;
                        dmaSourceChainPause = true;
                        return false;
                    }
                }

                // Append this tag's words only after earlier retained input is gone.
                bool appendedTagWords = deferredInputRead >= deferredInputCount;
                if (appendedTagWords)
                {
                    EnsureDeferredCapacity(2);
                    deferredInputWords[deferredInputCount] = w0;
                    deferredInputSlots[deferredInputCount++] = 2;
                    deferredInputWords[deferredInputCount] = w1;
                    deferredInputSlots[deferredInputCount++] = 3;
                    lastDmaTagWordsAccepted = true;
                }
                bool drained = CheckQueueCore(completeDma: false, maxWords: 2);
                // Same fix as DmaTransfer: `!drained` is already the authoritative
                // signal, don't gate the pause flag behind a separate, potentially
                // stale re-check of the individual stall flags.
                if (!drained)
                    dmaCompletionPending = true;
                dmaSourceChainPause = !drained;
                return drained;
            }

            private bool IsHardwareDmaPauseActive()
            {
                return stalledStop ||
                       stalledForceBreak ||
                       stalledInterrupt ||
                       waitingExecCommandValid ||
                       (id == 1 && gifWait);
            }

            private bool ShouldPauseDirectForGif()
            {
                if (id != 1 || !pendingDirect || directWordCount != 0)
                    return false;

                if (parent.hw.gif == null || parent.hw.gif.CanAcceptPath2Dma(pendingDirectHl))
                {
                    if (directGifWait)
                    {
                        directGifWait = false;
                        gifWait = false;
                    }
                    return false;
                }

                directGifWait = true;
                gifWait = true;
                dmaCompletionPending = true;
                dmaSourceChainPause = true;
                vps = (int)STAT_VPS_WAIT;
                Commit();
                return true;
            }

            public bool PromotePendingInterruptStallForSourceChain()
            {
                if (!interruptLatchedThisInput || !interruptDetected || stalledInterrupt || stalledStop || stalledForceBreak)
                    return IsHardwareDmaPauseActive();

                uint commandCode = (code >> 24) & 0x7Fu;
                interruptLatchedThisInput = false;
                if (commandCode == 0x07u)
                    return IsHardwareDmaPauseActive();

                stalledInterrupt = true;
                dmaCompletionPending = true;
                dmaSourceChainPause = true;
                vps = (int)STAT_VPS_WAIT;
                Commit();
                return true;
            }

        }
    }
}
