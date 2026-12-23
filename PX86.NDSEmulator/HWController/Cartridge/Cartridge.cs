namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Cartridge
    {
        internal int LoadROM(System.IO.Stream stream)
        {
            long length = stream.Length;
            if (length < 0x200 || length > 0x20000000) return -2;
            int size = (int)length;
            // Preserve the allocation across ejects and smaller cartridges.
            ROMSize = 0;
            Loads++;
            if (ROM.Length < size) ROM = new byte[size];
            stream.ReadExactly(ROM.AsSpan(0, size));
            ROMSize = size;
            ResetNAND();
            return 0;
        }

        internal int LoadBackup(string path, string type)
        {
            if (nandBase != 0) return LoadNANDBackup(path);
            if (type != Backup.Automatic && !string.IsNullOrEmpty(type))
                return backup.Load(path, type);
            string identified = Backup.Identify(ROM.AsSpan(0, ROMSize));
            string code = ROMSize >= 0x200 ? System.Text.Encoding.ASCII.GetString(ROM, 0x0C, 4) : "????";
            if (identified.Length == 0 || identified == "Unsupported" || identified.StartsWith("NAND", StringComparison.Ordinal))
            {
                backup.Error = identified.Length == 0
                    ? $"Nintendo DS backup hardware unknown for ROM header {code}; select its actual device type."
                    : $"Nintendo DS ROM header {code} identifies {identified} backup hardware, but its cartridge configuration is unsupported.";
                return -2;
            }
            int result = backup.Load(path, identified);
            if (result == 0) backup.Selection = $"Automatic: ROM header {code}";
            return result;
        }

        public int WriteAux(uint data, uint mask)
        {
            uint controlMask = mask & 0xE043;
            AuxControl = (ushort)((AuxControl & ~controlMask) | (data & controlMask));
            if ((AuxControl & 0xA000) != 0xA000)
            {
                auxCycles = 0;
                AuxControl &= 0xFF7F;
                backup.Deselect();
                return 0;
            }
            if ((mask & 0x00FF0000) != 0 && auxCycles == 0)
            {
                auxPending = (byte)(data >> 16);
                auxCycles = 64 << (AuxControl & 3);
                AuxControl |= 0x80;
            }
            return 0;
        }

        public int WriteControl(uint value, CPUIO owner)
        {
            if ((ROMControl & 0x80000000) != 0) return 0;
            ROMControl = value & 0x7F7FFFFF & ~(1u << 15); // seed apply is a write strobe
            if ((value & 0x80000000) == 0 || (AuxControl & 0xA000) != 0x8000) return 0;
            if (ROMSize != 0 && ROMSize < 0x200) return -2;
            uint block = (value >> 24) & 7;
            uint length = block == 0 ? 0 : block == 7 ? 4u : 0x100u << (int)block;
            operation = Command[0];
            Span<byte> transmitted = stackalloc byte[8];
            Command.AsSpan().CopyTo(transmitted);
            // An empty Slot-1 has no responding device: data lines remain high.
            // The controller still clocks the requested transfer and completes normally.
            if (ROMSize == 0) operation = 0x9F;
            else switch (phase)
            {
                case 0:
                    switch (operation)
                    {
                        case 0x00: address = 0; break;
                        case 0x90: case 0x9F: address = 0; break;
                        case 0x3C:
                            PrepareSecureArea();
                            InitializeKey(2);
                            phase = 1;
                            break;
                        default: return -2;
                    }
                    break;
                case 1:
                    uint hi = ((uint)Command[0] << 24) | ((uint)Command[1] << 16) | ((uint)Command[2] << 8) | Command[3];
                    uint lo = ((uint)Command[4] << 24) | ((uint)Command[5] << 16) | ((uint)Command[6] << 8) | Command[7];
                    Decrypt(ref lo, ref hi);
                    operation = (byte)(hi >> 28);
                    switch (operation)
                    {
                        case 1: operation = 0x90; break;
                        case 2:
                            address = ((hi >> 12) & 0xFFFF) << 12;
                            if (address < 0x4000 || address > 0x7000) return -2;
                            operation = 0x02;
                            break;
                        case 4: ActivateKEY2(hi, lo); break;
                        case 6: key2Active = false; break;
                        case 0xA: phase = 2; break;
                        default: return -2;
                    }
                    break;
                case 2:
                    // Main-data commands are serialized through the two KEY2 endpoints.
                    if (key2Active)
                    {
                        for (int i = 0; i < Command.Length; i++)
                        {
                            byte data = transmitted[i];
                            if ((value & 0x00400000) != 0) data ^= Key2Byte(ref hostX, ref hostY);
                            data ^= Key2Byte(ref cardX, ref cardY);
                            transmitted[i] = data;
                        }
                        operation = transmitted[0];
                    }
                    if (nandBase != 0)
                    {
                        int nandResult = BeginNAND(transmitted, length, (value & 0x40000000) != 0);
                        if (nandResult < 0) return nandResult;
                        if (nandResult == 0) break;
                    }
                    switch (operation)
                    {
                        case 0xB7:
                            address = ((uint)transmitted[1] << 24) | ((uint)transmitted[2] << 16) | ((uint)transmitted[3] << 8) | transmitted[4];
                            if (address < 0x8000) address = 0x8000 + (address & 0x1FF);
                            break;
                        case 0xB8: operation = 0x90; break;
                        default: return -2;
                    }
                    break;
            }
            if (nandLocked)
            {
                // An out-of-range NAND window below the writable region holds
                // the card busy until reset. Do not synthesize completion.
                ROMControl |= 0x80000000;
                remaining = 0;
                cyclesRemaining = 0;
                return 0;
            }
            readBase = address & ~0xFFFu;
            remaining = length;
            interruptOwner = owner;
            wordCycles = ((value & 0x08000000) != 0 ? 8 : 5) * 4;
            ROMControl |= 0x80000000;
            cyclesRemaining = wordCycles * 2 + (int)(value & 0x1FFF) * (wordCycles / 4) + (remaining == 0 ? 0 : wordCycles);
            return 0;
        }

        public void Advance(int cycles)
        {
            backup.Advance(cycles);
            if (nandBusyCycles != 0) nandBusyCycles = Math.Max(0, nandBusyCycles - cycles);
            if (auxCycles != 0)
            {
                auxCycles -= cycles;
                if (auxCycles <= 0)
                {
                    auxCycles = 0;
                    AuxData = backup.Transfer(auxPending);
                    AuxControl &= 0xFF7F;
                    if ((AuxControl & 0x40) == 0) backup.Deselect();
                }
            }
            if (cyclesRemaining == 0) return;
            cyclesRemaining -= cycles;
            if (cyclesRemaining > 0) return;
            cyclesRemaining = 0;
            if (remaining != 0) ROMControl |= 0x00800000;
            else
            {
                ROMControl &= 0x7FFFFFFF;
                if ((AuxControl & 0x4000) != 0) interruptOwner!.Request(19);
            }
        }

        public uint ReadData()
        {
            if ((ROMControl & 0x40800000) != 0x00800000) return 0;
            uint value = 0xFFFFFFFF;
            if (phase != 2 || nandBase == 0 || !ReadNAND(out value)) switch (operation)
            {
                case 0x00:
                    if ((address & 0xFFF) + 4 <= ROMSize)
                        fixed (byte* p = ROM) value = *(uint*)(p + (address & 0xFFF));
                    address += 4;
                    break;
                case 0x02: case 0xB7:
                    // The secure area retains its KEY1 ciphertext. KEY2 is
                    // the physical transport, applied independently below.
                    uint offset = address;
                    uint capacity = 0x20000u << Math.Min(14, (int)ROM[0x14]);
                    if (capacity != 0) offset &= capacity - 1;
                    if (operation == 0xB7 && offset < 0x8000) offset = 0x8000 + (offset & 0x1FF);
                    if (offset >= 0x4000 && offset < 0x4800 && secureAreaSize != 0 && offset <= 0x47FC)
                    {
                        fixed (byte* p = secureArea) value = *(uint*)(p + offset - 0x4000);
                    }
                    else if ((ulong)offset + 4 <= (ulong)ROMSize)
                    {
                        fixed (byte* p = ROM)
                        {
                            // Card addresses need not be word aligned.
                            value = (uint)(p[offset] | (p[offset + 1] << 8) | (p[offset + 2] << 16) | (p[offset + 3] << 24));
                        }
                    }
                    address = readBase | ((address + 4) & 0xFFF);
                    break;
                case 0x90:
                    value = ChipID;
                    break;
                case 4: case 6: case 0xA: value = 0; break;
            }
            if (operation != 0x9F && operation != 0x3C && operation != 4)
                value = ReceiveKEY2(value);
            CompleteDataWord();
            return value;
        }

        public int WriteData(uint value)
        {
            if ((ROMControl & 0x40800000) != 0x40800000) return 0;
            if (phase != 2 || nandBase == 0 || operation != 0x81) return -2;
            // Both KEY2 endpoints clock the same four data bytes in write mode.
            value = ReceiveKEY2(value);
            if (nandWriteAddress != 0 && nandWriteLength <= 0x7FC)
            {
                fixed (byte* p = nandWriteBuffer) *(uint*)(p + nandWriteLength) = value;
                nandWriteLength += 4;
            }
            CompleteDataWord();
            return 0;
        }

        private void CompleteDataWord()
        {
            ROMControl &= 0xFF7FFFFF;
            remaining -= 4;
            if (remaining == 0)
            {
                ROMControl &= 0x7FFFFFFF;
                if ((AuxControl & 0x4000) != 0) interruptOwner!.Request(19);
            }
            else cyclesRemaining = wordCycles;
        }
    }
}
