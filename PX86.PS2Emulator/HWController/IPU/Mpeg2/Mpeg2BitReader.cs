using PX86;
using System;

namespace PX86.PS2Emulator.HWController.Mpeg2
{
    // MSB-first bitstream reader for the IPU MPEG2 decoder.
    //
    // The IPU consumes its input FIFO as a continuous big-endian bitstream: within a
    // 128-bit qword the most-significant 32-bit word comes first, and within each word
    // the most-significant bit comes first (this matches the order the FIFO previously
    // shifted bits in). We stage incoming qwords as raw bytes and walk them with a
    // (byte, bit) cursor so variable-length VLC peek/skip is exact and cheap.
    //
    // Refill is pull-based: when the reader runs out of buffered bytes it asks the host
    // for the next input qword via the supplied delegate. If none is available the read
    // underflows (Underflowed = true) and the decoder must suspend until the EE DMAs
    // more data into the FIFO — exactly the hardware "FIFO empty mid-decode" behaviour.
    internal sealed unsafe partial class Mpeg2BitReader
    {
        public delegate bool PullQword(out ulong lo, out ulong hi);

        private readonly PullQword pull;
        private readonly IPUState* s;

        private int bufferStart { get => s->ReaderBufferStart; set => s->ReaderBufferStart = value; }
        private int bufferBase { get => s->ReaderBufferBase; set => s->ReaderBufferBase = value; }
        private int bufferCount { get => s->ReaderBufferCount; set => s->ReaderBufferCount = value; }
        private int byteHead { get => s->ReaderByteHead; set => s->ReaderByteHead = value; }
        private int bitInByte { get => s->ReaderBitInByte; set => s->ReaderBitInByte = value; }
        private long bitsConsumed { get => s->ReaderBitsConsumed; set => s->ReaderBitsConsumed = value; }
        private long hardwareBitsConsumed { get => s->ReaderHardwareBitsConsumed; set => s->ReaderHardwareBitsConsumed = value; }
        private bool checkpointUnderflow { get => s->ReaderCheckpointUnderflow != 0; set => s->ReaderCheckpointUnderflow = value ? (byte)1 : (byte)0; }
        private bool underflowed { get => s->ReaderUnderflowed != 0; set => s->ReaderUnderflowed = value ? (byte)1 : (byte)0; }
        private bool startCodeScanActive { get => s->ReaderStartCodeScanActive != 0; set => s->ReaderStartCodeScanActive = value ? (byte)1 : (byte)0; }
        private bool pinned { get => s->ReaderPinned != 0; set => s->ReaderPinned = value ? (byte)1 : (byte)0; }
        private int cpByteHead { get => s->ReaderCpByteHead; set => s->ReaderCpByteHead = value; }
        private int cpBitInByte { get => s->ReaderCpBitInByte; set => s->ReaderCpBitInByte = value; }
        private long cpBitsConsumed { get => s->ReaderCpBitsConsumed; set => s->ReaderCpBitsConsumed = value; }
        private bool cpUnderflowed { get => s->ReaderCpUnderflowed != 0; set => s->ReaderCpUnderflowed = value ? (byte)1 : (byte)0; }

        private int BufferEnd => bufferBase + bufferCount;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private byte GetBufferedByte(int logicalIndex)
        {
            int relative = logicalIndex - bufferBase;
            if ((uint)relative >= (uint)bufferCount)
                return 0;
            return s->ReaderBytes[(bufferStart + relative) & (IPUState.ReaderCapacity - 1)];
        }

        private bool EnsureAppendCapacity(int additional)
        {
            if (additional <= IPUState.ReaderCapacity - bufferCount)
                return true;

            if (!pinned)
                DropConsumedBytes();

            if (additional <= IPUState.ReaderCapacity - bufferCount)
                return true;

            // A pinned retry window may not be discarded. A single IPU command should
            // never require more than the fixed replay window; treat exhaustion exactly
            // like input underflow rather than allocating/moving host storage.
            Underflowed = true;
            if (pinned) checkpointUnderflow = true;
            return false;
        }

        private void DropConsumedBytes()
        {
            int consumed = byteHead - bufferBase;
            if (consumed <= 0)
                return;

            int drop = Math.Min(consumed, bufferCount);
            bufferStart = (bufferStart + drop) & (IPUState.ReaderCapacity - 1);
            bufferBase += drop;
            bufferCount -= drop;
        }

        public Mpeg2BitReader(IPUState* state, PullQword pull)
        {
            s = state;
            this.pull = pull;
        }

        // The 32-bit window at the DEVICE cursor (what IPU_CMD/TOP show for a non-FDEC/VDEC
        // read). Register peeks may fill FP, but must neither discard retry bytes nor
        // change the cursor/status of a suspended software decode.
        public bool TryReadHardwareWindow(out uint value)
        {
            int savedHead = byteHead, savedBit = bitInByte;
            bool savedPinned = pinned, savedFailure = checkpointUnderflow, savedUnderflow = underflowed;
            byteHead = (int)(hardwareBitsConsumed >> 3);
            bitInByte = (int)(hardwareBitsConsumed & 7);
            pinned = true;
            checkpointUnderflow = false;
            bool available = HasBits(32);
            value = available ? PeekBits(32) : 0;
            byteHead = savedHead;
            bitInByte = savedBit;
            pinned = savedPinned;
            checkpointUnderflow = savedFailure;
            underflowed = savedUnderflow;
            return available;
        }

