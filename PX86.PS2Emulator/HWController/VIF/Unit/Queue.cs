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
            public void CheckQueue(uint eeCycles = uint.MaxValue)
            {
                // Nothing held, nothing queued, nothing to parse, nothing to retire:
                // CheckQueueCore would walk to the bottom and hand Commit a stat
                // identical to the one already published, and Commit is BuildStat plus
                // twenty field compares. This runs twice per SystemAdvance -- once per
                // unit, every main-loop iteration -- so the idle case is the case.
                //
                // Every condition below is one the core would test anyway; when they all
                // hold its only remaining effects are assignments of values the fields
                // already have. The VU's running state is the one input that can change
                // without VIF having done anything, because BuildStat folds it into
                // STAT's VEW bit, so it is compared rather than assumed. Register writes
                // publish themselves through their own Commit, so skipping here cannot
                // leave a stale register.
                if (!waitingExecCommandValid && !microLaunchJustStarted && !deferredWaitForVu &&
                    !deferredResumeScheduled && !vuFinishScheduled &&
                    !pendingInterruptStall && !dmaCompletionPending &&
                    queuedVuCount == 0 && deferredInputCount == 0 && deferredInputRead == 0 &&
                    pendingCommandWords == 0 && !pendingDirect &&
                    vps == (int)STAT_VPS_IDLE &&
                    vuExecuting == parent.IsVuMicroRunning(id))
                    return;

                // A held GIF dependency is passive here. GIF progresses from its
                // producer/consumer ownership paths and wakes VIF1 when admission
                // becomes available; VIF must not execute GIF work itself.

                // VIF never executes VU work. A synchronized command remains latched
                // until the main scheduler advances the VU to its architectural stop.
                // vuFinishScheduled is consumed by that scheduler owner, never here.
                bool outerProcessing = queueProcessing;
                queueProcessing = true;
                CheckQueueCore(completeDma: true);
                queueProcessing = outerProcessing;

                // A DMA transfer the GIF tried to start during that processing was refused;
                // resume it now, in order, against the settled state.
                if (!outerProcessing && dmaRefusedDuringQueue)
                {
                    dmaRefusedDuringQueue = false;
                    Dmac.ResumeVif(id);
                }
            }

            internal unsafe bool CheckQueueCore(bool completeDma, int maxWords = int.MaxValue)
            {
                // VIF and its paired VU are independent producers/consumers.  A
                // running VU does not stop ordinary VIF parsing: VIF may continue
                // state commands, DIRECT traffic, and UNPACKs into the alternate
                // VU data buffer.  It yields only when the next command has an
                // explicit VU-idle requirement (MSCAL/MSCALF/MSCNT, FLUSH*, MPG).
                vuExecuting = parent.IsVuMicroRunning(id);
                deferredResumeScheduled = false;

                // A launch published outside this parser pass (for example by
                // SynchronizeVuStartQueue after the previous program retired) still
                // needs one scheduler boundary before VIF consumes more stream data.
                if (microLaunchJustStarted)
                {
                    microLaunchJustStarted = false;
                    deferredWaitForVu = false;
                    vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                        ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                    Commit();
                    return false;
                }

                // A synchronized command remains the current command while the VU
                // is busy.  Retry that exact command once the Running gate opens;
                // all later input remains ordered behind it.
                if (waitingExecCommandValid)
                {
                    if (parent.IsVuMicroRunning(id))
                    {
                        deferredWaitForVu = true;
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        return false;
                    }

                    uint held = waitingExecCommand;
                    waitingExecCommandValid = false;
                    waitingExecCommand = 0;
                    deferredWaitForVu = false;
                    ProcessCommand(held, retryHeldCommand: true);

                    // The retried command can RE-latch itself (MSCALF's GIF-drain
                    // gate keeps it waiting even with the VU idle). Parsing must
                    // not continue past a still-waiting synchronized command — the
                    // next MSCAL* in the stream would collide with the latch.
                    if (waitingExecCommandValid)
                    {
                        microLaunchJustStarted = false;
                        // ProcessCommand already recorded the real wait cause.
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        return false;
                    }

                    // VU execution is owned by the main scheduler.  A successful
                    // MSCAL/MSCALF/MSCNT must yield once before VIF consumes any
                    // following UNPACK/data, otherwise this host call can overwrite
                    // VU memory before the launched microprogram retires anything.
                    if (microLaunchJustStarted)
                    {
                        microLaunchJustStarted = false;
                        deferredWaitForVu = false;
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        return false;
                    }
                }

                if (!vuExecuting && queuedVuCount != 0)
                {
                    ExecuteQueuedVu();
                    deferredWaitForVu = false;
                    vuExecuting = parent.IsVuMicroRunning(id);
                    if (microLaunchJustStarted)
                    {
                        microLaunchJustStarted = false;
                        vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                            ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                        Commit();
                        return false;
                    }
                }

                int processedWords = 0;
                while (deferredInputRead < deferredInputCount && processedWords < maxWords)
                {
                    // Retire the I-bit before dequeuing the next command. ProcessWord's
                    // out-of-band stall path appends its argument at the queue tail.
                    if (pendingInterruptStall && pendingCommandWords == 0 && !pendingDirect)
                        LatchPendingInterrupt(stallBeforeRetainedInput: true);

                    // Hardware pauses the VIF FIFO during a stall (i-bit interrupt,
                    // STP, force-break) — queued words are RETAINED, not consumed.
                    // Draining through ProcessWord's stall guard silently discarded
                    // the rest of the stream, so the post-ack resume continued
                    // mid-payload and parsed raw UNPACK/DIRECT data as VIFcodes
                    //. Stop here; FBRST STC
                    // schedules the resume that drains the retained words.
                    if (stalledStop || stalledForceBreak || stalledInterrupt)
                    {
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        return false;
                    }

                    if (ShouldPauseDirectForGif())
                        return false;

                    // An UNPACK payload run has no decisions in it, so hand the bulk of
                    // it to the emitted loop and come back for the word that ends it.
                    int bulkWords = DrainDirectBulk(maxWords - processedWords);
                    if (bulkWords == 0)
                    {
                        bulkWords = DrainUnpackPayloadNative(maxWords - processedWords);
                    }
                    if (bulkWords == 0)
                        bulkWords = DrainDirectWordsNative(maxWords - processedWords);
                    if (bulkWords == 0 && pendingMpg)
                        bulkWords = DrainRetainedMpgPayload(maxWords - processedWords);
                    if (bulkWords != 0)
                    {
                        processedWords += bulkWords;
                        continue;
                    }

                    // No command open: the native parser runs every command it owns straight
                    // from the retained words (each with its own slot) and stops at the
                    // first one it does not, or at a payload not yet fully retained.
                    if (parseCommandsX86 != null && !pendingDirect && pendingCommandWords == 0 &&
                        !pendingInterruptStall)
                    {
                        int available = deferredInputCount - deferredInputRead;
                        if (available > maxWords - processedWords)
                            available = maxWords - processedWords;
                        int parsed = parseCommandsX86(deferredInputWords + deferredInputRead, 0, available, 0,
                            deferredInputSlots + deferredInputRead);
                        if (PendingMpgCompletion[0] != 0)
                            CompletePendingMpg();
                        if (parsed != 0)
                        {
                            deferredInputRead += parsed;
                            processedWords += parsed;
                            // The parser ran a VU-synchronised command: latched, or a launch --
                            // what the ProcessWord path below does for either.
                            if (waitingExecCommandValid)
                            {
                                microLaunchJustStarted = false;
                                vps = (int)STAT_VPS_WAIT;
                                Commit();
                                return false;
                            }
                            if (microLaunchJustStarted)
                            {
                                microLaunchJustStarted = false;
                                deferredWaitForVu = false;
                                vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                                    ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                                Commit();
                                return false;
                            }
                            continue;
                        }
                    }

                    int deferredWordInQword = deferredInputSlots[deferredInputRead] & 3;
                    ProcessWord(deferredInputWords[deferredInputRead++], deferredWordInQword);
                    processedWords++;

                    if (waitingExecCommandValid)
                    {
                        microLaunchJustStarted = false;
                        // ProcessCommand already recorded the real wait cause.
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        return false;
                    }

                    // VIF does not execute the VU inline.  Stop this parser pass as
                    // soon as an idle VU is launched so the main scheduler gets one
                    // VU execution turn before any following stream words are used.
                    if (microLaunchJustStarted)
                    {
                        microLaunchJustStarted = false;
                        deferredWaitForVu = false;
                        vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                            ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                        Commit();
                        return false;
                    }
                }

                bool queueEmpty = deferredInputRead >= deferredInputCount;
                if (queueEmpty)
                {
                    deferredInputRead = 0;
                    deferredInputCount = 0;
                    deferredWaitForVu = false;
                }
                if (pendingInterruptStall && pendingCommandWords == 0 && !pendingDirect && !waitingExecCommandValid)
                    LatchPendingInterrupt(stallBeforeRetainedInput: false);
                vps = pendingCommandWords != 0 || pendingDirect
                    ? (int)STAT_VPS_WAIT
                    : (int)STAT_VPS_IDLE;
                Commit();

                if (dmaCompletionPending && completeDma && !waitingExecCommandValid &&
                    deferredInputRead >= deferredInputCount && !deferredWaitForVu && !gifWait)
                {
                    dmaCompletionPending = false;
                    if (dmaSourceChainPause)
                    {
                        dmaSourceChainPause = false;
                        // Still inside CheckQueue's processing, the walk this resumes would be
                        // refused at its first transfer (a false MFIFO-empty interrupt, a
                        // completion held one pass) and run again once processing ends; it is
                        // owed then instead, as every transfer refused here is.
                        if (queueProcessing)
                            dmaRefusedDuringQueue = true;
                        else
                        {
                            Dmac.ResumeVif(id);
                        }
                    }
                    else
                    {
                        Dmac.CompleteDMA(id);
                    }
                }

                return true;
            }

            private void EnsureDeferredCapacity(int additionalWords)
            {
                int live = deferredInputCount - deferredInputRead;
                int required = live + additionalWords;
                if (required <= DeferredInputCapacityWords)
                {
                    if (deferredInputRead != 0 && live != 0)
                    {
                        NativeHelpers.Move(
                            (nuint)deferredInputWords, (uint)(deferredInputRead << 2),
                            (nuint)deferredInputWords, 0u,
                            (uint)(live << 2));
                        NativeHelpers.Move(
                            (nuint)deferredInputSlots, (uint)deferredInputRead,
                            (nuint)deferredInputSlots, 0u,
                            (uint)live);
                    }
                    deferredInputRead = 0;
                    deferredInputCount = live;
                    return;
                }

                throw new InvalidOperationException($"VIF{id} deferred input exceeded fixed capacity: required={required} capacity={DeferredInputCapacityWords}");
            }

            private void AppendDeferredWord(uint word, int slot)
            {
                EnsureDeferredCapacity(1);
                deferredInputWords[deferredInputCount] = word;
                deferredInputSlots[deferredInputCount] = (byte)(slot & 3);
                deferredInputCount++;
            }

            internal void AppendDeferredPointer(uint* sourceWords, int sourceWordSlot, int count)
            {
                if (count <= 0)
                    return;

                EnsureDeferredCapacity(count);
                NativeHelpers.Copy(
                    (nuint)sourceWords, 0u,
                    (nuint)deferredInputWords, (uint)(deferredInputCount << 2),
                    checked((uint)(count << 2)));
                NativeHelpers.FillVifSlotPattern(
                    deferredInputSlots + deferredInputCount, (nuint)count, sourceWordSlot & 3);
                deferredInputCount += count;
            }

            private void AppendDeferredWords(uint[] words, int offset, int count)
            {
                if (count <= 0)
                    return;
                EnsureDeferredCapacity(count);
                fixed (uint* sourceWords = words)
                {
                    NativeHelpers.Copy(
                        (nuint)sourceWords, (uint)(offset << 2),
                        (nuint)deferredInputWords, (uint)(deferredInputCount << 2),
                        (uint)(count << 2));
                }
                NativeHelpers.FillVifSlotPattern(
                    deferredInputSlots + deferredInputCount, (nuint)count, offset);
                deferredInputCount += count;
            }

            private void AppendDeferredDma(uint addr, uint qwc)
            {
                if (qwc == 0)
                    return;
                int words = checked((int)qwc * 4);
                EnsureDeferredCapacity(words);

                uint remainingBytes = qwc << 4;
                while (remainingBytes != 0)
                {
                    bool scratch = IsSprDmaAddress(addr) || (addr >= 0x10000000u && addr < 0x10004000u);
                    uint byteOffset = scratch ? addr & DmaScratchMask : addr;
                    uint chunkBytes;
                    if (scratch || addr <= DmaMainMask)
                    {
                        uint backingSize = scratch ? DmaScratchMask + 1u : DmaMainMask + 1u;
                        chunkBytes = Math.Min(remainingBytes, backingSize - byteOffset);
                        NativeHelpers.Copy(
                            scratch ? NativeHelpers.EeScratchpadPtr : NativeHelpers.EeRamPtr, byteOffset,
                            (nuint)deferredInputWords, (uint)(deferredInputCount << 2), chunkBytes);
                    }
                    else if (addr < 0x10000000u)
                    {
                        chunkBytes = Math.Min(remainingBytes, 0x10000000u - addr);
                        System.Runtime.InteropServices.NativeMemory.Clear(
                            deferredInputWords + deferredInputCount, (nuint)(chunkBytes & ~3u));
                    }
                    else
                    {
                        throw new Dmac.DmaBusErrorException();
                    }

                    int chunkWords = (int)(chunkBytes >> 2);
                    int wordSlot = (int)((byteOffset >> 2) & 3u);
                    NativeHelpers.FillVifSlotPattern(
                        deferredInputSlots + deferredInputCount, (nuint)chunkWords, (int)wordSlot);

                    deferredInputCount += chunkWords;
                    remainingBytes -= chunkBytes;
                    addr = IncrementDmaAddress(addr, chunkBytes);
                }
            }

            private void ScheduleDeferredResume()
            {
                if (deferredResumeScheduled ||
                    (!waitingExecCommandValid && deferredInputRead >= deferredInputCount && !dmaCompletionPending))
                    return;

                if (deferredWaitForVu && parent.IsVuMicroBlockedForVif(id))
                {
                    return;
                }

                deferredResumeScheduled = true;
                if (Dmac.VIF_DEFERRED_RESUME_DELAY_TICKS == 0)
                {
                    ResumeDeferredInput();
                    return;
                }

                parent.hw.ScheduleEvent(Dmac.VIF_DEFERRED_RESUME_DELAY_TICKS, ResumeDeferredInput);
            }

            internal void ResumeDeferredInputFromNative() => ResumeDeferredInput();

            private void ResumeDeferredInput()
            {
                // Same rule as CheckQueue: no DMA transfer may nest inside this processing
                // (the FBRST stall-cancel resume drains DIRECT into the GIF, whose inline drain
                // resumes VIF1 DMA). Every exit below restores the outer state.
                bool outerProcessing = queueProcessing;
                queueProcessing = true;
                deferredResumeScheduled = false;
                if (waitingExecCommandValid)
                {
                    if (parent.IsVuMicroRunning(id))
                    {
                        deferredWaitForVu = true;
                        Commit();
                        goto resumeExit;
                    }

                    uint command = waitingExecCommand;
                    waitingExecCommandValid = false;
                    waitingExecCommand = 0;
                    ProcessCommand(command, retryHeldCommand: true);
                    if (waitingExecCommandValid)
                    {
                        microLaunchJustStarted = false;
                        // ProcessCommand already recorded the real wait cause.
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        goto resumeExit;
                    }
                    if (microLaunchJustStarted)
                    {
                        microLaunchJustStarted = false;
                        deferredWaitForVu = false;
                        vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                            ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                        Commit();
                        goto resumeExit;
                    }
                }

                int processedWords = 0;
                while (deferredInputRead < deferredInputCount)
                {
                    if (pendingInterruptStall && pendingCommandWords == 0 && !pendingDirect)
                        LatchPendingInterrupt(stallBeforeRetainedInput: true);

                    // Hardware pauses the VIF FIFO during a stall (i-bit interrupt,
                    // STP, force-break) — queued words are RETAINED, not consumed.
                    // Draining through ProcessWord's stall guard silently discarded
                    // the rest of the stream, so the post-ack resume continued
                    // mid-payload and parsed raw UNPACK/DIRECT data as VIFcodes
                    //. Stop here; FBRST STC
                    // schedules the resume that drains the retained words.
                    if (stalledStop || stalledForceBreak || stalledInterrupt)
                    {
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        goto resumeExit;
                    }

                    if (ShouldPauseDirectForGif())
                        goto resumeExit;

                    int bulkWords = DrainDirectBulk(int.MaxValue);
                    if (bulkWords == 0)
                        bulkWords = DrainUnpackPayloadNative(int.MaxValue);
                    if (bulkWords == 0)
                        bulkWords = DrainDirectWordsNative(int.MaxValue);
                    if (bulkWords == 0 && pendingMpg)
                        bulkWords = DrainRetainedMpgPayload(int.MaxValue);
                    if (bulkWords != 0)
                    {
                        processedWords += bulkWords;
                        continue;
                    }

                    // No command open: the native parser runs every command it owns straight
                    // from the retained words (each with its own slot) and stops at the
                    // first one it does not, or at a payload not yet fully retained.
                    if (parseCommandsX86 != null && !pendingDirect && pendingCommandWords == 0 &&
                        !pendingInterruptStall)
                    {
                        int available = deferredInputCount - deferredInputRead;
                        int parsed = parseCommandsX86(deferredInputWords + deferredInputRead, 0, available, 0,
                            deferredInputSlots + deferredInputRead);
                        if (PendingMpgCompletion[0] != 0)
                            CompletePendingMpg();
                        if (parsed != 0)
                        {
                            deferredInputRead += parsed;
                            processedWords += parsed;
                            // The parser ran a VU-synchronised command: latched, or a launch --
                            // what the ProcessWord path below does for either.
                            if (waitingExecCommandValid)
                            {
                                microLaunchJustStarted = false;
                                vps = (int)STAT_VPS_WAIT;
                                Commit();
                                goto resumeExit;
                            }
                            if (microLaunchJustStarted)
                            {
                                microLaunchJustStarted = false;
                                deferredWaitForVu = false;
                                vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                                    ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                                Commit();
                                goto resumeExit;
                            }
                            continue;
                        }
                    }

                    int deferredWordInQword = deferredInputSlots[deferredInputRead] & 3;
                    ProcessWord(deferredInputWords[deferredInputRead++], deferredWordInQword);
                    processedWords++;

                    if (waitingExecCommandValid)
                    {
                        microLaunchJustStarted = false;
                        // ProcessCommand already recorded the real wait cause.
                        vps = (int)STAT_VPS_WAIT;
                        Commit();
                        goto resumeExit;
                    }
                    if (microLaunchJustStarted)
                    {
                        microLaunchJustStarted = false;
                        deferredWaitForVu = false;
                        vps = pendingCommandWords != 0 || pendingDirect || deferredInputRead < deferredInputCount
                            ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                        Commit();
                        goto resumeExit;
                    }
                }

                deferredInputRead = 0;
                deferredInputCount = 0;
                deferredWaitForVu = false;
                if (pendingInterruptStall && pendingCommandWords == 0 && !pendingDirect && !waitingExecCommandValid)
                    LatchPendingInterrupt(stallBeforeRetainedInput: false);
                vps = pendingCommandWords != 0 || pendingDirect ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                Commit();

                // Processing is done: lift the guard before this unit resumes its own DMA.
                queueProcessing = outerProcessing;

                if (dmaCompletionPending && !waitingExecCommandValid &&
                    deferredInputRead >= deferredInputCount && !deferredWaitForVu && !gifWait)
                {
                    dmaCompletionPending = false;
                    if (dmaSourceChainPause)
                    {
                        dmaSourceChainPause = false;
                        Dmac.ResumeVif(id);
                    }
                    else
                    {
                        Dmac.CompleteDMA(id);
                    }
                }
                goto resumeRefused;

            resumeExit:
                queueProcessing = outerProcessing;
            resumeRefused:
                // A DMA transfer refused while this ran resumes now, in order.
                if (!outerProcessing && dmaRefusedDuringQueue)
                {
                    dmaRefusedDuringQueue = false;
                    Dmac.ResumeVif(id);
                }
            }

        }
    }
}
