using System.Buffers.Binary;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class CP
    {
        public static int WriteFifo(uint value, int bits)
        {
            int bytes = bits / 8;
            // Complete gather bursts are the only points where guest main RAM
            // is written. Most GX stores are 32-bit words; stage those with
            // four direct writes rather than four per-byte loop iterations.
            uint address = RAM.HW_REGS[PI.FIFO_WRITE];
            if (GatherCount + bytes >= 32 && address > RAM.SIZE_MAIN_RAM - 32)
            {
                LastError = $"GX write gather addresses an unimplemented memory bank: 0x{address:X8}.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            if (bits == 32 && GatherCount <= 28)
            {
                // The FIFO is guest-byte-ordered. One aligned host store
                // replaces four managed array stores for each normal STW to
                // the GX port, including the 8th STW that closes a burst.
                fixed (byte* gather = RAM.GX_WRITE_GATHER)
                {
                    uint* output = (uint*)(gather + GatherCount);
                    *output = BinaryPrimitives.ReverseEndianness(value);
                }
                GatherCount += 4;
                if (GatherCount == 32) CommitFifoBurst(address);
                return 0;
            }

            // Mixed-width stores may straddle a 32-byte gather boundary.
            // Retain the byte-accurate path for those cases and for 8/16 bits.
            for (int part = bytes - 1; part >= 0; part--)
            {
                RAM.GX_WRITE_GATHER[GatherCount++] = (byte)(value >> (part * 8));
                if (GatherCount == 32)
                {
                    CommitFifoBurst(address);
                    address = RAM.HW_REGS[PI.FIFO_WRITE];
                }
            }
            return 0;
        }

        private static void CommitFifoBurst(uint address)
        {
            int word = (int)(address >> 2);
            RAM.ResolveGpuWrites(address, 32);
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(address, 32, true);
            // Commit the eight guest FIFO words as packed numeric uints.
            // No per-byte readback: the gather buffer already contains all
            // 32 bytes in guest order, including mixed-width store bursts.
            fixed (byte* gather = RAM.GX_WRITE_GATHER)
            {
                BinaryPrimitives.ReverseEndianness(new ReadOnlySpan<uint>(gather, 8),
                    new Span<uint>(RAM.MAIN_RAM + word, 8));
            }
            RAM.MarkGXMainRamWrite(address, 32);
            if (HWController.Gekko.runState->ReservationValid &&
                HWController.Gekko.runState->ReservationAddress == address)
                HWController.Gekko.runState->ClearReservation();
            RAM.HW_REGS[PI.FIFO_WRITE] = address == RAM.HW_REGS[PI.FIFO_END] ? RAM.HW_REGS[PI.FIFO_BASE] : address + 32;
            GatherCount = 0;

            uint control = RAM.HW_REGS[STATUS_CONTROL] & 0x3F;
            if ((control & 16) == 0)
            {
                // Keep status and the independently clearable PI latch coherent
                // even while CP FIFO writes are disabled.
                ReadStatus();
                return;
            }

            uint before = RAM.HW_REGS[FIFO_DISTANCE];
            uint write = RAM.HW_REGS[FIFO_WRITE];
            RAM.HW_REGS[FIFO_WRITE] = write == RAM.HW_REGS[FIFO_END] ? RAM.HW_REGS[FIFO_BASE] : write + 32;
            uint after = (before + 32) & 0x03FFFFE0;
            RAM.HW_REGS[FIFO_DISTANCE] = after;
            IssuedFifoBursts++;
            if ((control & 1) != 0)
            {
                RAM.HW_REGS[PI.FIFO_BASE] = RAM.HW_REGS[FIFO_BASE];
                RAM.HW_REGS[PI.FIFO_END] = RAM.HW_REGS[FIFO_END];
                RAM.HW_REGS[PI.FIFO_WRITE] = RAM.HW_REGS[FIFO_WRITE];
            }

            // The distance changes on every burst; CP status does not. Update
            // only when crossing a watermark or the empty/full boundary.
            // Preserve the externally clearable PI interrupt latch: if it was
            // cleared independently, the active CP level must be reasserted.
            uint high = RAM.HW_REGS[HIGH_WATERMARK];
            uint low = RAM.HW_REGS[LOW_WATERMARK];
            uint status = RAM.HW_REGS[STATUS_CONTROL] >> 16;
            bool request = (control & 1) != 0 &&
                (((status & 3) & (control >> 2)) != 0 ||
                 ((status & 16) != 0 && (control & 32) != 0));
            bool latched = (RAM.HW_REGS[PI.INTSR] & (1u << (int)PI.IRQ.CP)) != 0;
            if ((before > high) != (after > high) ||
                (before < low) != (after < low) ||
                (before == 0) != (after == 0) || request != latched)
                ReadStatus();
            ComputeFastBursts();
        }

        // FastBursts: how many following bursts the Gekko JIT may commit
        // natively. Such a commit only copies the 32 bytes to the write
        // pointer, stamps the page and advances the CP/PI write pointers and
        // the distance, so the count covers only bursts for which this code
        // would do nothing else: the CP FIFO linked to the PI (both write
        // pointers equal), no wrap at the FIFO end, one plain RAM page (no
        // compiled code or pending EFB copy), no watermark or empty crossing,
        // the CP interrupt latch already matching, no reservation. Anything
        // that changes those conditions (CP/PI/MMIO writes, CP consumption,
        // page marking) zeroes it; the next commit lands here and recounts.
        internal static void DisableFastBursts() => NativeFifo[0] = 0;
        internal static void ComputeFastBursts()
        {
            NativeFifo[0] = 0;
            uint control = RAM.HW_REGS[STATUS_CONTROL] & 0x3F;
            uint write = RAM.HW_REGS[FIFO_WRITE];
            if ((control & 0x11) != 0x11 ||
                RAM.HW_REGS[PI.FIFO_WRITE] != write || (write & 31) != 0 ||
                HWController.Gekko.runState->ReservationValid)
                return;
            uint end = RAM.HW_REGS[FIFO_END], distance = RAM.HW_REGS[FIFO_DISTANCE];
            uint high = RAM.HW_REGS[HIGH_WATERMARK], low = RAM.HW_REGS[LOW_WATERMARK];
            if (distance == 0 || end <= write || write > RAM.SIZE_MAIN_RAM - 32) return;
            uint status = RAM.HW_REGS[STATUS_CONTROL] >> 16;
            bool request = (((status & 3) & (control >> 2)) != 0 || ((status & 16) != 0 && (control & 32) != 0));
            bool latched = (RAM.HW_REGS[PI.INTSR] & (1u << (int)PI.IRQ.CP)) != 0;
            if (request != latched || !HWController.Gekko.tlb.PlainRamPage(write >> 12)) return;
            ulong bursts = (end - write) / 32;                               // the commit at END wraps
            bursts = Math.Min(bursts, (0x1000 - (write & 0xFFF)) / 32);      // this page only
            if (high >= distance) bursts = Math.Min(bursts, (high - distance) / 32);
            if (low > distance) bursts = Math.Min(bursts, (low - distance - 1) / 32);
            bursts = Math.Min(bursts, (0x03FFFFE0 - distance) / 32);
            NativeFifo[0] = bursts;
        }

        public static int Advance(ulong endBurst = ulong.MaxValue)
        {
            if ((RAM.HW_REGS[STATUS_CONTROL] & 1) == 0 ||
                (RAM.HW_REGS[FIFO_DISTANCE] == 0 && ReadPosition == 32 && ListRemaining == 0))
                return 0;
            // Consumption lowers the distance and may change the status:
            // count the native commits again for the new state.
            int result = Consume(endBurst);
            ComputeFastBursts();
            return result;
        }

        // Display lists go through in long pieces: vertex runs and adjacent primitives stay whole.
        private const uint CommandBytes = 4096;
        private static readonly byte* commandBytes = (byte*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc(CommandBytes, 64);
        private static int Consume(ulong endBurst)
        {
            // Temporary endian conversion for the FIFO/display-list bus. The guest
            // data remains in MAIN_RAM; this is not a second persistent backing.
            byte* list = commandBytes;
            while ((RAM.HW_REGS[STATUS_CONTROL] & 1) != 0)
            {
                if (ListRemaining != 0)
                {
                    int word = (int)(ListAddress >> 2);
                    int length = (int)Math.Min(ListRemaining, CommandBytes);
                    RAM.ResolveGpuWrites(ListAddress, (uint)length);
                    if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(ListAddress, (uint)length, false);
                    BinaryPrimitives.ReverseEndianness(new Span<uint>(RAM.MAIN_RAM + word, length / 4),
                        new Span<uint>(list, length / 4));
                    int position = 0;
                    while (position < length)
                    {
                        int listResult = Decode(list + position, length - position, out int listConsumed, true);
                        if (listResult < 0)
                        {
                            // Keep the failing 32-byte bus burst visible to the
                            // debugger, as with the FIFO's single-burst path.
                            int completed = Math.Max(position, position + listConsumed - 1) & ~31;
                            ListAddress += (uint)completed;
                            ListRemaining -= (uint)completed;
                            return listResult;
                        }
                        position += listConsumed;
                        // An EFB copy can overwrite unread list data. Decode
                        // stops at that command; retain the current 32-byte bus
                        // burst and refresh only subsequent, unconsumed bursts.
                        int refresh = (position + 31) & ~31;
                        if (refresh < length)
                        {
                            RAM.ResolveGpuWrites(ListAddress + (uint)refresh, (uint)(length - refresh));
                            BinaryPrimitives.ReverseEndianness(new Span<uint>(RAM.MAIN_RAM + word + refresh / 4, (length - refresh) / 4),
                                new Span<uint>(list + refresh, (length - refresh) / 4));
                        }
                    }
                    ListAddress += (uint)length;
                    ListRemaining -= (uint)length;
                    if (ListRemaining == 0 && Packet.Command != Command.Opcode)
                    {
                        LastError = "GX display list ends inside a command payload.";
                        return Gekko.Gekko.HardwareUnavailable;
                    }
                    continue;
                }
                if (ReadPosition == 32)
                {
                    if (ConsumedFifoBursts >= endBurst) break;
                    uint address = RAM.HW_REGS[FIFO_READ];
                    if (RAM.HW_REGS[FIFO_DISTANCE] == 0 ||
                        ((RAM.HW_REGS[STATUS_CONTROL] & 2) != 0 && address == RAM.HW_REGS[FIFO_BREAKPOINT]))
                        break;
                    if (address > RAM.SIZE_MAIN_RAM - 32)
                    {
                        LastError = $"CP FIFO addresses an unimplemented memory bank: 0x{address:X8}.";
                        return Gekko.Gekko.HardwareUnavailable;
                    }
                    // Decode the available contiguous bus span in one pass.
                    // Stop before ring wrap, the breakpoint or the caller's
                    // burst deadline. This lets complete records and adjacent
                    // primitives stay together across 32-byte bus boundaries.
                    uint bytes = Math.Min(RAM.HW_REGS[FIFO_DISTANCE], 1024u);
                    bytes = (uint)Math.Min(bytes, Math.Min(endBurst - ConsumedFifoBursts, 32UL) * 32);
                    bytes = Math.Min(bytes, RAM.SIZE_MAIN_RAM - address);
                    uint end = RAM.HW_REGS[FIFO_END];
                    if (address <= end) bytes = Math.Min(bytes, end - address + 32);
                    uint breakpoint = RAM.HW_REGS[FIFO_BREAKPOINT];
                    if ((RAM.HW_REGS[STATUS_CONTROL] & 2) != 0 && breakpoint > address)
                        bytes = Math.Min(bytes, breakpoint - address);
                    int length = (int)bytes;
                    RAM.ResolveGpuWrites(address, bytes);
                    if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(address, bytes, false);
                    BinaryPrimitives.ReverseEndianness(new Span<uint>(RAM.MAIN_RAM + (int)(address >> 2), length / 4),
                        new Span<uint>(list, length / 4));
                    int batchResult = Decode(list, length, out int batchConsumed);
                    // Decode stops at a list call or EFB copy. Only the current
                    // 32-byte burst was fetched architecturally; retain that
                    // burst and refresh later RAM after the side effect. The
                    // same rule preserves the failing burst for the debugger.
                    int fetched = Math.Max(1, (batchConsumed + 31) / 32);
                    uint next = address + (uint)fetched * 32;
                    RAM.HW_REGS[FIFO_READ] = next == end + 32 ? RAM.HW_REGS[FIFO_BASE] : next;
                    RAM.HW_REGS[FIFO_DISTANCE] -= (uint)fetched * 32;
                    ConsumedFifoBursts += (uint)fetched;
                    ReadPosition = (uint)(batchConsumed - (fetched - 1) * 32);
                    fixed (byte* fifo = RAM.GX_READ_FIFO)
                        Buffer.MemoryCopy(list + (fetched - 1) * 32, fifo, 32, 32);
                    if (batchResult < 0) return batchResult;
                    continue;
                }
                int result;
                int consumed;
                fixed (byte* fifo = RAM.GX_READ_FIFO)
                    result = Decode(fifo + (int)ReadPosition, 32 - (int)ReadPosition, out consumed);
                ReadPosition += (uint)consumed;
                if (result < 0) return result;
            }
            ReadStatus();
            return 0;
        }
    }
}