        public bool Underflowed
        {
            get => underflowed || (pinned && checkpointUnderflow);
            private set => underflowed = value;
        }

        // The IPU BP register is the low 7 bits of the device cursor (position within the
        // current 128-bit qword).
        public uint BitPointer => (uint)(hardwareBitsConsumed & 0x7F);

        // IPU_BP.FP (bits 16-17): the number of quadwords the reader has pulled from the input
        // FIFO into its decode window but not yet consumed (hardware 0-2). The game reads this
        // together with BP and IFC to know how much bitstream is still buffered when tracking
        // its stream position — omitting it makes the game over-count consumed bits.
        public uint FifoPointer
        {
            get
            {
                int qw = BufferedQwords;
                return (uint)(qw > 2 ? 2 : qw);
            }
        }

        // Only the unread device window contributes to FP. A checkpoint can retain
        // older bytes for replay without putting them back into the hardware FIFO.
        public int BufferedQwords
        {
            get
            {
                long qwords = ((long)BufferEnd + 15) / 16 - hardwareBitsConsumed / 128;
                return (int)Math.Max(0, qwords);
            }
        }

        public void Reset()
        {
            bufferStart = 0;
            bufferBase = 0;
            bufferCount = 0;
            byteHead = 0;
            bitInByte = 0;
            bitsConsumed = 0;
            hardwareBitsConsumed = 0;
            checkpointUnderflow = false;
            startCodeScanActive = false;
            Underflowed = false;
            pinned = false;
        }

        public void SeekToBit(int bits)
        {
            byteHead = bits >> 3;
            bitInByte = bits & 7;
            bitsConsumed = bits;
            hardwareBitsConsumed = bits;
        }

        // True if `count` bits can be supplied right now (pulling more qwords from the FIFO
        // as needed). Does not consume. Clears a stale Underflowed once data is available.
        public bool HasBits(int count)
        {
            bool ok = EnsureBits(count);
            if (ok) Underflowed = false;
            return ok;
        }

        // --- FIFO-underflow stall checkpointing ---
        public void Checkpoint()
        {
            DropConsumedBytes();
            cpUnderflowed = Underflowed;
            cpByteHead = byteHead;
            cpBitInByte = bitInByte;
            cpBitsConsumed = bitsConsumed;
            pinned = true;
            checkpointUnderflow = false;
            Underflowed = false;
        }

        // Undo everything consumed since Checkpoint (used when a command underflows the
        // FIFO and must be retried after the EE feeds more data).
        public void RollbackForRetry()
        {
            byteHead = cpByteHead;
            bitInByte = cpBitInByte;
            bitsConsumed = cpBitsConsumed;
            // Replay retained bytes internally, without undoing consumption already
            // observed by DMA/BP. SkipBits advances the hardware cursor only past its
            // previous high-water mark, so replay cannot consume those bytes twice.
            Underflowed = cpUnderflowed;
            pinned = false;
            checkpointUnderflow = false;
        }

        // Accept the consumption since Checkpoint (command completed successfully).
        public void AcceptCheckpoint()
        {
            pinned = false;
            checkpointUnderflow = false;
            DropConsumedBytes();
        }

        public void BeginCommand()
        {
            byteHead = (int)(hardwareBitsConsumed >> 3);
            bitInByte = (int)(hardwareBitsConsumed & 7);
            bitsConsumed = hardwareBitsConsumed;
            pinned = checkpointUnderflow = underflowed = startCodeScanActive = false;
            DropConsumedBytes();
        }

        private bool AppendQword(ulong lo, ulong hi)
        {
            // A DMA'd qword maps the first bitstream byte (lowest memory address) to the
            // low byte of `lo`; the IPU then consumes the stream first-byte-first and
            // MSB-first within each byte. So the byte stream is lo[0..7] then hi[0..7],
            // each taken from the least-significant byte upward. (Verified: an MPEG
            // start code 00 00 01 lands in lo bytes 0-2 and peeks back as 0x000001.)
            if (!EnsureAppendCapacity(16)) return false;
            int mask = IPUState.ReaderCapacity - 1;
            int physical = bufferStart + bufferCount;
            for (int i = 0; i < 8; i++)
                s->ReaderBytes[(physical + i) & mask] = (byte)(lo >> (i * 8));
            for (int i = 0; i < 8; i++)
                s->ReaderBytes[(physical + 8 + i) & mask] = (byte)(hi >> (i * 8));
            bufferCount += 16;
            return true;
        }

