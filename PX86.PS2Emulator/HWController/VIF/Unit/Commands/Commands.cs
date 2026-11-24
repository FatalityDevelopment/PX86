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
            internal void ProcessWord(uint word, int wordInQword)
            {
                int slot = wordInQword & 3;
                activeWordInQword = slot;

                if (stalledStop || stalledForceBreak || stalledInterrupt)
                {
                    // Hardware retains FIFO contents across a stall — dropping the
                    // word permanently misaligns the stream. The deferred drain
                    // loops stop before dequeuing while stalled, so this only fires
                    // for out-of-band writers (FIFO register writes); queue the
                    // word behind any retained input so order is preserved.
                    EnsureDeferredCapacity(1);
                    deferredInputWords[deferredInputCount++] = word;
                    deferredInputSlots[deferredInputCount - 1] = (byte)(wordInQword & 3);
                    return;
                }

                if (waitingExecCommandValid)
                {
                    // A synchronized command (MSCAL*/FLUSH*/MPG) is latched waiting;
                    // all later input is ordered behind it. Only out-of-band FIFO
                    // writers reach here (the drain loops stop at the latch), so
                    // appending preserves stream order.
                    EnsureDeferredCapacity(1);
                    deferredInputWords[deferredInputCount++] = word;
                    deferredInputSlots[deferredInputCount - 1] = (byte)(wordInQword & 3);
                    return;
                }

                if (pendingInterruptStall && pendingCommandWords == 0 && !pendingDirect)
                {
                    LatchPendingInterrupt(stallBeforeRetainedInput: true);
                    EnsureDeferredCapacity(1);
                    deferredInputWords[deferredInputCount++] = word;
                    deferredInputSlots[deferredInputCount - 1] = (byte)(wordInQword & 3);
                    return;
                }

                streamWordOffset = (slot + 1) & 3;

                if (pendingDirect)
                {
                    // DIRECT/DIRECTHL sends raw qwords to GIF PATH2.  ProcessWord handles one word,
                    // so collect through the partial buffer path by using directWord staging.
                    ProcessDirectWord(word);
                    return;
                }

                if (pendingCommandWords > 0)
                {
                    ProcessPayloadWord(word);
                    return;
                }
                ProcessCommand(word);
            }

            private uint* directWords => runState->DirectWords;
            private int directWordCount { get => runState->DirectWordCount; set => runState->DirectWordCount = value; }

            internal void LatchPendingInterrupt(bool stallBeforeRetainedInput)
            {
                if (!pendingInterruptStall)
                    return;

                pendingInterruptStall = false;
                interruptDetected = true;
                interruptLatchedThisInput = true;

                // MARK is the one VIF command whose I-bit raises the VIF interrupt
                // without stalling the following command. Do not assert VIS or park
                // the owning DMA/source chain for MARK; the stream continues.
                uint commandCode = (code >> 24) & 0x7Fu;
                if (commandCode == 0x07u)
                {
                    parent.SetVifInterrupt(id);
                    return;
                }

                stalledInterrupt = true;
                dmaCompletionPending = true;
                dmaSourceChainPause = true;
                vps = (int)STAT_VPS_WAIT;

                parent.SetVifInterrupt(id);
            }

            internal unsafe void ProcessCommand(uint command, bool retryHeldCommand = false)
            {
                uint incomingCommandCode = (command >> 24) & 0x7Fu;

                bool waitsForVu = incomingCommandCode == 0x10u || // FLUSHE
                                  incomingCommandCode == 0x11u || // FLUSH
                                  incomingCommandCode == 0x13u || // FLUSHA
                                  incomingCommandCode == 0x14u || // MSCAL
                                  incomingCommandCode == 0x15u || // MSCALF
                                  incomingCommandCode == 0x17u || // MSCNT
                                  incomingCommandCode == 0x4Au;   // MPG
                if (waitsForVu)
                    ExecuteQueuedVu();

                // GIF synchronization is command-specific.
                // FLUSH waits for PATH1/2 and also honors the current APATH owner.
                // FLUSHA waits for all three paths and any current APATH owner.
                // MSCALF uses checkPaths(1,1,0)-style execution state only; APATH
                // by itself is not a reason to stall MSCALF.
                bool gifSyncWait = false;
                if (id == 1 && parent.hw.gif != null)
                {
                    gifSyncWait = incomingCommandCode switch
                    {
                        0x11u => parent.hw.gif.IsPath1Or2Busy,
                        0x13u => parent.hw.gif.IsAnyPathBusy,
                        0x15u => parent.hw.gif.IsPath1Or2BusySynchronous,
                        _ => false
                    };
                }

                // FLUSH/FLUSHE/FLUSHA execute queued micro work first; if that launch
                // makes the VU busy, this command must wait even on a held retry.
                // VU1 on its own thread drops VPU_STAT's busy bit the moment its E bit
                // retires, but the stop reaches VIF only when the EE publishes it. Until
                // then the queued start above cannot launch (IsVuMicroRunning), so the
                // command must wait on that same view -- otherwise VIF parses on past an
                // MSCAL whose program has not started yet and overwrites its input.
                bool vuBlocked = id == 0
                    ? linkedVu0 != null && ((linkedVu0.VpuStat & 0x01u) != 0)
                    : linkedVu1 != null && (((linkedVu1.VpuStat & 0x0100u) != 0) || parent.IsVuMicroRunning(1));
                bool vuRunningWait = waitsForVu && vuBlocked;
                if (vuRunningWait || gifSyncWait)
                {
                    // A VU-synchronized command waits for the currently running
                    // microprogram to stop on its own. Never request an interpreter
                    // finish or force-stop a CDI/SmartVU program from VIF1.
                    // The normal EE/VU scheduler keeps advancing the selected backend.

                    if (waitingExecCommandValid)
                        throw new InvalidOperationException($"VIF{id} already has a VU-synchronized command waiting");

                    waitingExecCommand = command;
                    waitingExecCommandValid = true;
                    code = command;
                    num = (command >> 16) & 0xFFu;
                    vps = (int)STAT_VPS_WAIT;
                    deferredWaitForVu = vuRunningWait;
                    gifWait = gifSyncWait;
                    Commit();
                    return;
                }
                gifWait = false;
                directGifWait = false;

                pendingCommand = command;
                pendingImmediate = command & 0xFFFFu;
                pendingNum = (command >> 16) & 0xFFu;
                pendingCommandCode = incomingCommandCode;
                bool interruptBit = (command & 0x80000000u) != 0;
                bool invalidCommand = false;

                code = command;
                num = pendingNum;
                vps = (int)STAT_VPS_DECODE;
                switch (pendingCommandCode)
                {
                    case 0x00: // NOP
                        ExecuteQueuedVu();
                        break;

                    case 0x01: // STCYCL
                        cycle = pendingImmediate & 0xFFFFu;
                        break;

                    case 0x02: // OFFSET, VIF1
                        if (id == 1)
                        {
                            // OFFSET initializes VIF1 double buffering exactly as hardware:
                            // OFST = immediate, DBF = 0, TOPS = BASE.
                            ofst = pendingImmediate & 0x3FFu;
                            doubleBufferFlag = false;
                            tops = baseReg & 0x3FFu;
                        }
                        break;

                    case 0x03: // BASE, VIF1
                        if (id == 1)
                            baseReg = pendingImmediate & 0x3FFu;
                        break;

                    case 0x04: // ITOP (writes ITOPS; copied to ITOP by MSCAL/MSCALF/MSCNT)
                        itops = pendingImmediate & 0x3FFu;
                        break;

                    case 0x05: // STMOD
                        mode = pendingImmediate & 0x3u;
                        break;

                    case 0x06: // MSKPATH3, VIF1
                        if (id == 1)
                            parent.SetPath3Masked((pendingImmediate & 0x8000u) != 0);
                        break;

                    case 0x07: // MARK
                        mark = pendingImmediate & 0xFFFFu;
                        markDetected = true;
                        break;

                    case 0x10: // FLUSHE
                        ExecuteQueuedVu();
                        break;

                    case 0x11: // FLUSH, VIF1
                    case 0x13: // FLUSHA, VIF1
                        if (id == 1)
                        {
                            ExecuteQueuedVu();
                        }
                        break;

                    case 0x14: // MSCAL
                        {
                            uint byteAddress = pendingImmediate << 3;
                            ExecuteQueuedVu();
                            PrepareMicroStart(out ushort launchTop, out ushort launchItop);
                            vuExecuting = true;
                            EnqueueVuStart(false, byteAddress, launchTop, launchItop);

                            break;
                        }

                    case 0x15: // MSCALF
                        {
                            uint byteAddress = pendingImmediate << 3;
                            ExecuteQueuedVu();
                            PrepareMicroStart(out ushort launchTop, out ushort launchItop);
                            vuExecuting = true;
                            EnqueueVuStart(false, byteAddress, launchTop, launchItop);
                            ExecuteQueuedVu();

                            break;
                        }

                    case 0x17: // MSCNT
                        {
                            // MSCNT resumes the current microprogram PC after normal
                            // VIF TOP/ITOP launch bookkeeping.
                            ExecuteQueuedVu();
                            vuExecuting = true;
                            PrepareMicroStart(out ushort launchTop, out ushort launchItop);
                            EnqueueVuStart(true, 0u, launchTop, launchItop);

                            break;
                        }

                    case 0x20: // STMASK
                        pendingCommandWords = 1;
                        vps = (int)STAT_VPS_WAIT;
                        break;

                    case 0x30: // STROW
                        pendingCommandWords = 4;
                        pendingCommandCode = 0x30;
                        vps = (int)STAT_VPS_WAIT;
                        break;

                    case 0x31: // STCOL
                        pendingCommandWords = 4;
                        pendingCommandCode = 0x31;
                        vps = (int)STAT_VPS_WAIT;
                        break;

                    case 0x4A: // MPG
                        {
                            ExecuteQueuedVu();
                            uint count = pendingNum == 0 ? 256u : pendingNum;
                            pendingMpg = true;
                            mpgWordIndex = (pendingImmediate << 1) & codeWordMask;
                            mpgWordsRemaining = count << 1;
                            pendingCommandWords = (int)mpgWordsRemaining;
                            vps = pendingCommandWords == 0 ? (int)STAT_VPS_IDLE : (int)STAT_VPS_WAIT;
                            break;
                        }

                    case 0x50: // DIRECT, VIF1
                    case 0x51: // DIRECTHL, VIF1
                        ExecuteQueuedVu();
                        if (id == 1)
                        {
                            pendingDirectQwc = pendingImmediate == 0 ? 65536u : pendingImmediate;
                            pendingDirectHl = pendingCommandCode == 0x51;
                            directCommandCount++;
                            pendingDirect = pendingDirectQwc != 0;
                            directWordCount = 0;
                            vps = pendingDirect ? (int)STAT_VPS_TRANSFER : (int)STAT_VPS_IDLE;
                            num = pendingDirectQwc > 0xFFu ? 0xFFu : pendingDirectQwc;
                        }
                        break;

                    default:
                        if (IsValidUnpackCommand(pendingCommandCode))
                        {
                            uint vectorCount = pendingNum == 0 ? 256u : pendingNum;
                            uint sourceVectorCount = EstimateUnpackSourceVectors(vectorCount, cycle);
                            int words = EstimateUnpackWords(pendingCommandCode, sourceVectorCount);
                            pendingUnpack = true;
                            unpackVectorCount = vectorCount;
                            unpackSourceVectorCount = sourceVectorCount;
                            unpackZeroExtend = (pendingImmediate & 0x4000u) != 0;

                            uint addr = pendingImmediate & 0x03FFu;
                            if (id == 1 && (pendingImmediate & 0x8000u) != 0)
                                addr += tops;
                            addr &= dataQwordMask;

                            // VIF UNPACK immediate address is in quadwords. VU data memory is indexed in 32-bit words.
                            unpackWordIndex = (addr << 2) & dataWordMask;
                            unpackWordsRemaining = (uint)words;
                            unpackPayloadBytes = words * 4;
                            unpackPayloadOffset = 0;
                            // V3-16/V3-8 W behavior depends on where the payload begins
                            // inside the source qword, not on retained-queue depth.
                            unpackStartAligned = (activeWordInQword & 3) + 1;
                            // Reuse the fixed payload buffer; all reads are bounded by the
                            // current command's payload length.
                            if (unpackPayloadBytes > UnpackPayloadCapacityBytes)
                                throw new InvalidOperationException($"VIF{id} UNPACK payload exceeded fixed capacity: required={unpackPayloadBytes} capacity={UnpackPayloadCapacityBytes}");
                            pendingCommandWords = words;
                            vps = words == 0 ? (int)STAT_VPS_IDLE : (int)STAT_VPS_WAIT;
                            if (words == 0)
                            {
                                DecodeAndWriteUnpack();
                                pendingUnpack = false;
                                unpackWordsRemaining = 0;
                            }
                        }
                        else
                        {
                            invalidCommand = true;
                            // VIF_ERR bit layout (tVIF_ERR): MII=0x1, ME0=0x2, ME1=0x4.
                            // ER1 (unknown-vifcode stall) is masked by ME1 (0x4), not ME0.
                            if ((err & 0x4u) == 0)
                            {
                                statErr1 = true;
                                stalledForceBreak = true;
                            }
                        }
                        break;
                }
                if (interruptBit && !invalidCommand && (err & 0x1u) == 0)
                {
                    pendingInterruptStall = true;
                }

                if (pendingInterruptStall && pendingCommandWords == 0 && !pendingDirect && !waitingExecCommandValid)
                    LatchPendingInterrupt(stallBeforeRetainedInput: deferredInputRead < deferredInputCount);

                if (pendingCommandWords == 0 && !pendingDirect && !waitingExecCommandValid)
                {
                    bool retainedInput = deferredInputRead < deferredInputCount;
                    bool stalledWithRetainedInput = (stalledStop || stalledForceBreak || stalledInterrupt) && retainedInput;
                    vps = stalledWithRetainedInput ? (int)STAT_VPS_WAIT : (int)STAT_VPS_IDLE;
                }
            }

            // An open MPG's payload up to, not including, its last word: the code words
            // written in order through the same per-word writer, and the VIF's own
            // bookkeeping (index, counts, NUM) advanced once for the run instead of once per
            // word. Nothing between two payload words of a run does anything else -- the
            // stall, interrupt and DIRECT guards all hold still inside one. The last word
            // stays with ProcessWord, which runs the upload's completion.
            private int DrainMpgPayload(uint* words, int available)
            {
                if (!pendingMpg || pendingDirect || waitingExecCommandValid || pendingCommandCode != 0x4Au ||
                    mpgWordsRemaining <= 1u || pendingCommandWords != (int)mpgWordsRemaining)
                    return 0;
                int take = (int)mpgWordsRemaining - 1;
                if (take > available)
                    take = available;
                if (take <= 0)
                    return 0;
                uint index = mpgWordIndex;
                uint wrap = codeWordMask;
                for (int i = 0; i < take; i++)
                {
                    parent.WriteVuCodeWord(id, index, words[i]);
                    index = (index + 1u) & wrap;
                }
                mpgWordIndex = index;
                mpgWordsRemaining -= (uint)take;
                pendingCommandWords -= take;
                payloadIndex += take;
                UpdatePayloadNum();
                return take;
            }

            // DrainMpgPayload over the retained FIFO words.
            private int DrainRetainedMpgPayload(int maxWords)
            {
                int available = deferredInputCount - deferredInputRead;
                if (available > maxWords)
                    available = maxWords;
                int took = DrainMpgPayload(deferredInputWords + deferredInputRead, available);
                if (took == 0)
                    return 0;
                deferredInputRead += took;
                int slot = deferredInputSlots[deferredInputRead - 1] & 3;
                activeWordInQword = slot;
                streamWordOffset = (slot + 1) & 3;
                return took;
            }

            private void ProcessPayloadWord(uint word)
            {
                switch (pendingCommandCode)
                {
                    case 0x20:
                        mask = word;
                        break;

                    case 0x30:
                        if (payloadIndex < 4) row[payloadIndex] = word;
                        break;

                    case 0x31:
                        if (payloadIndex < 4) col[payloadIndex] = word;
                        break;

                    case 0x4A:
                        if (pendingMpg && mpgWordsRemaining != 0)
                        {
                            uint writeIndex = mpgWordIndex;
                            parent.WriteVuCodeWord(id, writeIndex, word);

                            // Hardware wraps the MPG write address at this unit's code size.
                            mpgWordIndex = (mpgWordIndex + 1u) & codeWordMask;
                            mpgWordsRemaining--;
                        }
                        break;

                    default:
                        if (pendingUnpack && unpackWordsRemaining != 0)
                        {
                            // Bounds-check against the command's own declared payload size, not
                            // the backing array's capacity -- the array can now be larger than
                            // unpackPayloadBytes (reused from an earlier, bigger command), and
                            // this must keep rejecting excess words exactly as it did when the
                            // buffer was always allocated at exactly unpackPayloadBytes.
                            if (unpackPayloadOffset + 4 <= unpackPayloadBytes)
                            {
                                *(uint*)(unpackPayload + unpackPayloadOffset) = word;
                                unpackPayloadOffset += 4;
                            }

                            unpackWordsRemaining--;
                        }
                        break;
                }

                payloadIndex++;
                pendingCommandWords--;
                UpdatePayloadNum();

                if (pendingCommandWords <= 0)
                {
                    if (pendingMpg)
                    {
                        uint[]? microcode = id == 1 ? linkedVu1?.CodeMem : linkedVu0?.CodeMem;
                        CompleteEeMicroUpload();
                        if (microcode != null)
                            MicroProgramCache.CompleteUpload(microcode,
                                (pendingImmediate << 1) & codeWordMask,
                                (pendingNum == 0 ? 256u : pendingNum) << 1);
                    }

                    if (pendingUnpack)
                    {
                        DecodeAndWriteUnpack();
                    }
                    pendingCommandWords = 0;
                    payloadIndex = 0;
                    pendingMpg = false;
                    mpgWordsRemaining = 0;
                    pendingUnpack = false;
                    unpackWordsRemaining = 0;
                    vps = (int)STAT_VPS_IDLE;
                }
            }

            
            private void UpdatePayloadNum()
            {
                if (pendingCommandWords <= 0)
                {
                    num = 0u;
                    return;
                }

                if (pendingMpg)
                {
                    // MPG NUM counts 64-bit microinstructions, not 32-bit payload words.
                    // Keep a half-received instruction outstanding until its second word arrives.
                    num = (mpgWordsRemaining + 1u) >> 1;
                    return;
                }

                if (!pendingUnpack)
                {
                    num = (uint)pendingCommandWords;
                    return;
                }

                uint low = pendingCommandCode & 0x0Fu;
                uint bytesPerSourceVector = low switch
                {
                    0x0u => 4u,  0x1u => 2u,  0x2u => 1u,
                    0x4u => 8u,  0x5u => 4u,  0x6u => 2u,
                    0x8u => 12u, 0x9u => 6u,  0xAu => 3u,
                    0xCu => 16u, 0xDu => 8u,  0xEu => 4u, 0xFu => 2u,
                    _ => 0u
                };

                if (bytesPerSourceVector == 0u)
                {
                    num = unpackVectorCount;
                    return;
                }

                uint sourceVectors = (uint)unpackPayloadOffset / bytesPerSourceVector;
                if (sourceVectors > unpackSourceVectorCount)
                    sourceVectors = unpackSourceVectorCount;

                uint cl = cycle & 0xFFu;
                uint wl = (cycle >> 8) & 0xFFu;
                if (wl == 0u) wl = 256u;

                uint transferredVectors;
                if (cl < wl)
                {
                    if (cl == 0u)
                        transferredVectors = 0u;
                    else
                        transferredVectors = (sourceVectors / cl) * wl + (sourceVectors % cl);
                }
                else
                {
                    transferredVectors = sourceVectors;
                }

                if (transferredVectors > unpackVectorCount)
                    transferredVectors = unpackVectorCount;

                num = unpackVectorCount - transferredVectors;
            }

        }
    }
}
