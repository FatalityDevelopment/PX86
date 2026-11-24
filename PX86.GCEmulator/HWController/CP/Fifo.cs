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
            // Commit the eight guest FIFO words as packed numeric uints.
            // No per-byte readback: the gather buffer already contains all
            // 32 bytes in guest order, including mixed-width store bursts.
            fixed (byte* gather = RAM.GX_WRITE_GATHER)
            {
                BinaryPrimitives.ReverseEndianness(new ReadOnlySpan<uint>(gather, 8),
                    RAM.MAIN_RAM.AsSpan(word, 8));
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
        }

        public static int Advance(ulong endBurst = ulong.MaxValue)
        {
            if ((RAM.HW_REGS[STATUS_CONTROL] & 1) == 0 ||
                (RAM.HW_REGS[FIFO_DISTANCE] == 0 && ReadPosition == 32 && ListRemaining == 0))
                return 0;
            // Temporary endian conversion for the display-list bus. The guest
            // data remains in MAIN_RAM; this is not a second persistent backing.
            byte* list = stackalloc byte[1024];
            while ((RAM.HW_REGS[STATUS_CONTROL] & 1) != 0)
            {
                if (ListRemaining != 0)
                {
                    int word = (int)(ListAddress >> 2);
                    int length = (int)Math.Min(ListRemaining, 1024u);
                    BinaryPrimitives.ReverseEndianness(RAM.MAIN_RAM.AsSpan(word, length / 4),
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
                            BinaryPrimitives.ReverseEndianness(RAM.MAIN_RAM.AsSpan(word + refresh / 4, (length - refresh) / 4),
                                new Span<uint>(list + refresh, (length - refresh) / 4));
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
                    int word = (int)(address >> 2);
                    // MAIN_RAM stores numeric host uints, while CP consumes
                    // guest-order FIFO bytes. Eight packed stores replace
                    // 32 byte-addressed stores without changing FIFO state,
                    // burst ordering, or any guest-visible MMIO side effect.
                    fixed (byte* fifo = RAM.GX_READ_FIFO)
                    {
                        BinaryPrimitives.ReverseEndianness(RAM.MAIN_RAM.AsSpan(word, 8),
                            new Span<uint>(fifo, 8));
                    }
                    ReadPosition = 0;
                    RAM.HW_REGS[FIFO_READ] = address == RAM.HW_REGS[FIFO_END] ? RAM.HW_REGS[FIFO_BASE] : address + 32;
                    RAM.HW_REGS[FIFO_DISTANCE] -= 32;
                    ConsumedFifoBursts++;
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