        // Pull one more qword from the FIFO into the byte buffer, compacting away any
        // already-consumed bytes first. Returns false (and sets Underflowed) when the
        // FIFO has no more data to give.
        private bool PullMore()
        {
            // Drop consumed bytes to keep the buffer bounded. byteHead can sit past the
            // end of the buffer after a large SkipBits; drop everything in that case and
            // carry the remaining offset forward. Skip while pinned so an in-flight command
            // can roll its cursor back over bytes it already walked.
            if (!pinned)
            {
                int consumed = byteHead - bufferBase;
                if (consumed > 0 && (consumed >= 4096 || byteHead >= BufferEnd))
                    DropConsumedBytes();
            }

            if (pull(out ulong lo, out ulong hi))
            {
                return AppendQword(lo, hi);
            }

            Underflowed = true;
            return false;
        }

        private bool EnsureBits(int count)
        {
            if (pinned && checkpointUnderflow)
                return false;
            // We need ceil((bitInByte + count)/8) bytes available from byteHead.
            int needBytes = (bitInByte + count + 7) >> 3;
            while (BufferEnd - byteHead < needBytes)
            {
                if (!PullMore())
                {
                    if (pinned) checkpointUnderflow = true;
                    return false;
                }
            }
            // Underflowed is per-operation, not sticky: a later peek (e.g. TOP) that runs
            // the buffer dry must not leave the flag set so a subsequent successful read is
            // misread as a stall. Clearing it on success keeps it reflecting only the most
            // recent read attempt.
            Underflowed = false;
            return true;
        }

        // Peek 1..32 bits without consuming. Returns the zero-extended available bits on
        // underflow (MPEG VLC never legitimately runs off the end of a valid slice).
        public uint PeekBits(int count)
        {
            if (count <= 0) return 0;
            if (!EnsureBits(count))
                return PeekAvailable(count);

            // EnsureBits guarantees the bytes under the cursor are all retained, so gather
            // them straight from the ring: at most 5 bytes for bitInByte + 32 bits.
            int need = (bitInByte + count + 7) >> 3;
            int relative = byteHead - bufferBase;
            if ((uint)relative + (uint)need > (uint)bufferCount)
                return PeekAvailable(count);
            int physical = bufferStart + relative;
            int mask = IPUState.ReaderCapacity - 1;
            ulong acc = 0;
            for (int i = 0; i < need; i++)
                acc = (acc << 8) | s->ReaderBytes[(physical + i) & mask];
            acc >>= need * 8 - bitInByte - count;
            return count == 32 ? (uint)acc : (uint)acc & ((1u << count) - 1u);
        }

        private uint PeekAvailable(int count)
        {
            ulong acc = 0;
            int gathered = 0;
            int idx = byteHead;
            int bib = bitInByte;
            while (gathered < count)
            {
                int take = Math.Min(8 - bib, count - gathered);
                int b = GetBufferedByte(idx);
                int shift = 8 - bib - take;
                int chunk = (b >> shift) & ((1 << take) - 1);
                acc = (acc << take) | (uint)chunk;
                gathered += take;
                bib += take;
                if (bib == 8) { bib = 0; idx++; }
            }
            return (uint)acc;
        }

        public void SkipBitsUnchecked(int count)
        {
            if (count <= 0) return;
            int total = bitInByte + count;
            byteHead += total >> 3;
            bitInByte = total & 7;
            bitsConsumed += count;
            hardwareBitsConsumed = Math.Max(hardwareBitsConsumed, bitsConsumed);
        }

        public void SkipBits(int count)
        {
            if (count <= 0) return;

            int remaining = count;
            while (remaining > 0)
            {
                int step = Math.Min(remaining, 32);
                if (!EnsureBits(step))
                    return;

                int total = bitInByte + step;
                byteHead += total >> 3;
                bitInByte = total & 7;
                bitsConsumed += step;
                hardwareBitsConsumed = Math.Max(hardwareBitsConsumed, bitsConsumed);
                remaining -= step;
            }
        }

        public uint ReadBits(int count)
        {
            if (count <= 0) return 0;

            // Same non-advance-on-underflow rule for reads. PeekBits() returns a
            // best-effort zero-extended value when short; in that case do not consume
            // anything. The caller sees Underflowed and either rolls back/stalls or
            // finishes with ECD according to the command semantics.
            uint v = PeekBits(count);
            if (Underflowed)
                return v;

            SkipBits(count);
            return v;
        }

        public uint ReadBit() => ReadBits(1);

        private void AlignToByte()
        {
            if (bitInByte != 0)
            {
                bitsConsumed += 8 - bitInByte;
                hardwareBitsConsumed = Math.Max(hardwareBitsConsumed, bitsConsumed);
                byteHead++;
                bitInByte = 0;
            }
        }

        public bool FinishBdecStartCodeScan(out bool startCodeDetected, out bool errorCodeDetected)
        {
            startCodeDetected = false;
            errorCodeDetected = false;

            if (!startCodeScanActive)
            {
                if (!HasBits(8)) return false;
                if (PeekBits(8) != 0) return true;
                AlignToByte();
                startCodeScanActive = true;
            }
            for (;;)
            {
                if (!HasBits(24))
                    return false;

                uint window = PeekBits(24);
                if (window == 0)
                {
                    SkipBits(8);
                    continue;
                }

                if (window == 1)
                    startCodeDetected = true;
                else
                    errorCodeDetected = true;
                startCodeScanActive = false;
                return true;
            }
        }
    }
}
