using System.Buffers.Binary;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class DI
    {
        public static int Advance(ulong cycles)
        {
            if (RemainingCycles == 0)
                return 0;
            if (cycles < RemainingCycles)
            {
                RemainingCycles -= cycles;
                return 0;
            }
            RemainingCycles = 0;
            uint failure = 0;
            uint length = 0;
            bool inquiry = false;
            switch (PendingCommand >> 24)
            {
                case 0x12: // Drive inquiry, 32-byte DMA response.
                    if ((RAM.HW_REGS[CONTROL] & 6) != 2 || PendingLength < 32)
                        failure = 0x052400;
                    else
                    {
                        length = 32;
                        inquiry = true;
                    }
                    break;
                case 0xA8: // Read sectors / read disc ID.
                    if (Disc == null)
                        failure = 0x023A00;
                    else if (DriveStatus == 4)
                        failure = 0x020400;
                    else if (DriveStatus == 5 && (PendingCommand & 0x40) == 0)
                        failure = 0x020401;
                    else if ((RAM.HW_REGS[CONTROL] & 6) != 2 || (PendingCommand & 0x00FFFFFF) is not (0 or 0x40))
                        failure = 0x052400;
                    else
                    {
                        length = (PendingCommand & 0x40) != 0 ? 32u : PendingReadLength;
                        if ((PendingCommand & 0x40) != 0)
                            PendingOffset = 0;
                        if ((length & 31) != 0 || length > PendingLength || length == 0)
                            failure = 0x052400;
                        else if (PendingOffset > (ulong)Disc.Length || length > (ulong)Disc.Length - PendingOffset)
                            failure = 0x052100;
                    }
                    break;
                case 0xAB: // Seek; no data transfer.
                    if (Disc == null)
                        failure = 0x023A00;
                    else if (DriveStatus == 4)
                        failure = 0x020400;
                    else if (DriveStatus == 5)
                        failure = 0x020401;
                    else if (PendingOffset >= (ulong)Disc.Length)
                        failure = 0x052100;
                    break;
                case 0xE0: // Request error returns status in the high byte.
                    RAM.HW_REGS[IMMEDIATE] = (DriveStatus << 24) | DriveError;
                    DriveError = 0;
                    break;
                case 0xE3: // Stop the optical motor.
                    DriveStatus = 4;
                    break;
                case 0xE4: // Audio buffer configuration.
                    if ((PendingCommand & 0x00FF0000) != 0)
                    {
                        LastError = "DI streaming audio is not implemented.";
                        RAM.HW_REGS[CONTROL] &= ~1u;
                        return Gekko.Gekko.HardwareUnavailable;
                    }
                    break;
                case 0xE1:
                case 0xE2:
                    LastError = "DI streaming audio is not implemented.";
                    RAM.HW_REGS[CONTROL] &= ~1u;
                    return Gekko.Gekko.HardwareUnavailable;
                default:
                    failure = 0x052000;
                    break;
            }

            if (failure == 0 && length != 0)
            {
                if (PendingAddress >= RAM.SIZE_MAIN_RAM || length > RAM.SIZE_MAIN_RAM - PendingAddress)
                {
                    LastError = $"DI DMA destination 0x{PendingAddress:X8} + 0x{length:X8} is outside main RAM.";
                    RAM.HW_REGS[CONTROL] &= ~1u;
                    return Gekko.Gekko.HardwareUnavailable;
                }
                uint completed = 0;
                try
                {
                    while (completed < length)
                    {
                        int count = (int)Math.Min((uint)transfer.Length, length - completed);
                        Span<byte> bytes = transfer.AsSpan(0, count);
                        if (inquiry)
                        {
                            bytes.Clear();
                            BinaryPrimitives.WriteUInt32BigEndian(bytes, 2);
                            BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], 0x20020402);
                            BinaryPrimitives.WriteUInt32BigEndian(bytes[8..], 0x41000000);
                        }
                        else
                            Disc!.Read((long)(PendingOffset + completed), bytes);
                        uint address = PendingAddress + completed;
                        RAM.ResolveGpuWrites(address, (uint)count);
                        if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(address, (uint)count, true);
                        int first = (int)(address >> 2);
                        for (int i = 0; i < count / 4; i++)
                            RAM.MAIN_RAM[first + i] = BinaryPrimitives.ReadUInt32BigEndian(bytes[(i * 4)..]);
                        RAM.MarkGXMainRamWrite(address, (uint)count);
                        if (HWController.Gekko.runState->ReservationValid &&
                            HWController.Gekko.runState->ReservationAddress >= address &&
                            HWController.Gekko.runState->ReservationAddress < address + count)
                            HWController.Gekko.runState->ClearReservation();
                        completed += (uint)count;
                    }
                    if (!inquiry) DriveStatus = 0;
                }
                catch (IOException)
                {
                    failure = 0x031100;
                }
                RAM.HW_REGS[DMA_ADDRESS] = PendingAddress + completed;
                RAM.HW_REGS[DMA_LENGTH] = PendingLength - completed;
            }
            RAM.HW_REGS[CONTROL] &= ~1u;
            if (failure != 0)
            {
                DriveError = failure;
                RAM.HW_REGS[STATUS] |= 4;
            }
            else
                RAM.HW_REGS[STATUS] |= 0x10;
            if (((RAM.HW_REGS[STATUS] >> 1) & RAM.HW_REGS[STATUS] & 0x2A) != 0 ||
                ((RAM.HW_REGS[COVER] >> 1) & RAM.HW_REGS[COVER] & 2) != 0)
                PI.SetInterrupt(PI.IRQ.DI);
            else
                PI.ClearInterrupt(PI.IRQ.DI);
            return 0;
        }
    }
}
