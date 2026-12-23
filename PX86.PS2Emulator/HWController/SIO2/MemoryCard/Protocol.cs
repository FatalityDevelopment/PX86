using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal partial class MemoryCard
    {
        public void Process(Sio2 sio2, int port, int commandLength, int dmaBlockSize, Queue<byte> input, Sio2ByteFifo output)
        {
            byte command = input.Count > 0 ? input.Dequeue() : (byte)0x00;

            if (swapped && PX86.PS2Emulator.GS.PS2Vulkan.instance.VBlankStartCount - swappedAt >= 60)
            {
                swapped = false;
                Inserted = defaultInserted;
            }

            if (!Inserted)
                sio2.MarkMemoryCardDisconnected();
            else
                sio2.MarkMemoryCardConnected();

            byte responseByte = Inserted ? (byte)0x00 : (byte)0xFF;
            output.Enqueue(responseByte);
            output.Enqueue(responseByte);

            switch (command)
            {
                case 0x11: // PROBE
                    ReplyProbe(input, output);
                    return;

                case 0x12: // UNK12 / write-delete-end style flush
                    ReplyProbe(input, output);
                    return;

                case 0x21: // START_ERASE
                case 0x22: // START_WRITE
                case 0x23: // START_READ
                    ReplyStartSector(input, output);
                    return;

                case 0x26: // GET_SPECS
                    ReplyGetSpecs(input, output);
                    return;

                case 0x27: // SET_TERMINATOR
                    ReplySetTerminator(input, output);
                    return;

                case 0x28: // GET_TERMINATOR
                    ReplyGetTerminator(input, output);
                    return;

                case 0x42: // WRITE_DATA
                    ReplyWriteData(sio2, input, output);
                    return;

                case 0x43: // READ_DATA
                    ReplyReadData(sio2, input, output);
                    return;

                case 0x52: // PS1_READ
                    ReplyPs1Read(input, output);
                    return;

                case 0x53: // PS1_STATE
                    ReplyPs1State(input, output);
                    return;

                case 0x57: // PS1_WRITE
                    ReplyPs1Write(input, output);
                    return;

                case 0x58: // PS1_POCKETSTATION
                    ReplyPs1Pocketstation(input, output);
                    return;

                case 0x81: // READ/WRITE END
                    ReplyEnd(sio2, input, output);
                    return;

                case 0x82: // ERASE_BLOCK
                    ReplyEraseBlock(sio2, input, output);
                    return;

                case 0xBF: // UNKNOWN_BOOT
                    ReplyUnknownBoot(input, output);
                    return;

                case 0xF3: // AUTH_F3
                    ReplyAuthF3(input, output);
                    return;

                case 0xF7: // AUTH_F7
                    ReplyAuthF7(input, output);
                    return;

                case 0xF0: // AUTH_XOR
                    ReplyAuthXor(input, output);
                    return;

                default:
                    DrainInput(input);
                    output.Enqueue(0xFF);
                    output.Enqueue(terminator);
                    return;
            }
        }

        private void ReplyProbe(Queue<byte> input, Sio2ByteFifo output)
        {
            DrainInput(input);

            if (!Inserted)
            {
                output.Enqueue(0xFF);
                output.Enqueue(0xFF);
                output.Enqueue(0xFF);
                output.Enqueue(0xFF);
                return;
            }

            output.Enqueue(0x2B);
            output.Enqueue(terminator);
        }


        private void ReplyStartSector(Queue<byte> input, Sio2ByteFifo output)
        {
            byte b0 = input.Count > 0 ? input.Dequeue() : (byte)0;
            byte b1 = input.Count > 0 ? input.Dequeue() : (byte)0;
            byte b2 = input.Count > 0 ? input.Dequeue() : (byte)0;
            byte b3 = input.Count > 0 ? input.Dequeue() : (byte)0;
            byte expectedChecksum = input.Count > 0 ? input.Dequeue() : (byte)0;
            byte computedChecksum = (byte)(b0 ^ b1 ^ b2 ^ b3);

            currentSector = (uint)(b0 | (b1 << 8) | (b2 << 16) | (b3 << 24));
            sectorOffset = 0;

            // Diagnostic: record every START sector to a file so a self-run can
            // see whether mcman advances past the superblock (page 0) into the FAT
            // (~page 16) / root dir (page 82) / save clusters (>= 84).
            /*
            if (seekLogCount < 4000)
            {
                try
                {
                    File.AppendAllText("dumps/mc_seek.txt", $"card={cardIndex} START page={currentSector} cluster={currentSector / 2} rel={(long)(currentSector / 2) - 41}\n");
                }
                catch { }
                seekLogCount++;
            }

            if (expectedChecksum != computedChecksum)
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] sector checksum mismatch expected=0x{expectedChecksum:X2} actual=0x{computedChecksum:X2} sector=0x{currentSector:X8}");
            */
            DrainInput(input);

            // ps2tek: Start Erase/Write/Read replies with five dummy bytes, then 2B + terminator.
            AppendZeros(output, 5);
            output.Enqueue(0x2B);
            output.Enqueue(terminator);
        }


        private void ReplyGetSpecs(Queue<byte> input, Sio2ByteFifo output)
        {
            // 26h Get Specs:
            // 2B 00 02 10 00 00 40 00 00 52 + Terminator for standard 8MB card.
            DrainInput(input);

            output.Enqueue(0x2B);
            output.Enqueue(0x00);
            output.Enqueue(0x02);
            output.Enqueue(0x10);
            output.Enqueue(0x00);
            output.Enqueue(0x00);
            output.Enqueue(0x40);
            output.Enqueue(0x00);
            output.Enqueue(0x00);
            output.Enqueue(0x52);
            output.Enqueue(terminator);
        }

        private void ReplySetTerminator(Queue<byte> input, Sio2ByteFifo output)
        {
            terminator = input.Count > 0 ? input.Dequeue() : terminator;

            DrainInput(input);

            output.Enqueue(0x00);
            output.Enqueue(0x2B);
            output.Enqueue(terminator);
        }


        private void ReplyGetTerminator(Queue<byte> input, Sio2ByteFifo output)
        {
            DrainInput(input);
            output.Enqueue(0x2B);
            output.Enqueue(terminator);
            output.Enqueue(terminator);
        }


        private void ReplyWriteData(Sio2 sio2, Queue<byte> input, Sio2ByteFifo output)
        {
            int writeSize = input.Count > 0 ? input.Dequeue() : 128;
            writeSize &= 0xFF;
            long address = (long)currentSector * PageSizeWithEcc + sectorOffset;
            Span<byte> data = stackalloc byte[writeSize];
            byte xor = 0;
            for (int i = 0; i < writeSize; i++)
            {
                byte value = input.Count > 0 ? input.Dequeue() : (byte)0xFF;
                data[i] = value;
                xor ^= value;
            }
            if (!Inserted || address < 0 || address + writeSize > RawCardSize)
            {
                ReplyStorageFailure(sio2, input, output, writeSize + 4);
                return;
            }
            if (!WriteCardBytes((int)address, data))
            {
                ReplyStorageFailure(sio2, input, output, writeSize + 4);
                return;
            }
            output.Enqueue(0x00);
            output.Enqueue(0x2B);
            AppendZeros(output, writeSize);
            output.Enqueue(xor);
            output.Enqueue(terminator);

            DrainInput(input);
            AdvanceBy(writeSize);
            if (writeSize != 0)
            {
                MarkDirty();
                if (backingIsDirectory) sio2.ScheduleMemoryCardDirectoryFlush(cardIndex);
            }
        }


        private void ReplyReadData(Sio2 sio2, Queue<byte> input, Sio2ByteFifo output)
        {
            int readSize = input.Count > 0 ? input.Dequeue() : 128;
            readSize &= 0xFF;
            long address = (long)currentSector * PageSizeWithEcc + sectorOffset;
            Span<byte> data = stackalloc byte[readSize];
            if (!Inserted || address < 0 || address + readSize > RawCardSize)
            {
                ReplyStorageFailure(sio2, input, output, readSize + 4);
                return;
            }
            if (!ReadCardBytes((int)address, data))
            {
                ReplyStorageFailure(sio2, input, output, readSize + 4);
                return;
            }

            output.Enqueue(0x00);
            output.Enqueue(0x2B);

            byte xor = 0;
            for (int i = 0; i < readSize; i++)
            {
                byte value = data[i];
                output.Enqueue(value);
                xor ^= value;
            }

            output.Enqueue(xor);
            output.Enqueue(terminator);

            DrainInput(input);
            AdvanceBy(readSize);
        }


        private void ReplyEnd(Sio2 sio2, Queue<byte> input, Sio2ByteFifo output)
        {
            DrainInput(input);
            output.Enqueue(0x2B);
            output.Enqueue(terminator);
            // Directory writes/erases already armed the flush. Read completions
            // must not postpone that deadline while the guest polls the card.
            if (!backingIsDirectory) SaveIfDirty();
        }


        private void ReplyEraseBlock(Sio2 sio2, Queue<byte> input, Sio2ByteFifo output)
        {
            DrainInput(input);

            if (!Inserted || currentSector >= SectorCount)
            {
                ReplyStorageFailure(sio2, input, output, 2);
                return;
            }
            int block = (int)(currentSector / PagesPerBlock);
            int cardOff = block * BlockSize;

            if (backingIsDirectory && !directoryUsesFullImage)
            {
                for (int page = block * PagesPerBlock; page < (block + 1) * PagesPerBlock; page++)
                {
                    if (!directoryWrites.TryGetValue(page, out var data)) directoryWrites[page] = data = new byte[PageSizeWithEcc];
                    Array.Fill(data, (byte)0xFF);
                }
            }
            else Array.Fill(card, (byte)0xFF, cardOff, BlockSize);
            if (backingIsDirectory) MarkDirectoryPagesDirty(cardOff, BlockSize);
            output.Enqueue(0x2B);
            output.Enqueue(terminator);
            MarkDirty();
            if (backingIsDirectory) sio2.ScheduleMemoryCardDirectoryFlush(cardIndex);
        }

        private static void ReplyStorageFailure(Sio2 sio2, Queue<byte> input, Sio2ByteFifo output, int bytes)
        {
            sio2.MarkMemoryCardDisconnected();
            DrainInput(input);
            for (int i = 0; i < bytes; i++) output.Enqueue(0xFF);
        }


        private void ReplyUnknownBoot(Queue<byte> input, Sio2ByteFifo output)
        {
            DrainInput(input);
            output.Enqueue(0x00);
            output.Enqueue(0x2B);
            output.Enqueue(terminator);
        }

        // PS2 card refusing the PS1 protocol: consume the input and answer 0xFF
        // for every byte, exactly as an absent PS1 card would (high-z on the bus).
        private void ReplyPs1NoResponse(Queue<byte> input, Sio2ByteFifo output)
        {
            while (input.Count != 0)
            {
                input.Dequeue();
                output.Enqueue(0xFF);
            }
        }

        private void ReplyPs1Read(Queue<byte> input, Sio2ByteFifo output)
        {
            if (ps2CardIgnoresPs1)
            {
                ReplyPs1NoResponse(input, output);
                return;
            }

            ResetPS1State();

            while (input.Count != 0)
                output.Enqueue(Ps1ReadByte(input.Dequeue()));
        }

        private void ReplyPs1State(Queue<byte> input, Sio2ByteFifo output)
        {
            if (ps2CardIgnoresPs1)
            {
                ReplyPs1NoResponse(input, output);
                return;
            }

            ResetPS1State();

            while (input.Count != 0)
            {
                input.Dequeue();
                output.Enqueue(0x00);
            }
        }

        private void ReplyPs1Write(Queue<byte> input, Sio2ByteFifo output)
        {
            if (ps2CardIgnoresPs1)
            {
                ReplyPs1NoResponse(input, output);
                return;
            }

            ResetPS1State();

            while (input.Count != 0)
                output.Enqueue(Ps1WriteByte(input.Dequeue()));
        }

        private void ReplyPs1Pocketstation(Queue<byte> input, Sio2ByteFifo output)
        {
            if (ps2CardIgnoresPs1)
            {
                ReplyPs1NoResponse(input, output);
                return;
            }

            ResetPS1State();

            while (input.Count != 0)
            {
                input.Dequeue();
                output.Enqueue(0x00);
            }
        }

    }
}
