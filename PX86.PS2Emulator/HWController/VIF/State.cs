using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal sealed partial class Vif
    {
        private static void WriteUInt16(byte[] data, ref int offset, ushort value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
        }

        private static ushort ReadUInt16(byte[] data, ref int offset)
        {
            ushort value = (ushort)(data[offset] | (data[offset + 1] << 8));
            offset += 2;
            return value;
        }

        private static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(
                data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        private static void WriteInt32(byte[] data, ref int offset, int value) =>
            WriteUInt32(data, ref offset, unchecked((uint)value));

        private static int ReadInt32(byte[] data, ref int offset) =>
            unchecked((int)ReadUInt32(data, ref offset));

        private static void WriteBool(byte[] data, ref int offset, bool value) =>
            data[offset++] = value ? (byte)1 : (byte)0;

        private static bool ReadBool(byte[] data, ref int offset) => data[offset++] != 0;

        private static void WriteString(byte[] data, ref int offset, string value)
        {
            value ??= string.Empty;
            int byteCount = Encoding.UTF8.GetByteCount(value);
            WriteInt32(data, ref offset, byteCount);
            Encoding.UTF8.GetBytes(value.AsSpan(), data.AsSpan(offset, byteCount));
            offset += byteCount;
        }

        private static string ReadString(byte[] data, ref int offset)
        {
            int byteCount = ReadInt32(data, ref offset);
            if (byteCount < 0 || offset + byteCount > data.Length)
                throw new InvalidOperationException($"VIF LoadState: invalid string length {byteCount}");

            string value = Encoding.UTF8.GetString(data, offset, byteCount);
            offset += byteCount;
            return value;
        }

        public byte[] DumpState()
        {
            FlushMirror();
            byte[] v0 = vif0.DumpState();
            byte[] v1 = vif1.DumpState();
            byte[] cache0 = linkedVu0 == null ? Array.Empty<byte>() : (vu0Mode switch
            {
                2 => GetVu0MicroProgramCache(linkedVu0).DumpSmartVuState(),
                3 => GetVu0MicroProgramCache(linkedVu0).DumpSmartV2Vu0State(),
                _ => Array.Empty<byte>()
            });
            byte[] cache1 = linkedVu1 == null ? Array.Empty<byte>() : (vu1Mode switch
            {
                2 => GetVu1MicroProgramCache(linkedVu1).DumpSmartVuState(),
                3 => GetVu1MicroProgramCache(linkedVu1).DumpSmartV2State(),
                _ => Array.Empty<byte>()
            });
            // Mode-specific cache payloads are an optional tail: older VIF states
            // still load using their existing native-cache cold restoration path.
            byte[] data = new byte[8 + v0.Length + v1.Length + 24 + cache0.Length + cache1.Length];
            int offset = 0;

            WriteInt32(data, ref offset, v0.Length);
            Buffer.BlockCopy(v0, 0, data, offset, v0.Length);
            offset += v0.Length;

            WriteInt32(data, ref offset, v1.Length);
            Buffer.BlockCopy(v1, 0, data, offset, v1.Length);
            offset += v1.Length;

            WriteUInt32(data, ref offset, 0x43464956u); // VIFC
            WriteInt32(data, ref offset, 1);
            WriteInt32(data, ref offset, vu0Mode);
            WriteInt32(data, ref offset, cache0.Length);
            cache0.CopyTo(data, offset);
            offset += cache0.Length;
            WriteInt32(data, ref offset, vu1Mode);
            WriteInt32(data, ref offset, cache1.Length);
            cache1.CopyTo(data, offset);

            return data;
        }

        public unsafe void LoadState(byte[] stateData)
        {
            int offset = 0;

            int v0Length = ReadInt32(stateData, ref offset);
            if (v0Length < 0 || offset + v0Length > stateData.Length)
                throw new InvalidOperationException($"VIF LoadState: invalid VIF0 state length {v0Length}");
            byte[] v0 = new byte[v0Length];
            Buffer.BlockCopy(stateData, offset, v0, 0, v0Length);
            offset += v0Length;
            vif0.LoadState(v0);

            int v1Length = ReadInt32(stateData, ref offset);
            if (v1Length < 0 || offset + v1Length > stateData.Length)
                throw new InvalidOperationException($"VIF LoadState: invalid VIF1 state length {v1Length}");
            byte[] v1 = new byte[v1Length];
            Buffer.BlockCopy(stateData, offset, v1, 0, v1Length);
            offset += v1Length;
            vif1.LoadState(v1);

            int savedVu0Mode = -1, savedVu1Mode = -1;
            byte[] cache0 = null, cache1 = null;
            if (offset < stateData.Length)
            {
                if (ReadUInt32(stateData, ref offset) != 0x43464956u ||
                    ReadInt32(stateData, ref offset) != 1)
                    throw new InvalidOperationException("Unrecognized VIF cache state format.");
                savedVu0Mode = ReadInt32(stateData, ref offset);
                int len0 = ReadInt32(stateData, ref offset);
                if (len0 < 0 || len0 > stateData.Length - offset)
                    throw new InvalidOperationException("Invalid VU0 cache state length.");
                cache0 = new byte[len0];
                Buffer.BlockCopy(stateData, offset, cache0, 0, len0);
                offset += len0;
                savedVu1Mode = ReadInt32(stateData, ref offset);
                int len1 = ReadInt32(stateData, ref offset);
                if (len1 < 0 || len1 > stateData.Length - offset)
                    throw new InvalidOperationException("Invalid VU1 cache state length.");
                cache1 = new byte[len1];
                Buffer.BlockCopy(stateData, offset, cache1, 0, len1);
                offset += len1;
                if (offset != stateData.Length)
                    throw new InvalidOperationException("Unexpected VIF cache state tail.");
            }

            // smartVU: micro memory was restored wholesale by VU0/VU1.LoadState, so
            // neither unit's current image state is known until it is resolved again.
            if (linkedVu0 != null)
            {
                GetVu0MicroProgramCache(linkedVu0).SmartVuForgetCurrent();
                GetVu0MicroProgramCache(linkedVu0).SmartV2Vu0Withdraw();
                PrepareVu0Program(linkedVu0);
            }
            if (linkedVu1 != null)
            {
                int stallLeft = linkedVu1.runState->SmartRequestedStallLeft;
                GetVu1MicroProgramCache(linkedVu1).SmartVuForgetCurrent();
                GetVu1MicroProgramCache(linkedVu1).SmartV2Withdraw();
                if (vu1CdMode)
                    RebuildVu1Microcode(linkedVu1);
                PrepareVu1Program(linkedVu1);
                linkedVu1.runState->SmartRequestedStallLeft = stallLeft;
            }

            // Restore the cache belonging to each active execution mode. The CDI
            // catalog is already rebuilt by VifUnit.LoadState above.
            if (linkedVu0 != null && cache0?.Length > 0 && savedVu0Mode == vu0Mode)
            {
                VifMicroProgramCache owner = GetVu0MicroProgramCache(linkedVu0);
                if (vu0Mode == 2) owner.LoadSmartVuState(cache0);
                else if (vu0Mode == 3) owner.LoadSmartV2Vu0State(cache0);
            }
            if (linkedVu1 != null && cache1?.Length > 0 && savedVu1Mode == vu1Mode)
            {
                VifMicroProgramCache owner = GetVu1MicroProgramCache(linkedVu1);
                if (vu1Mode == 2) owner.LoadSmartVuState(cache1);
                else if (vu1Mode == 3) owner.LoadSmartV2State(cache1);
            }
        }

        private sealed unsafe partial class VifUnit
        {
            private int GetStateSize()
            {
                int deferredLive = deferredInputCount - deferredInputRead;
                if (deferredLive < 0)
                    deferredLive = 0;

                // Fixed architectural/parser state excluding the variable VU-start queue,
                // deferred FIFO contents, and active UNPACK payload bytes.
                int size = 247;

                for (int i = 0; i < queuedVuCount; i++)
                {
                    int slot = (queuedVuHead + i) & (VuStartQueueCapacity - 1);
                    // The per-start label is gone; the slot keeps its place in the layout
                    // as an empty string so old and new states read the same way.
                    size += 13;
                }

                size += deferredLive * 5;
                size += unpackPayloadBytes;
                size += 4 + MicroProgramCache.GetStateSize();
                return size;
            }

            public byte[] DumpState()
            {
                int deferredLive = deferredInputCount - deferredInputRead;
                if (deferredLive < 0)
                    deferredLive = 0;

                byte[] data = new byte[GetStateSize()];
                int offset = 0;

                WriteUInt32(data, ref offset, stat);
                WriteUInt32(data, ref offset, err);
                WriteBool(data, ref offset, statErr0);
                WriteBool(data, ref offset, statErr1);
                WriteUInt32(data, ref offset, mark);
                WriteUInt32(data, ref offset, cycle);
                WriteUInt32(data, ref offset, mode);
                WriteUInt32(data, ref offset, num);
                WriteUInt32(data, ref offset, mask);
                WriteUInt32(data, ref offset, code);
                WriteUInt32(data, ref offset, itops);
                WriteUInt32(data, ref offset, baseReg);
                WriteUInt32(data, ref offset, ofst);
                WriteUInt32(data, ref offset, tops);
                WriteUInt32(data, ref offset, itop);
                WriteUInt32(data, ref offset, top);

                for (int i = 0; i < 4; i++) WriteUInt32(data, ref offset, row[i]);
                for (int i = 0; i < 4; i++) WriteUInt32(data, ref offset, col[i]);
                for (int i = 0; i < 4; i++) WriteUInt32(data, ref offset, fifoPartial[i]);
                WriteInt32(data, ref offset, fifoPartialWords);
                WriteInt32(data, ref offset, fqc);

                WriteBool(data, ref offset, stalledStop);
                WriteBool(data, ref offset, stalledForceBreak);
                WriteBool(data, ref offset, stalledInterrupt);

                WriteBool(data, ref offset, interruptDetected);
                WriteBool(data, ref offset, interruptLatchedThisInput);
                WriteBool(data, ref offset, markDetected);
                WriteBool(data, ref offset, doubleBufferFlag);
                WriteBool(data, ref offset, fifoDirectionRead);
                WriteBool(data, ref offset, vuExecuting);
                WriteBool(data, ref offset, gifWait);
                WriteBool(data, ref offset, directGifWait);
                WriteInt32(data, ref offset, vps);

                WriteInt32(data, ref offset, pendingCommandWords);
                WriteUInt32(data, ref offset, pendingCommand);
                WriteUInt32(data, ref offset, pendingCommandCode);
                WriteUInt32(data, ref offset, pendingImmediate);
                WriteUInt32(data, ref offset, pendingNum);
                WriteInt32(data, ref offset, payloadIndex);
                WriteUInt32(data, ref offset, pendingDirectQwc);
                WriteBool(data, ref offset, pendingDirect);
                WriteBool(data, ref offset, pendingDirectHl);
                WriteBool(data, ref offset, pendingInterruptStall);

                for (int i = 0; i < 4; i++) WriteUInt32(data, ref offset, directWords[i]);
                WriteInt32(data, ref offset, directWordCount);

                WriteInt32(data, ref offset, queuedVuCount);
                for (int i = 0; i < queuedVuCount; i++)
                {
                    int slot = (queuedVuHead + i) & (VuStartQueueCapacity - 1);
                    WriteBool(data, ref offset, queuedVuResumeQueue[slot] != 0);
                    WriteUInt32(data, ref offset, queuedVuAddressQueue[slot]);
                    WriteUInt16(data, ref offset, queuedVuTopQueue[slot]);
                    WriteUInt16(data, ref offset, queuedVuItopQueue[slot]);
                    WriteString(data, ref offset, string.Empty);
                }

                WriteInt32(data, ref offset, deferredLive);
                for (int i = 0; i < deferredLive; i++)
                {
                    int source = deferredInputRead + i;
                    WriteUInt32(data, ref offset, deferredInputWords[source]);
                    data[offset++] = deferredInputSlots[source];
                }
                WriteBool(data, ref offset, deferredWaitForVu);
                WriteBool(data, ref offset, deferredResumeScheduled);
                WriteBool(data, ref offset, microLaunchJustStarted);

                WriteBool(data, ref offset, dmaCompletionPending);
                WriteBool(data, ref offset, dmaSourceChainPause);
                WriteUInt32(data, ref offset, lastDmaAcceptedQwc);
                WriteBool(data, ref offset, lastDmaTagWordsAccepted);

                WriteBool(data, ref offset, waitingExecCommandValid);
                WriteUInt32(data, ref offset, waitingExecCommand);

                WriteBool(data, ref offset, pendingMpg);
                WriteUInt32(data, ref offset, mpgWordIndex);
                WriteUInt32(data, ref offset, mpgWordsRemaining);

                WriteBool(data, ref offset, pendingUnpack);
                WriteUInt32(data, ref offset, unpackWordIndex);
                WriteUInt32(data, ref offset, unpackWordsRemaining);
                WriteInt32(data, ref offset, unpackPayloadBytes);
                if (unpackPayloadBytes != 0)
                {
                    new System.ReadOnlySpan<byte>(unpackPayload, unpackPayloadBytes).CopyTo(data.AsSpan(offset, unpackPayloadBytes));
                    offset += unpackPayloadBytes;
                }
                WriteInt32(data, ref offset, unpackPayloadOffset);
                WriteInt32(data, ref offset, activeWordInQword);
                WriteInt32(data, ref offset, unpackStartAligned);
                WriteUInt32(data, ref offset, unpackVectorCount);
                WriteUInt32(data, ref offset, unpackSourceVectorCount);
                WriteBool(data, ref offset, unpackZeroExtend);

                byte[] microProgramCacheState = MicroProgramCache.DumpState();
                WriteInt32(data, ref offset, microProgramCacheState.Length);
                Buffer.BlockCopy(microProgramCacheState, 0, data, offset, microProgramCacheState.Length);
                offset += microProgramCacheState.Length;

                // Appended so older VIF states remain readable: old states simply end
                // immediately after the microprogram-cache payload.
                WriteBool(data, ref offset, vuFinishScheduled);

                if (offset != data.Length)
                    throw new InvalidOperationException($"VIF{id} DumpState size mismatch: wrote={offset} allocated={data.Length}");

                return data;
            }

            public void LoadState(byte[] stateData)
            {
                int offset = 0;
                maskTablesValid = false;

                stat = ReadUInt32(stateData, ref offset);
                err = ReadUInt32(stateData, ref offset);
                statErr0 = ReadBool(stateData, ref offset);
                statErr1 = ReadBool(stateData, ref offset);
                mark = ReadUInt32(stateData, ref offset);
                cycle = ReadUInt32(stateData, ref offset);
                mode = ReadUInt32(stateData, ref offset);
                num = ReadUInt32(stateData, ref offset);
                mask = ReadUInt32(stateData, ref offset);
                code = ReadUInt32(stateData, ref offset);
                itops = ReadUInt32(stateData, ref offset);
                baseReg = ReadUInt32(stateData, ref offset);
                ofst = ReadUInt32(stateData, ref offset);
                tops = ReadUInt32(stateData, ref offset);
                itop = ReadUInt32(stateData, ref offset);
                top = ReadUInt32(stateData, ref offset);

                for (int i = 0; i < 4; i++) row[i] = ReadUInt32(stateData, ref offset);
                for (int i = 0; i < 4; i++) col[i] = ReadUInt32(stateData, ref offset);
                for (int i = 0; i < 4; i++) fifoPartial[i] = ReadUInt32(stateData, ref offset);
                fifoPartialWords = ReadInt32(stateData, ref offset);
                fqc = ReadInt32(stateData, ref offset);

                stalledStop = ReadBool(stateData, ref offset);
                stalledForceBreak = ReadBool(stateData, ref offset);
                stalledInterrupt = ReadBool(stateData, ref offset);

                interruptDetected = ReadBool(stateData, ref offset);
                interruptLatchedThisInput = ReadBool(stateData, ref offset);
                markDetected = ReadBool(stateData, ref offset);
                doubleBufferFlag = ReadBool(stateData, ref offset);
                fifoDirectionRead = ReadBool(stateData, ref offset);
                vuExecuting = ReadBool(stateData, ref offset);
                gifWait = ReadBool(stateData, ref offset);
                directGifWait = ReadBool(stateData, ref offset);
                vps = ReadInt32(stateData, ref offset);

                pendingCommandWords = ReadInt32(stateData, ref offset);
                pendingCommand = ReadUInt32(stateData, ref offset);
                pendingCommandCode = ReadUInt32(stateData, ref offset);
                pendingImmediate = ReadUInt32(stateData, ref offset);
                pendingNum = ReadUInt32(stateData, ref offset);
                payloadIndex = ReadInt32(stateData, ref offset);
                pendingDirectQwc = ReadUInt32(stateData, ref offset);
                pendingDirect = ReadBool(stateData, ref offset);
                pendingDirectHl = ReadBool(stateData, ref offset);
                pendingInterruptStall = ReadBool(stateData, ref offset);

                for (int i = 0; i < 4; i++) directWords[i] = ReadUInt32(stateData, ref offset);
                directWordCount = ReadInt32(stateData, ref offset);
                if ((uint)directWordCount > 3u)
                    throw new InvalidOperationException($"VIF{id} LoadState: invalid directWordCount={directWordCount}");

                System.Runtime.InteropServices.NativeMemory.Clear(queuedVuResumeQueue, VuStartQueueCapacity);
                System.Runtime.InteropServices.NativeMemory.Clear(queuedVuAddressQueue, VuStartQueueCapacity * sizeof(uint));
                System.Runtime.InteropServices.NativeMemory.Clear(queuedVuTopQueue, VuStartQueueCapacity * sizeof(ushort));
                System.Runtime.InteropServices.NativeMemory.Clear(queuedVuItopQueue, VuStartQueueCapacity * sizeof(ushort));

                queuedVuCount = ReadInt32(stateData, ref offset);
                if ((uint)queuedVuCount > VuStartQueueCapacity)
                    throw new InvalidOperationException($"VIF{id} LoadState: invalid queuedVuCount={queuedVuCount}");
                queuedVuHead = 0;
                queuedVuTail = queuedVuCount & (VuStartQueueCapacity - 1);
                for (int i = 0; i < queuedVuCount; i++)
                {
                    queuedVuResumeQueue[i] = ReadBool(stateData, ref offset) ? (byte)1 : (byte)0;
                    queuedVuAddressQueue[i] = ReadUInt32(stateData, ref offset);
                    queuedVuTopQueue[i] = ReadUInt16(stateData, ref offset);
                    queuedVuItopQueue[i] = ReadUInt16(stateData, ref offset);
                    ReadString(stateData, ref offset); // former start label, not kept
                }

                System.Runtime.InteropServices.NativeMemory.Clear(deferredInputWords, DeferredInputCapacityWords * sizeof(uint));
                System.Runtime.InteropServices.NativeMemory.Clear(deferredInputSlots, DeferredInputCapacityWords);
                int deferredLive = ReadInt32(stateData, ref offset);
                if (deferredLive < 0 || deferredLive > DeferredInputCapacityWords)
                    throw new InvalidOperationException($"VIF{id} LoadState: invalid deferred input count={deferredLive}");
                deferredInputRead = 0;
                deferredInputCount = deferredLive;
                for (int i = 0; i < deferredLive; i++)
                {
                    deferredInputWords[i] = ReadUInt32(stateData, ref offset);
                    deferredInputSlots[i] = stateData[offset++];
                }
                deferredWaitForVu = ReadBool(stateData, ref offset);
                deferredResumeScheduled = ReadBool(stateData, ref offset);
                microLaunchJustStarted = ReadBool(stateData, ref offset);

                dmaCompletionPending = ReadBool(stateData, ref offset);
                dmaSourceChainPause = ReadBool(stateData, ref offset);
                lastDmaAcceptedQwc = ReadUInt32(stateData, ref offset);
                lastDmaTagWordsAccepted = ReadBool(stateData, ref offset);

                waitingExecCommandValid = ReadBool(stateData, ref offset);
                waitingExecCommand = ReadUInt32(stateData, ref offset);

                pendingMpg = ReadBool(stateData, ref offset);
                mpgWordIndex = ReadUInt32(stateData, ref offset);
                mpgWordsRemaining = ReadUInt32(stateData, ref offset);

                pendingUnpack = ReadBool(stateData, ref offset);
                unpackWordIndex = ReadUInt32(stateData, ref offset);
                unpackWordsRemaining = ReadUInt32(stateData, ref offset);
                unpackPayloadBytes = ReadInt32(stateData, ref offset);
                if (unpackPayloadBytes < 0 || unpackPayloadBytes > UnpackPayloadCapacityBytes || offset + unpackPayloadBytes > stateData.Length)
                    throw new InvalidOperationException($"VIF{id} LoadState: invalid unpack payload size={unpackPayloadBytes}");
                System.Runtime.InteropServices.NativeMemory.Clear(unpackPayload, UnpackPayloadCapacityBytes);
                if (unpackPayloadBytes != 0)
                {
                    stateData.AsSpan(offset, unpackPayloadBytes).CopyTo(new System.Span<byte>(unpackPayload, unpackPayloadBytes));
                    offset += unpackPayloadBytes;
                }
                unpackPayloadOffset = ReadInt32(stateData, ref offset);
                activeWordInQword = ReadInt32(stateData, ref offset);
                unpackStartAligned = ReadInt32(stateData, ref offset);
                unpackVectorCount = ReadUInt32(stateData, ref offset);
                unpackSourceVectorCount = ReadUInt32(stateData, ref offset);
                unpackZeroExtend = ReadBool(stateData, ref offset);

                int microProgramCacheLength = ReadInt32(stateData, ref offset);
                if (microProgramCacheLength < 0 || offset + microProgramCacheLength > stateData.Length)
                    throw new InvalidOperationException($"VIF{id} LoadState: invalid microprogram cache state length={microProgramCacheLength}");
                byte[] microProgramCacheState = new byte[microProgramCacheLength];
                Buffer.BlockCopy(stateData, offset, microProgramCacheState, 0, microProgramCacheLength);
                offset += microProgramCacheLength;

                // Optional tail field: states written before the scheduled VU-finish latch
                // was added have no byte here and load with no pending scheduled finish.
                vuFinishScheduled = offset < stateData.Length && ReadBool(stateData, ref offset);

                if (offset != stateData.Length)
                    throw new InvalidOperationException($"VIF{id} LoadState size mismatch: read={offset} length={stateData.Length}");

                // Diagnostic/runtime caches are not part of emulated VIF state.
                stalledInterruptSetTicks = 0;
                vuBlockWaitSetTicks = 0;
                vuBlockWaitReasonAtEntry = null;
                gifWaitSetTicks = 0;
                gifWaitReasonAtEntry = null;
                lastLoggedStat = 0xFFFFFFFFu;
                directCommandCount = 0;
                directQwordCount = 0;
                queuedVuUnpackCalls = 0;
                streamWordOffset = 0;
                cmdMisalignDumpCount = 0;
                System.Runtime.InteropServices.NativeMemory.Clear(fifoReadScratch, 4 * sizeof(uint));

                // The VU loader restores architectural code RAM and invalidates its
                // native icache. Rebuild only the VIF-owned publication cache from the
                // logical published-pair map saved above; no VU execution is started here.
                lastCommitValid = false;
                MicroProgramCache.LoadState(microProgramCacheState);

                RestoreRegisterMirror();
            }

            private void RestoreRegisterMirror()
            {
                RAM.HW_REGS[(baseOffset + STAT) >> 2] = stat;
                RAM.HW_REGS[(baseOffset + ERR) >> 2] = err;
                RAM.HW_REGS[(baseOffset + MARK) >> 2] = mark;
                RAM.HW_REGS[(baseOffset + CYCLE) >> 2] = cycle;
                RAM.HW_REGS[(baseOffset + MODE) >> 2] = mode;
                RAM.HW_REGS[(baseOffset + NUM) >> 2] = num;
                RAM.HW_REGS[(baseOffset + MASK) >> 2] = mask;
                RAM.HW_REGS[(baseOffset + CODE) >> 2] = code;
                RAM.HW_REGS[(baseOffset + ITOPS) >> 2] = itops;
                RAM.HW_REGS[(baseOffset + ITOP) >> 2] = itop;

                if (id == 1)
                {
                    RAM.HW_REGS[(baseOffset + BASE) >> 2] = baseReg;
                    RAM.HW_REGS[(baseOffset + OFST) >> 2] = ofst;
                    RAM.HW_REGS[(baseOffset + TOPS) >> 2] = tops;
                    RAM.HW_REGS[(baseOffset + TOP) >> 2] = top;
                }

                RAM.HW_REGS[(baseOffset + R0) >> 2] = row[0];
                RAM.HW_REGS[(baseOffset + R1) >> 2] = row[1];
                RAM.HW_REGS[(baseOffset + R2) >> 2] = row[2];
                RAM.HW_REGS[(baseOffset + R3) >> 2] = row[3];
                RAM.HW_REGS[(baseOffset + C0) >> 2] = col[0];
                RAM.HW_REGS[(baseOffset + C1) >> 2] = col[1];
                RAM.HW_REGS[(baseOffset + C2) >> 2] = col[2];
                RAM.HW_REGS[(baseOffset + C3) >> 2] = col[3];
            }
        }
    }

    internal sealed partial class VifMicroProgramCache
    {
        private sealed class SavedCatalogEntryState
        {
            internal int Id;
            internal ulong Hash;
            internal uint StartByteAddress;
            internal uint EndByteAddress;
            internal uint[] WordIndices = Array.Empty<uint>();
            internal uint[] Words = Array.Empty<uint>();
            internal int[][] Placements = Array.Empty<int[]>();
        }

        internal int GetStateSize()
        {
            int pairCount = touched.Length >> 1;

            // Header:
            // pairCount, entryCount, nextProgramId, activeProgramId,
            // active start/end, resident entry index, resident placement index.
            int size = 32;

            for (int e = 0; e < entries.Count; e++)
            {
                Entry entry = entries[e];
                int wordCount = entry.Words.Length;
                int placementCount = GetPlacementCount(entry);

                // Id + Hash + start/end + wordCount + [(wordIndex, word)] + placementCount.
                size += 28 + (wordCount * 8);

                for (int p = 0; p < placementCount; p++)
                {
                    int[] pairIndices = GetPlacementPairIndices(entry, p);
                    size += 4 + (pairIndices.Length * 4);
                }
            }

            // Exact live publication ownership for every pair:
            // entry index, placement index, local index.
            size += pairCount * 12;
            return size;
        }

        internal byte[] DumpState()
        {
            int pairCount = touched.Length >> 1;
            byte[] data = new byte[GetStateSize()];
            int offset = 0;

            FindResidentProgram(out int residentEntryIndex, out int residentPlacementIndex);

            WriteStateInt32(data, ref offset, pairCount);
            WriteStateInt32(data, ref offset, entries.Count);
            WriteStateInt32(data, ref offset, nextProgramId);
            WriteStateInt32(data, ref offset, activeProgramId);
            WriteStateUInt32(data, ref offset, activeProgramStartByteAddress);
            WriteStateUInt32(data, ref offset, activeProgramEndByteAddress);
            WriteStateInt32(data, ref offset, residentEntryIndex);
            WriteStateInt32(data, ref offset, residentPlacementIndex);

            for (int e = 0; e < entries.Count; e++)
            {
                Entry entry = entries[e];
                WriteStateInt32(data, ref offset, entry.Id);
                WriteStateUInt64(data, ref offset, entry.Hash);
                WriteStateUInt32(data, ref offset, entry.StartByteAddress);
                WriteStateUInt32(data, ref offset, entry.EndByteAddress);

                WriteStateInt32(data, ref offset, entry.Words.Length);
                for (int i = 0; i < entry.Words.Length; i++)
                {
                    WriteStateUInt32(data, ref offset, entry.WordIndices[i]);
                    WriteStateUInt32(data, ref offset, entry.Words[i]);
                }

                int placementCount = GetPlacementCount(entry);
                WriteStateInt32(data, ref offset, placementCount);
                for (int p = 0; p < placementCount; p++)
                {
                    int[] pairIndices = GetPlacementPairIndices(entry, p);
                    WriteStateInt32(data, ref offset, pairIndices.Length);
                    for (int i = 0; i < pairIndices.Length; i++)
                        WriteStateInt32(data, ref offset, pairIndices[i]);
                }
            }

            // Save which cached program copy owns each currently published pair.
            // -1 = unpublished. -2 = published but not catalog-owned (fallback only;
            //      newly-created states should not normally contain these).
            for (int pair = 0; pair < pairCount; pair++)
            {
                FindLivePairOwner(pair, out int ownerEntry, out int ownerPlacement, out int ownerLocal);
                WriteStateInt32(data, ref offset, ownerEntry);
                WriteStateInt32(data, ref offset, ownerPlacement);
                WriteStateInt32(data, ref offset, ownerLocal);
            }

            if (offset != data.Length)
                throw new InvalidOperationException($"VIF{vifId} microprogram-cache DumpState size mismatch: wrote={offset} length={data.Length}");

            return data;
        }

        internal void LoadState(byte[] stateData)
        {
            int offset = 0;
            int expectedPairCount = touched.Length >> 1;

            int pairCount = ReadStateInt32(stateData, ref offset);
            if (pairCount != expectedPairCount)
                throw new InvalidOperationException($"VIF{vifId} microprogram-cache pair-count mismatch: {pairCount}/{expectedPairCount}");

            int entryCount = ReadStateInt32(stateData, ref offset);
            if (entryCount < 0 || entryCount > 65536)
                throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid entry count {entryCount}");

            int savedNextProgramId = ReadStateInt32(stateData, ref offset);
            int savedActiveProgramId = ReadStateInt32(stateData, ref offset);
            uint savedActiveStart = ReadStateUInt32(stateData, ref offset);
            uint savedActiveEnd = ReadStateUInt32(stateData, ref offset);
            int savedResidentEntry = ReadStateInt32(stateData, ref offset);
            int savedResidentPlacement = ReadStateInt32(stateData, ref offset);

            SavedCatalogEntryState[] savedEntries = new SavedCatalogEntryState[entryCount];
            for (int e = 0; e < entryCount; e++)
            {
                SavedCatalogEntryState saved = new SavedCatalogEntryState();
                saved.Id = ReadStateInt32(stateData, ref offset);
                saved.Hash = ReadStateUInt64(stateData, ref offset);
                saved.StartByteAddress = ReadStateUInt32(stateData, ref offset);
                saved.EndByteAddress = ReadStateUInt32(stateData, ref offset);

                int wordCount = ReadStateInt32(stateData, ref offset);
                if (wordCount < 0 || wordCount > touched.Length)
                    throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid word count {wordCount}");

                saved.WordIndices = new uint[wordCount];
                saved.Words = new uint[wordCount];
                for (int i = 0; i < wordCount; i++)
                {
                    uint wordIndex = ReadStateUInt32(stateData, ref offset);
                    if (wordIndex >= touched.Length)
                        throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid word index {wordIndex}");
                    saved.WordIndices[i] = wordIndex;
                    saved.Words[i] = ReadStateUInt32(stateData, ref offset);
                }

                int placementCount = ReadStateInt32(stateData, ref offset);
                if (placementCount < 0 || placementCount > 65536)
                    throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid placement count {placementCount}");

                saved.Placements = new int[placementCount][];
                for (int p = 0; p < placementCount; p++)
                {
                    int placementPairCount = ReadStateInt32(stateData, ref offset);
                    if (placementPairCount < 0 || placementPairCount > pairCount)
                        throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid placement pair count {placementPairCount}");
                    if (wordCount != placementPairCount * 2)
                        throw new InvalidOperationException($"VIF{vifId} microprogram-cache placement/code mismatch: words={wordCount} pairs={placementPairCount}");

                    int[] pairIndices = new int[placementPairCount];
                    for (int i = 0; i < placementPairCount; i++)
                    {
                        int pairIndex = ReadStateInt32(stateData, ref offset);
                        if ((uint)pairIndex >= (uint)pairCount)
                            throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid pair index {pairIndex}");
                        pairIndices[i] = pairIndex;
                    }
                    saved.Placements[p] = pairIndices;
                }

                savedEntries[e] = saved;
            }

            int[] ownerEntries = new int[pairCount];
            int[] ownerPlacements = new int[pairCount];
            int[] ownerLocals = new int[pairCount];
            for (int pair = 0; pair < pairCount; pair++)
            {
                ownerEntries[pair] = ReadStateInt32(stateData, ref offset);
                ownerPlacements[pair] = ReadStateInt32(stateData, ref offset);
                ownerLocals[pair] = ReadStateInt32(stateData, ref offset);

                int ownerEntry = ownerEntries[pair];
                if (ownerEntry < -2 || ownerEntry >= entryCount)
                    throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid live owner entry {ownerEntry}");
                if (ownerEntry >= 0)
                {
                    int ownerPlacement = ownerPlacements[pair];
                    if ((uint)ownerPlacement >= (uint)savedEntries[ownerEntry].Placements.Length)
                        throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid live owner placement {ownerPlacement}");
                    int ownerLocal = ownerLocals[pair];
                    int[] placement = savedEntries[ownerEntry].Placements[ownerPlacement];
                    if ((uint)ownerLocal >= (uint)placement.Length || placement[ownerLocal] != pair)
                        throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid live owner local {ownerLocal} for pair {pair}");
                }
            }

            if (offset != stateData.Length)
                throw new InvalidOperationException($"VIF{vifId} microprogram-cache state size mismatch: read={offset} length={stateData.Length}");

            if (savedResidentEntry < -1 || savedResidentEntry >= entryCount)
                throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid resident entry {savedResidentEntry}");
            if (savedResidentEntry >= 0 &&
                ((uint)savedResidentPlacement >= (uint)savedEntries[savedResidentEntry].Placements.Length))
                throw new InvalidOperationException($"VIF{vifId} microprogram-cache invalid resident placement {savedResidentPlacement}");

            // Roll back the host cache to the snapshot. Native pointers themselves are
            // never serialized; every saved native placement is recompiled below.
            ClearPending();
            entries.Clear();
            residentProgram = null;
            residentProgramVu0 = null;
            activeProgramId = -1;
            activeProgramStartByteAddress = uint.MaxValue;
            activeProgramEndByteAddress = uint.MaxValue;
            nextProgramId = 0;

            for (int e = 0; e < savedEntries.Length; e++)
            {
                SavedCatalogEntryState saved = savedEntries[e];
                entries.Add(new Entry
                {
                    Id = saved.Id,
                    Hash = saved.Hash,
                    WordIndices = saved.WordIndices,
                    Words = saved.Words,
                    StartByteAddress = saved.StartByteAddress,
                    EndByteAddress = saved.EndByteAddress
                });
            }

            bool canRebuildNative = vifId == 0
                ? Vif.instance.vu0CdChainMode && nativeVu0 != null && PX86.PS2Emulator.VU.VU0.VU0_JITx86.Initialized
                : Vif.instance.vu1CdMode && nativeVu != null && PX86.PS2Emulator.VU.VU1.VU1_JITx86.Initialized;

            if (canRebuildNative)
            {
                InvalidateAllLivePairs(pairCount);

                // Recreate every cached native placement. Non-resident programs may be
                // overlapped in live micro RAM, so temporarily stage their saved words,
                // compile exactly as a fresh MPG would, then restore architectural code
                // RAM immediately. Only host decode caches are invalidated by staging.
                for (int e = 0; e < savedEntries.Length; e++)
                {
                    Entry entry = entries[e];
                    SavedCatalogEntryState saved = savedEntries[e];
                    for (int p = 0; p < saved.Placements.Length; p++)
                        RebuildSavedPlacement(entry, saved.Words, saved.Placements[p]);
                }

                // Publish exactly the native program copies that owned the live slots
                // at the snapshot. This is what lets a later cached-program swap retain
                // its own patch/relink metadata instead of becoming anonymous pairs.
                InvalidateAllLivePairs(pairCount);
                for (int pair = 0; pair < pairCount; pair++)
                {
                    int ownerEntry = ownerEntries[pair];
                    if (ownerEntry == -1)
                        continue;

                    if (ownerEntry == -2)
                    {
                        // Defensive fallback for a state captured from an older loader
                        // that had published anonymous pairs directly into the live cache.
                        CompileAnonymousLivePair(pair);
                        continue;
                    }

                    CopyCatalogPairToLive(pair, ownerEntry, ownerPlacements[pair], ownerLocals[pair]);
                }

                RelinkLivePairs(pairCount);
                RelinkAllCatalogPrograms();

                if (savedResidentEntry >= 0)
                    RestoreResidentProgram(savedResidentEntry, savedResidentPlacement);
            }

            nextProgramId = savedNextProgramId;
            activeProgramId = savedActiveProgramId;
            activeProgramStartByteAddress = savedActiveStart;
            activeProgramEndByteAddress = savedActiveEnd;
            ClearPending();
        }

        private int GetPlacementCount(Entry entry)
        {
            if (vifId == 0)
                return entry.NativeProgramsVu0?.Count ?? 0;
            return entry.NativePrograms?.Count ?? 0;
        }

        private int[] GetPlacementPairIndices(Entry entry, int placementIndex)
        {
            if (vifId == 0)
                return entry.NativeProgramsVu0![placementIndex].PairIndices;
            return entry.NativePrograms![placementIndex].PairIndices;
        }

        private void FindResidentProgram(out int entryIndex, out int placementIndex)
        {
            entryIndex = -1;
            placementIndex = -1;

            for (int e = 0; e < entries.Count; e++)
            {
                Entry entry = entries[e];
                if (vifId == 0)
                {
                    if (residentProgramVu0 == null || entry.NativeProgramsVu0 == null)
                        continue;
                    for (int p = 0; p < entry.NativeProgramsVu0.Count; p++)
                    {
                        if (ReferenceEquals(entry.NativeProgramsVu0[p], residentProgramVu0))
                        {
                            entryIndex = e;
                            placementIndex = p;
                            return;
                        }
                    }
                }
                else
                {
                    if (residentProgram == null || entry.NativePrograms == null)
                        continue;
                    for (int p = 0; p < entry.NativePrograms.Count; p++)
                    {
                        if (ReferenceEquals(entry.NativePrograms[p], residentProgram))
                        {
                            entryIndex = e;
                            placementIndex = p;
                            return;
                        }
                    }
                }
            }
        }

        private void FindLivePairOwner(int pairIndex, out int entryIndex, out int placementIndex, out int localIndex)
        {
            entryIndex = -1;
            placementIndex = -1;
            localIndex = -1;

            bool published;
            IntPtr liveBlock;
            if (vifId == 0)
            {
                published = Vif.instance.vu0CdChainMode && nativeVu0 != null &&
                    PX86.PS2Emulator.VU.VU0.VU0_JITx86.Initialized &&
                    PX86.PS2Emulator.VU.VU0.VU0_JITx86.IsPublished(pairIndex);
                liveBlock = published ? nativeVu0!.VU_CD_ICache[pairIndex].x86DelegatePtr : IntPtr.Zero;
            }
            else
            {
                published = Vif.instance.vu1CdMode && nativeVu != null &&
                    PX86.PS2Emulator.VU.VU1.VU1_JITx86.Initialized &&
                    PX86.PS2Emulator.VU.VU1.VU1_JITx86.IsPublished(pairIndex);
                liveBlock = published ? nativeVu!.VU_CD_ICache[pairIndex].x86DelegatePtr : IntPtr.Zero;
            }

            if (!published)
                return;

            for (int e = 0; e < entries.Count; e++)
            {
                Entry entry = entries[e];
                int placementCount = GetPlacementCount(entry);
                for (int p = 0; p < placementCount; p++)
                {
                    if (vifId == 0)
                    {
                        NativeProgramVu0 program = entry.NativeProgramsVu0![p];
                        for (int local = 0; local < program.PairIndices.Length; local++)
                        {
                            if (program.PairIndices[local] == pairIndex && program.Pairs[local].x86DelegatePtr == liveBlock)
                            {
                                entryIndex = e;
                                placementIndex = p;
                                localIndex = local;
                                return;
                            }
                        }
                    }
                    else
                    {
                        NativeProgram program = entry.NativePrograms![p];
                        for (int local = 0; local < program.PairIndices.Length; local++)
                        {
                            if (program.PairIndices[local] == pairIndex && program.Pairs[local].x86DelegatePtr == liveBlock)
                            {
                                entryIndex = e;
                                placementIndex = p;
                                localIndex = local;
                                return;
                            }
                        }
                    }
                }
            }

            // Published, but not owned by a catalog program. This can only happen
            // after loading one of the older bitmap-only state formats.
            entryIndex = -2;
        }

        private void RebuildSavedPlacement(Entry entry, uint[] words, int[] pairIndices)
        {
            if (words.Length == 0)
                return;

            ClearPending();
            uint[] code = vifId == 0 ? nativeVu0!.CodeMem : nativeVu!.CodeMem;
            uint[] original = new uint[words.Length];
            bool[] originalDecoded = new bool[pairIndices.Length];

            for (int i = 0; i < pairIndices.Length; i++)
            {
                int pair = pairIndices[i];
                int w0 = pair << 1;
                int w1 = w0 + 1;

                original[i * 2] = code[w0];
                original[i * 2 + 1] = code[w1];
                ulong originalPair = (ulong)code[w0] | ((ulong)code[w1] << 32);
                originalDecoded[i] = vifId == 0
                    ? nativeVu0!.VU_ICache[pair].Valid && nativeVu0.VU_ICache[pair].u64 == originalPair
                    : nativeVu!.VU_ICache[pair].Valid && nativeVu.VU_ICache[pair].u64 == originalPair;
                code[w0] = words[i * 2];
                code[w1] = words[i * 2 + 1];

                touched[w0] = true;
                touched[w1] = true;
                touchedIndices[i * 2] = w0;
                touchedIndices[i * 2 + 1] = w1;
                uploadedWords[w0] = words[i * 2];
                uploadedWords[w1] = words[i * 2 + 1];

                if (vifId == 0)
                    nativeVu0!.VU_ICache[pair].Valid = false;
                else
                    nativeVu!.VU_ICache[pair].Valid = false;
            }

            touchedCount = words.Length;
            pendingStartWordIndex = (uint)touchedIndices[0];
            pendingEndWordIndex = (uint)touchedIndices[words.Length - 1];

            if (vifId == 0)
                PublishNativeVu0(entry);
            else
                PublishNative(entry);

            for (int i = 0; i < pairIndices.Length; i++)
            {
                int pair = pairIndices[i];
                int w0 = pair << 1;
                int w1 = w0 + 1;
                code[w0] = original[i * 2];
                code[w1] = original[i * 2 + 1];

                // Restore the original interpreter cache coverage after staging.
                // A decoded entry is reconstructed against architectural code RAM,
                // never retained from the temporarily compiled program image.
                if (vifId == 0)
                {
                    if (originalDecoded[i])
                        nativeVu0!.VU_ICache[pair] = nativeVu0.DecodeCyclePair(pair);
                    else
                        nativeVu0!.VU_ICache[pair].Valid = false;
                }
                else
                {
                    if (originalDecoded[i])
                        nativeVu!.VU_ICache[pair] = nativeVu.DecodeCyclePair(pair);
                    else
                        nativeVu!.VU_ICache[pair].Valid = false;
                }
            }

            ClearPending();
        }

        private void InvalidateAllLivePairs(int pairCount)
        {
            if (vifId == 0)
            {
                for (int pair = 0; pair < pairCount; pair++)
                    PX86.PS2Emulator.VU.VU0.VU0_JITx86.InvalidatePair(pair);
            }
            else
            {
                for (int pair = 0; pair < pairCount; pair++)
                    PX86.PS2Emulator.VU.VU1.VU1_JITx86.InvalidatePair(pair);
            }
        }

        private void CompileAnonymousLivePair(int pairIndex)
        {
            if (vifId == 0)
                PX86.PS2Emulator.VU.VU0.VU0_JITx86.CompilePair(pairIndex, ref nativeVu0!.VU_CD_ICache[pairIndex], out _);
            else
                PX86.PS2Emulator.VU.VU1.VU1_JITx86.CompilePair(pairIndex, ref nativeVu!.VU_CD_ICache[pairIndex], out _);
        }

        private void CopyCatalogPairToLive(int pairIndex, int entryIndex, int placementIndex, int localIndex)
        {
            Entry entry = entries[entryIndex];
            if (vifId == 0)
            {
                NativeProgramVu0 program = entry.NativeProgramsVu0![placementIndex];
                nativeVu0!.VU_CD_ICache[pairIndex] = program.Pairs[localIndex];
            }
            else
            {
                NativeProgram program = entry.NativePrograms![placementIndex];
                nativeVu!.VU_CD_ICache[pairIndex] = program.Pairs[localIndex];
            }
        }

        // Every pair's cached straight-line link is set exactly as publishing sets it:
        // the successor's linear entry unless this pair can branch, its stop block
        // when the successor is unpublished.
        private void RelinkLivePairs(int pairCount)
        {
            if (vifId == 0)
            {
                for (int pair = 0; pair < pairCount; pair++)
                    PX86.PS2Emulator.VU.VU0.VU0_JITx86.RelinkPredecessor(pair);
            }
            else
            {
                for (int pair = 0; pair < pairCount; pair++)
                    PX86.PS2Emulator.VU.VU1.VU1_JITx86.RelinkPredecessor(pair);
            }
        }

        private void RelinkAllCatalogPrograms()
        {
            for (int e = 0; e < entries.Count; e++)
            {
                Entry entry = entries[e];
                if (vifId == 0)
                {
                    if (entry.NativeProgramsVu0 == null)
                        continue;
                    for (int p = 0; p < entry.NativeProgramsVu0.Count; p++)
                    {
                        NativeProgramVu0 program = entry.NativeProgramsVu0[p];
                        PX86.PS2Emulator.VU.VU0.VU0_JITx86.RelinkExternal(program.Pairs, program.PairIndices, program.ExternalLinks);
                    }
                }
                else
                {
                    if (entry.NativePrograms == null)
                        continue;
                    for (int p = 0; p < entry.NativePrograms.Count; p++)
                    {
                        NativeProgram program = entry.NativePrograms[p];
                        PX86.PS2Emulator.VU.VU1.VU1_JITx86.RelinkExternal(program.Pairs, program.PairIndices, program.ExternalLinks);
                    }
                }
            }
        }

        private void RestoreResidentProgram(int entryIndex, int placementIndex)
        {
            Entry entry = entries[entryIndex];
            if (vifId == 0)
                residentProgramVu0 = entry.NativeProgramsVu0![placementIndex];
            else
                residentProgram = entry.NativePrograms![placementIndex];
        }

        private static void WriteStateUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadStateUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        private static void WriteStateUInt64(byte[] data, ref int offset, ulong value)
        {
            WriteStateUInt32(data, ref offset, (uint)value);
            WriteStateUInt32(data, ref offset, (uint)(value >> 32));
        }

        private static ulong ReadStateUInt64(byte[] data, ref int offset)
        {
            ulong lo = ReadStateUInt32(data, ref offset);
            ulong hi = ReadStateUInt32(data, ref offset);
            return lo | (hi << 32);
        }

        private static void WriteStateInt32(byte[] data, ref int offset, int value) =>
            WriteStateUInt32(data, ref offset, unchecked((uint)value));

        private static int ReadStateInt32(byte[] data, ref int offset) =>
            unchecked((int)ReadStateUInt32(data, ref offset));
    }

}
