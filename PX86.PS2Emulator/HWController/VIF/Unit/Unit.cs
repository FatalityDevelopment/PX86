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
            private const int MaxDeferredWordsPerResume = 0x1000;
            // Fixed retained-input buffer. Large DMA transfers fall back to
            // incremental qword delivery rather than allowing unbounded backlog.
            // 4096 words = 1024 qwords, which is exactly TICK_BANDWIDTH_BYTES (16384)
            // -- the most the EE DMAC can hand VIF in a single tick. At the old 256 words
            // (64 qwords) every real geometry transfer overflowed the retained buffer and
            // took the incremental delivery path in DmaTransfer, so one DMAC tick's worth
            // of vertex data was delivered in sixteen-plus separate passes, each with its
            // own capacity check, compaction move and full drain ending in Commit.
            //
            // This only changes how much is BUFFERED, not how much is PARSED: CheckQueueCore
            // still stops at MSCAL/microLaunchJustStarted exactly as before, so VU and GIF
            // interleaving is untouched. The savestate is length-prefixed and validates
            // deferredLive <= capacity, so raising it only loosens that check and old .sav
            // files keep loading.
            private const int DeferredInputCapacityWords = 4096;
            private const int UnpackPayloadCapacityBytes = 0x10000;
            // NUM is eight bits, so an UNPACK produces at most 256 output vectors.
            private const int UnpackWidenCapacityVectors = 256;
            private const int VuStartQueueCapacity = 64;

            // ==========================================================================
            //  The unit owns exactly one piece of storage: the blittable state block.
            //  Allocated for the process, never moved, so emitted x86 holds its address
            //  as an immediate and reaches any member with one displacement.
            //
            //  Everything below is that storage, not a copy of it. There is one copy of
            //  each value, so the managed parser, the emitted register path and the
            //  savestate cannot disagree about it.
            //
            //  Only three members stay managed, and none of them is state an emitted
            //  path needs: the owning Vif, the microprogram cache (an object graph the
            //  recompiler owns), and two diagnostic label arrays.
            // ==========================================================================
            internal readonly VifRuntimeState* runState;

            // The register file as native code, built once by VIFx86 and shared with the
            // EE's hardware router: one implementation, reached either from managed code
            // here or straight from an emitted EE block. A routine returns non-zero for
            // the few accesses it deliberately leaves to the managed switch below it.
            private delegate* unmanaged[SuppressGCTransition]<uint, uint*, int> readRegX86;
            private delegate* unmanaged[SuppressGCTransition]<uint, uint, int> writeRegX86;
            private delegate* unmanaged[SuppressGCTransition]<int> commitX86;
            private delegate* unmanaged[SuppressGCTransition]<int, int> drainUnpackPayloadX86;
            private delegate* unmanaged[SuppressGCTransition]<int, int> drainDirectWordsX86;
            // The native command parser (VIFx86Parser): source, start slot, total words,
            // word index -> the word index it stopped at.
            private delegate* unmanaged[SuppressGCTransition]<uint*, int, int, int, byte*, int> parseCommandsX86;

            // The same parser entered with an UNPACK already open (VIFx86Parser ParseOpenUnpack):
            // its whole payload starts at the word index given.
            private delegate* unmanaged[SuppressGCTransition]<uint*, int, int, int, byte*, int> parseOpenUnpackX86;

            internal void PublishNativeParser(delegate* unmanaged[SuppressGCTransition]<uint*, int, int, int, byte*, int> parser,
                delegate* unmanaged[SuppressGCTransition]<uint*, int, int, int, byte*, int> openUnpack)
            {
                parseCommandsX86 = parser;
                parseOpenUnpackX86 = openUnpack;
            }

            internal void PublishNativeRegisterRoutines(
                delegate* unmanaged[SuppressGCTransition]<uint, uint*, int> read,
                delegate* unmanaged[SuppressGCTransition]<uint, uint, int> write,
                delegate* unmanaged[SuppressGCTransition]<int> commit,
                delegate* unmanaged[SuppressGCTransition]<int, int> drainUnpackPayload,
                delegate* unmanaged[SuppressGCTransition]<int, int> drainDirectWords)
            {
                readRegX86 = read;
                writeRegX86 = write;
                commitX86 = commit;
                drainUnpackPayloadX86 = drainUnpackPayload;
                drainDirectWordsX86 = drainDirectWords;
            }

            // Consumes as much of an in-flight UNPACK payload as the emitted loop safely
            // can, stopping one word short of the command's end so the managed path still
            // runs the completion. Returns how many words it took, 0 if it could not run.
            private int DrainUnpackPayloadNative(int maxWords)
            {
                if (maxWords <= 0)
                    return 0;

                // DECODE IN PLACE. Every vertex byte used to be copied three times on its way
                // to the VU: EE RAM -> retained input -> staging payload -> VU data memory.
                // For V4-32, the format most geometry actually uses, the middle two are both
                // straight memcpy with no transformation whatsoever.
                //
                // When the whole payload is already sitting contiguously in the retained
                // input -- which it now normally is, since the buffer holds a full DMA tick --
                // the decoder can read it where it lies. That deletes an entire pass over the
                // vertex stream AND the drain that performed it, for every format, not just
                // the ones with a fast path.
                //
                // Conditions are deliberately strict: nothing staged yet (offset 0), the whole
                // remaining command IS this payload, and it fits the size the command declared,
                // which is the bound the decoder itself checks against.
                if (pendingUnpack && !pendingDirect && unpackPayloadOffset == 0 &&
                    unpackWordsRemaining != 0 &&
                    pendingCommandWords == (int)unpackWordsRemaining &&
                    (long)unpackWordsRemaining * 4L <= unpackPayloadBytes &&
                    (int)unpackWordsRemaining <= maxWords &&
                    deferredInputCount - deferredInputRead >= (int)unpackWordsRemaining)
                {
                    int directWords = (int)unpackWordsRemaining;
                    unpackDecodeSource = (byte*)(deferredInputWords + deferredInputRead);
                    unpackPayloadOffset = directWords * 4;

                    // The words are consumed before the decode, exactly as they are on the
                    // per-word path where the last one is dequeued and then completes the
                    // command, so anything the decoder reads about stream position agrees.
                    deferredInputRead += directWords;
                    activeWordInQword = deferredInputSlots[deferredInputRead - 1] & 3;
                    streamWordOffset = (activeWordInQword + 1) & 3;

                    pendingCommandWords = 0;
                    unpackWordsRemaining = 0;
                    num = 0u;

                    DecodeAndWriteUnpack();

                    // The completion ProcessPayloadWord would have run, inlined here because
                    // this path never reaches it.
                    unpackDecodeSource = null;
                    // unpackPayloadOffset is deliberately LEFT at the payload size: that is
                    // where the per-word completion leaves it, and the next UNPACK command
                    // zeroes it at its own start (ProcessCommand), which is also what makes
                    // the offset == 0 test above a reliable 'nothing staged yet'.
                    payloadIndex = 0;
                    pendingMpg = false;
                    mpgWordsRemaining = 0;
                    pendingUnpack = false;
                    vps = (int)STAT_VPS_IDLE;
                    return directWords;
                }

                if (drainUnpackPayloadX86 == null)
                    return 0;
                if (!pendingUnpack || pendingDirect || pendingCommandWords <= 1)
                    return 0;
                if (unpackWordsRemaining == 0 || deferredInputRead >= deferredInputCount)
                    return 0;

                int consumed = drainUnpackPayloadX86(maxWords);
                if (consumed != 0)
                    UpdatePayloadNum();
                return consumed;
            }

            // VIF1 DIRECT/DIRECTHL on a qword boundary. Transfer only the amount GIF
            // currently admits, then let GIF parse/drain that chunk immediately. This
            // preserves DIRECT's real mid-command backpressure instead of buffering the
            // entire VIFcode and publishing it only at command completion.
            private int DrainDirectBulk(int maxWords)
            {
                if (id != 1 || !pendingDirect || directWordCount != 0 || parent.hw.gif == null)
                    return 0;

                int available = deferredInputCount - deferredInputRead;
                if (available > maxWords)
                    available = maxWords;
                int qwords = available >> 2;
                if ((uint)qwords > pendingDirectQwc)
                    qwords = (int)pendingDirectQwc;

                int gifCreditQwc = parent.hw.gif.GetPath2AdmissionQwc(pendingDirectHl);
                if (qwords > gifCreditQwc)
                    qwords = gifCreditQwc;
                if (qwords <= 0)
                    return 0;

                int acceptedQwords = parent.hw.gif.WritePath2Qwords(deferredInputWords + deferredInputRead, qwords, pendingDirectHl);
                if (acceptedQwords <= 0)
                    return 0;
                int words = acceptedQwords << 2;

                // Where the stream stands after the last word, as ProcessWord leaves it.
                int lastSlot = deferredInputSlots[deferredInputRead + words - 1] & 3;
                activeWordInQword = lastSlot;
                streamWordOffset = (lastSlot + 1) & 3;
                deferredInputRead += words;

                directQwordCount += (ulong)acceptedQwords;
                pendingDirectQwc -= (uint)acceptedQwords;
                num = pendingDirectQwc > 0xFFu ? 0xFFu : pendingDirectQwc;

                if (pendingDirectQwc == 0)
                {
                    pendingDirect = false;
                    pendingDirectHl = false;
                    parent.FinishPath2ToGif();
                }

                return words;
            }

            // Fills the DIRECT staging qword natively, stopping before the word that
            // completes it so the managed path still owns the PATH2 hand-off.
            private int DrainDirectWordsNative(int maxWords)
            {
                if (drainDirectWordsX86 == null || maxWords <= 0)
                    return 0;
                if (!pendingDirect || directWordCount >= 3)
                    return 0;
                if (deferredInputRead >= deferredInputCount)
                    return 0;

                return drainDirectWordsX86(maxWords);
            }

            private readonly Vif parent;
            private readonly VifMicroProgramCache microProgramCache;

            // ---- per-unit geometry, written once at construction ----
            private int id => runState->Id;
            private uint baseOffset => runState->BaseOffset;
            private uint fifoOffset => runState->FifoOffset;
            private int maxFqc => runState->MaxFqc;
            private uint dataQwordMask => runState->DataQwordMask;   // qword address wrap
            private uint dataWordMask => runState->DataWordMask;     // 32-bit word index wrap
            private uint dataQwordCount => runState->DataQwordCount; // total qwords
            private uint dataWordCount => runState->DataWordCount;   // total 32-bit words
            private uint codeWordMask => runState->CodeWordMask;     // code memory word wrap

            // ---- the register file ----
            private uint* row => runState->Row;
            private uint* col => runState->Col;

            private uint stat { get => runState->Stat; set => runState->Stat = value; }
            private uint err { get => runState->Err; set => runState->Err = value; }
            private bool statErr0 { get => runState->StatErr0 != 0; set => runState->StatErr0 = value ? 1 : 0; }
            private bool statErr1 { get => runState->StatErr1 != 0; set => runState->StatErr1 = value ? 1 : 0; }
            private uint mark { get => runState->Mark; set => runState->Mark = value; }
            private uint cycle { get => runState->Cycle; set => runState->Cycle = value; }
            private uint mode { get => runState->Mode; set => runState->Mode = value; }
            private uint num { get => runState->Num; set => runState->Num = value; }
            private uint mask { get => runState->Mask; set => runState->Mask = value; }
            private uint code { get => runState->Code; set => runState->Code = value; }
            private uint itops { get => runState->Itops; set => runState->Itops = value; }
            private uint baseReg { get => runState->BaseReg; set => runState->BaseReg = value; }
            private uint ofst { get => runState->Ofst; set => runState->Ofst = value; }
            private uint tops { get => runState->Tops; set => runState->Tops = value; }
            private uint itop { get => runState->Itop; set => runState->Itop = value; }
            private uint top { get => runState->Top; set => runState->Top = value; }
            private int fqc { get => runState->Fqc; set => runState->Fqc = value; }

            // Commit() previously rewrote all ~20 RAM.HW_REGS slots unconditionally
            // on every CheckQueueCore call (~150-180K/s per VIF unit, including pure
            // no-op idle ticks where nothing changed). These cache the last values
            // actually written so Commit() can skip the writes when nothing changed
            // -- the game reads the same register contents either way, this only
            // avoids redundant stores when this call was a true no-op.
            private bool lastCommitValid { get => runState->LastCommitValid != 0; set => runState->LastCommitValid = value ? 1 : 0; }
            private uint lastCommitStat { get => runState->LastCommitStat; set => runState->LastCommitStat = value; }
            private uint lastCommitErr { get => runState->LastCommitErr; set => runState->LastCommitErr = value; }
            private uint lastCommitMark { get => runState->LastCommitMark; set => runState->LastCommitMark = value; }
            private uint lastCommitCycle { get => runState->LastCommitCycle; set => runState->LastCommitCycle = value; }
            private uint lastCommitMode { get => runState->LastCommitMode; set => runState->LastCommitMode = value; }
            private uint lastCommitNum { get => runState->LastCommitNum; set => runState->LastCommitNum = value; }
            private uint lastCommitMask { get => runState->LastCommitMask; set => runState->LastCommitMask = value; }
            private uint lastCommitCode { get => runState->LastCommitCode; set => runState->LastCommitCode = value; }
            private uint lastCommitItops { get => runState->LastCommitItops; set => runState->LastCommitItops = value; }
            private uint lastCommitItop { get => runState->LastCommitItop; set => runState->LastCommitItop = value; }
            private uint lastCommitBaseReg { get => runState->LastCommitBaseReg; set => runState->LastCommitBaseReg = value; }
            private uint lastCommitOfst { get => runState->LastCommitOfst; set => runState->LastCommitOfst = value; }
            private uint lastCommitTops { get => runState->LastCommitTops; set => runState->LastCommitTops = value; }
            private uint lastCommitTop { get => runState->LastCommitTop; set => runState->LastCommitTop = value; }
            private uint* lastCommitRow => runState->LastCommitRow;
            private uint* lastCommitCol => runState->LastCommitCol;

            // ---- stall / status latches ----
            private bool stalledStop { get => runState->StalledStop != 0; set => runState->StalledStop = value ? 1 : 0; }
            private bool stalledForceBreak { get => runState->StalledForceBreak != 0; set => runState->StalledForceBreak = value ? 1 : 0; }
            private bool stalledInterrupt { get => runState->StalledInterrupt != 0; set => runState->StalledInterrupt = value ? 1 : 0; }
            private bool interruptDetected { get => runState->InterruptDetected != 0; set => runState->InterruptDetected = value ? 1 : 0; }
            private bool interruptLatchedThisInput { get => runState->InterruptLatchedThisInput != 0; set => runState->InterruptLatchedThisInput = value ? 1 : 0; }
            private bool markDetected { get => runState->MarkDetected != 0; set => runState->MarkDetected = value ? 1 : 0; }
            private bool doubleBufferFlag { get => runState->DoubleBufferFlag != 0; set => runState->DoubleBufferFlag = value ? 1 : 0; }
            private bool fifoDirectionRead { get => runState->FifoDirectionRead != 0; set => runState->FifoDirectionRead = value ? 1 : 0; }
            private bool gifWait { get => runState->GifWait != 0; set => runState->GifWait = value ? 1 : 0; }
            private bool directGifWait { get => runState->DirectGifWait != 0; set => runState->DirectGifWait = value ? 1 : 0; }

            // Legacy serialized fields retained so the existing VIF save-state
            // layout does not change as diagnostic code is removed.
            private long stalledInterruptSetTicks { get => runState->StalledInterruptSetTicks; set => runState->StalledInterruptSetTicks = value; }
            private long vuBlockWaitSetTicks { get => runState->VuBlockWaitSetTicks; set => runState->VuBlockWaitSetTicks = value; }
            private long gifWaitSetTicks { get => runState->GifWaitSetTicks; set => runState->GifWaitSetTicks = value; }
            private string vuBlockWaitReasonAtEntry;
            private string gifWaitReasonAtEntry;

            private uint lastLoggedStat { get => runState->LastLoggedStat; set => runState->LastLoggedStat = value; }
            private ulong directCommandCount { get => runState->DirectCommandCount; set => runState->DirectCommandCount = value; }
            private ulong directQwordCount { get => runState->DirectQwordCount; set => runState->DirectQwordCount = value; }

            // ---- parser gate ----
            private int vps { get => runState->Vps; set => runState->Vps = value; }
            private int pendingCommandWords { get => runState->PendingCommandWords; set => runState->PendingCommandWords = value; }
            private int queuedVuCount { get => runState->QueuedVuCount; set => runState->QueuedVuCount = value; }
            private int deferredInputRead { get => runState->DeferredInputRead; set => runState->DeferredInputRead = value; }
            private int deferredInputCount { get => runState->DeferredInputCount; set => runState->DeferredInputCount = value; }
            private bool vuExecuting { get => runState->VuExecuting != 0; set => runState->VuExecuting = value ? 1 : 0; }
            private bool pendingDirect { get => runState->PendingDirect != 0; set => runState->PendingDirect = value ? 1 : 0; }
            private bool pendingInterruptStall { get => runState->PendingInterruptStall != 0; set => runState->PendingInterruptStall = value ? 1 : 0; }
            private bool deferredWaitForVu { get => runState->DeferredWaitForVu != 0; set => runState->DeferredWaitForVu = value ? 1 : 0; }
            private bool deferredResumeScheduled { get => runState->DeferredResumeScheduled != 0; set => runState->DeferredResumeScheduled = value ? 1 : 0; }
            private bool microLaunchJustStarted { get => runState->MicroLaunchJustStarted != 0; set => runState->MicroLaunchJustStarted = value ? 1 : 0; }
            private bool dmaCompletionPending { get => runState->DmaCompletionPendingFlag != 0; set => runState->DmaCompletionPendingFlag = value ? 1 : 0; }
            private bool waitingExecCommandValid { get => runState->WaitingExecCommandValid != 0; set => runState->WaitingExecCommandValid = value ? 1 : 0; }
            private bool vuFinishScheduled { get => runState->VuFinishScheduled != 0; set => runState->VuFinishScheduled = value ? 1 : 0; }

            // ---- the command currently being assembled ----
            private uint pendingCommand { get => runState->PendingCommand; set => runState->PendingCommand = value; }
            private uint pendingCommandCode { get => runState->PendingCommandCode; set => runState->PendingCommandCode = value; }
            private uint pendingImmediate { get => runState->PendingImmediate; set => runState->PendingImmediate = value; }
            private uint pendingNum { get => runState->PendingNum; set => runState->PendingNum = value; }
            private uint pendingDirectQwc { get => runState->PendingDirectQwc; set => runState->PendingDirectQwc = value; }
            private bool pendingDirectHl { get => runState->PendingDirectHl != 0; set => runState->PendingDirectHl = value ? 1 : 0; }
            private uint waitingExecCommand { get => runState->WaitingExecCommand; set => runState->WaitingExecCommand = value; }

            // ---- MPG upload cursor ----
            private bool pendingMpg { get => runState->PendingMpg != 0; set => runState->PendingMpg = value ? 1 : 0; }
            private uint mpgWordIndex { get => runState->MpgWordIndex; set => runState->MpgWordIndex = value; }
            private uint mpgWordsRemaining { get => runState->MpgWordsRemaining; set => runState->MpgWordsRemaining = value; }

            // ---- UNPACK cursor ----
            private bool pendingUnpack { get => runState->PendingUnpack != 0; set => runState->PendingUnpack = value ? 1 : 0; }

            // What the masked-UNPACK tables in the state block were last built from. A
            // savestate load clears maskTablesValid, so they are rebuilt from the restored
            // registers on the next masked UNPACK.
            private bool maskTablesValid;
            private bool maskTablesV45;
            private uint maskTablesMask, maskTablesWl, maskTablesMode;
            private uint maskTablesRow0, maskTablesRow1, maskTablesRow2, maskTablesRow3;
            private uint maskTablesCol0, maskTablesCol1, maskTablesCol2, maskTablesCol3;
            private uint unpackWordIndex { get => runState->UnpackWordIndex; set => runState->UnpackWordIndex = value; }
            private uint unpackWordsRemaining { get => runState->UnpackWordsRemaining; set => runState->UnpackWordsRemaining = value; }
            private byte* unpackPayload => runState->UnpackPayload;
            // Set for the duration of ONE DecodeAndWriteUnpack call when the payload is
            // decoded straight out of the retained input instead of the staging buffer.
            // It never survives the call, so nothing crosses a scheduler boundary and the
            // savestate never sees it.
            private byte* unpackDecodeSource;
            private int unpackPayloadBytes { get => runState->UnpackPayloadBytes; set => runState->UnpackPayloadBytes = value; }
            private int unpackPayloadOffset { get => runState->UnpackPayloadOffset; set => runState->UnpackPayloadOffset = value; }
            private int activeWordInQword { get => runState->ActiveWordInQword; set => runState->ActiveWordInQword = value; }
            private int streamWordOffset { get => runState->StreamWordOffset; set => runState->StreamWordOffset = value; }
            private int unpackStartAligned { get => runState->UnpackStartAligned; set => runState->UnpackStartAligned = value; }
            private uint unpackVectorCount { get => runState->UnpackVectorCount; set => runState->UnpackVectorCount = value; }
            private uint unpackSourceVectorCount { get => runState->UnpackSourceVectorCount; set => runState->UnpackSourceVectorCount = value; }
            private bool unpackZeroExtend { get => runState->UnpackZeroExtend != 0; set => runState->UnpackZeroExtend = value ? 1 : 0; }

            // ---- DMA handshake bookkeeping ----
            // A stalled VIF DMA remains owned by DMAC until retained input retires.
            private bool dmaSourceChainPause { get => runState->DmaSourceChainPause != 0; set => runState->DmaSourceChainPause = value ? 1 : 0; }

            // Set while CheckQueue processes this unit's input outside any DMA handler, and
            // whether a DMA transfer arriving meanwhile was refused (see DmaTransfer).
            private bool queueProcessing { get => runState->QueueProcessing != 0; set => runState->QueueProcessing = value ? 1 : 0; }
            private bool dmaRefusedDuringQueue { get => runState->DmaRefusedDuringQueue != 0; set => runState->DmaRefusedDuringQueue = value ? 1 : 0; }
            private uint lastDmaAcceptedQwc { get => runState->LastDmaAcceptedQwc; set => runState->LastDmaAcceptedQwc = value; }
            private bool lastDmaTagWordsAccepted { get => runState->LastDmaTagWordsAccepted != 0; set => runState->LastDmaTagWordsAccepted = value ? 1 : 0; }

            // ---- FIFO staging ----
            private uint* fifoPartial => runState->FifoPartial;
            private int fifoPartialWords { get => runState->FifoPartialWords; set => runState->FifoPartialWords = value; }
            private uint* fifoReadScratch => runState->FifoReadScratch;

            // ---- the VU-start queue ----
            // Resume is a byte rather than a bool so the whole ring is one contiguous
            // blittable region; 0 and 1 carry the same meaning they always did.
            private byte* queuedVuResumeQueue => runState->QueuedVuResume;
            private uint* queuedVuAddressQueue => runState->QueuedVuAddress;
            private ushort* queuedVuTopQueue => runState->QueuedVuTop;
            private ushort* queuedVuItopQueue => runState->QueuedVuItop;
            private int queuedVuHead { get => runState->QueuedVuHead; set => runState->QueuedVuHead = value; }
            private int queuedVuTail { get => runState->QueuedVuTail; set => runState->QueuedVuTail = value; }
            private int queuedVuUnpackCalls { get => runState->QueuedVuUnpackCalls; set => runState->QueuedVuUnpackCalls = value; }

            // ---- retained stream input across a scheduler boundary ----
            // VU execution remains owned by the main emulator loop.
            private uint* deferredInputWords => runState->DeferredInputWords;
            private byte* deferredInputSlots => runState->DeferredInputSlots;

            public ulong DirectQwordCount => directQwordCount;

            public ulong DirectCommandCount => directCommandCount;
            public bool DmaCompletionPending => dmaCompletionPending;
            public bool ShouldPauseDmaSourceChain => dmaSourceChainPause;
            public uint LastDmaAcceptedQwc => lastDmaAcceptedQwc;
            public bool LastDmaTagWordsAccepted => lastDmaTagWordsAccepted;

            private VifMicroProgramCache MicroProgramCache =>
                id == 1 && linkedVu1 != null ? GetVu1MicroProgramCache(linkedVu1)
                : id == 0 && linkedVu0 != null ? GetVu0MicroProgramCache(linkedVu0)
                : microProgramCache;

            public VifUnit(Vif parent, int id, uint baseOffset, uint fifoOffset, int maxFqc)
            {
                runState = (VifRuntimeState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(
                    (nuint)sizeof(VifRuntimeState));
                this.parent = parent;

                // Geometry first: every property below reads it out of the block.
                runState->Id = id;
                runState->BaseOffset = baseOffset;
                runState->FifoOffset = fifoOffset;
                runState->MaxFqc = maxFqc;
                runState->DataQwordCount = id == 0 ? 0x100u : 0x400u;
                runState->DataQwordMask = runState->DataQwordCount - 1u;
                runState->DataWordCount = runState->DataQwordCount << 2;
                runState->DataWordMask = runState->DataWordCount - 1u;
                runState->CodeWordMask = id == 0 ? 0x3FFu : 0xFFFu;

                microProgramCache = new VifMicroProgramCache(id, checked((int)codeWordMask + 1));
            }

            public void Reset(bool clearMicroProgramCache = false)
            {
                maskTablesValid = false;
                if (clearMicroProgramCache)
                    MicroProgramCache.ResetCatalog();
                else
                    MicroProgramCache.ResetPendingUpload();

                lastLoggedStat = 0xFFFFFFFFu;
                lastCommitValid = false;
                stat = 0;
                err = 0;
                statErr0 = false;
                statErr1 = false;
                mark = 0;
                cycle = 0;
                mode = 0;
                num = 0;
                mask = 0;
                code = 0;
                itops = 0;
                baseReg = 0;
                ofst = 0;
                tops = 0;
                itop = 0;
                top = 0;
                System.Runtime.InteropServices.NativeMemory.Clear(row, 4 * sizeof(uint));
                System.Runtime.InteropServices.NativeMemory.Clear(col, 4 * sizeof(uint));
                fqc = 0;
                fifoPartialWords = 0;
                stalledStop = false;
                stalledForceBreak = false;
                stalledInterrupt = false;
                stalledInterruptSetTicks = 0;
                vuBlockWaitSetTicks = 0;
                interruptDetected = false;
                interruptLatchedThisInput = false;
                markDetected = false;
                doubleBufferFlag = false;
                fifoDirectionRead = false;
                vuExecuting = false;
                gifWait = false;
                vps = 0;
                pendingCommandWords = 0;
                pendingCommand = 0;
                pendingCommandCode = 0;
                pendingImmediate = 0;
                pendingNum = 0;
                payloadIndex = 0;
                pendingDirectQwc = 0;
                pendingDirect = false;
                pendingDirectHl = false;
                directGifWait = false;
                pendingInterruptStall = false;
                directWordCount = 0;
                queuedVuHead = 0;
                queuedVuTail = 0;
                queuedVuCount = 0;
                deferredInputRead = 0;
                deferredInputCount = 0;
                deferredWaitForVu = false;
                deferredResumeScheduled = false;
                microLaunchJustStarted = false;
                dmaCompletionPending = false;
                dmaSourceChainPause = false;
                waitingExecCommandValid = false;
                waitingExecCommand = 0;
                vuFinishScheduled = false;
                System.Runtime.InteropServices.NativeMemory.Clear(queuedVuResumeQueue, VuStartQueueCapacity);
                System.Runtime.InteropServices.NativeMemory.Clear(queuedVuAddressQueue, VuStartQueueCapacity * sizeof(uint));
                System.Runtime.InteropServices.NativeMemory.Clear(queuedVuTopQueue, VuStartQueueCapacity * sizeof(ushort));
                System.Runtime.InteropServices.NativeMemory.Clear(queuedVuItopQueue, VuStartQueueCapacity * sizeof(ushort));
                queuedVuUnpackCalls = 0;
                pendingMpg = false;
                mpgWordIndex = 0;
                mpgWordsRemaining = 0;
                pendingUnpack = false;
                unpackWordIndex = 0;
                unpackWordsRemaining = 0;
                unpackPayloadBytes = 0;
                unpackPayloadOffset = 0;
                activeWordInQword = 0;
                streamWordOffset = 0;
                unpackStartAligned = 4;
                unpackVectorCount = 0;
                unpackSourceVectorCount = 0;
                unpackZeroExtend = false;
                directCommandCount = 0;
                directQwordCount = 0;
                Commit();
            }

            public void SynchronizeVuStartQueue()
            {
                bool running = parent.IsVuMicroRunning(id);

                if (vuExecuting && !running)
                    vuExecuting = false;

                if (!running && !waitingExecCommandValid)
                    ExecuteQueuedVu();

                Commit();
            }

            public void NotifyVuMicroStopped()
            {
                // Completion only opens the gate.  Queue parsing is owned by
                // CheckQueue(), called from SystemAdvance after VU execution.
                vuExecuting = false;
                deferredWaitForVu = false;
                Commit();
            }
        }
    }
}
