using System.Buffers.Binary;
using System.Security.Cryptography;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class EXI
    {
        private const int CardBlockBytes = 8192;
        private const int CardDefaultBytes = 2 * 1024 * 1024;
        private sealed class Card
        {
            public byte[] Image = [];
            public string Path = string.Empty;
            public bool Folder;
            public bool Dirty;
            // Changes stay in memory: its file is never written.
            public bool ReadOnly;
            // In an empty slot: the card on its way in, when BusyCycles run out (0: at the next reset).
            public Card? Next;
            public byte Command;
            public byte Status = 0xC1;
            public byte Interrupt;
            public int Position, Address, ProgramBytes;
            public ulong BusyCycles;
            public readonly byte[] Page = new byte[128];
            public readonly Dictionary<string, string> FileNames = new(StringComparer.Ordinal);
        }
        private static readonly Card[] memoryCards = [new(), new()];

        // Storage is initialized and committed outside the emulation hot path.
        // The EXI controller only accesses the resident flash image.
        public static void OpenMemoryCard(int slot, bool folder, string path)
        {
            memoryCards[slot] = ReadCard(slot, folder, path);
            ResetCardProtocol(slot);
            SetCardFlashID(slot);
            RAM.HW_REGS[BASE + slot * 5] |= 0x1000u; // EXI card-inserted indication
        }

        private static Card ReadCard(int slot, bool folder, string path)
        {
            Card card = new() { Folder = folder, Path = path };
            if (folder)
            {
                Directory.CreateDirectory(path);
                card.Image = new byte[CardDefaultBytes];
                FormatCard(card.Image, slot);
                string header = Path.Combine(path, "header.bin");
                if (File.Exists(header))
                {
                    byte[] data = File.ReadAllBytes(header);
                    if (data.Length != CardBlockBytes)
                        throw new InvalidDataException($"GameCube memory card slot {slot + 1}: invalid header.bin size.");
                    data.CopyTo(card.Image, 0);
                }
                foreach (string file in Directory.GetFiles(path, "*.gci").OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
                    ImportGci(card, file);
                card.Dirty = !File.Exists(header);
            }
            else
            {
                if (File.Exists(path))
                {
                    card.Image = File.ReadAllBytes(path);
                    if (card.Image.Length is not (524288 or 1048576 or 2097152 or 4194304 or 8388608 or 16777216))
                        throw new InvalidDataException($"GameCube memory card slot {slot + 1}: invalid image size.");
                    card.Dirty = false;
                }
                else
                {
                    card.Image = new byte[CardDefaultBytes];
                    FormatCard(card.Image, slot);
                    card.Dirty = true;
                }
            }
            // Cards formatted here for slot 2 once had its number as their device ID.
            if (Get16(card.Image, 0x20) == 1 && ValidBlockChecksum(card.Image, 0, 0x1FC, 0x1FC))
            {
                Put16(card.Image, 0x20, 0);
                Checksum(card.Image, 0, 0x1FC, 0x1FC);
            }
            return card;
        }

        public static void CloseMemoryCards()
        {
            for (int slot = 0; slot < 2; slot++) FlushMemoryCard(slot);
        }

        public static void FlushMemoryCard(int slot)
        {
            Card card = memoryCards[slot];
            if (card.Image.Length == 0 || !card.Dirty || card.ReadOnly) return;
            if (card.Folder)
                ExportGci(card);
            else
            {
                string? parent = Path.GetDirectoryName(card.Path);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                string temporary = card.Path + ".tmp";
                File.WriteAllBytes(temporary, card.Image);
                File.Move(temporary, card.Path, true);
            }
            card.Dirty = false;
        }

        // The card in a slot (Size 0: none).
        public static (string Path, bool Folder, int Size, bool ReadOnly) MemoryCard(int slot)
        {
            Card card = memoryCards[slot];
            return (card.Path, card.Folder, card.Image.Length, card.ReadOnly);
        }

        // A formatted, empty card in a file (or folder) of its own.
        public static void CreateMemoryCard(int slot, bool folder, string path, int size)
        {
            Card card = new() { Folder = folder, Path = path, Image = new byte[size] };
            FormatCard(card.Image, slot);
            if (folder)
            {
                Directory.CreateDirectory(path);
                ExportGci(card);
                return;
            }
            using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(card.Image);
        }

        // Out of a slot, its writes in its file first. The console sees the connection change (EXT)
        // and its interrupt (EXTINT), if it asked for one.
        public static void EjectMemoryCard(int slot)
        {
            FlushMemoryCard(slot);
            memoryCards[slot] = new();
            ResetCardProtocol(slot);
            CardConnection(slot);
        }

        private static void CardConnection(int slot)
        {
            ref uint status = ref RAM.HW_REGS[BASE + slot * 5];
            status = (memoryCards[slot].Image.Length != 0 ? status | 0x1000u : status & ~0x1000u) | 0x800u;
        }

        // Into a slot, whatever is there taken out first. Between the two the console sees the slot
        // empty for half a second, as when a hand changes the cards. The Dolphin OS holds a card
        // broken (and offers to format it) when it was not formatted in this slot, unless the
        // console's SRAM knew it at the boot: such a card waits for the next reset.
        public static void InsertMemoryCard(int slot, bool folder, string path, bool readOnly, bool game)
        {
            Card other = memoryCards[1 - slot];
            if (string.Equals((other.Next ?? other).Path, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("That card is in the other slot.");
            FlushMemoryCard(slot);
            Card card = ReadCard(slot, folder, path);
            if (!folder && !Formatted(card.Image)) throw new InvalidDataException("That is not a memory card image.");
            card.ReadOnly = readOnly;
            EjectMemoryCard(slot);
            if (!game)
            {
                memoryCards[slot] = card;
                SetCardFlashID(slot);
                CardConnection(slot);
                return;
            }
            memoryCards[slot].Next = card;
            if (KnownFlashID(card.Image, slot)) memoryCards[slot].BusyCycles = 243000000;
        }

        // A card's system block, or a card never formatted.
        private static bool Formatted(byte[] image) =>
            ValidBlockChecksum(image, 0, 0x1FC, 0x1FC) || image.AsSpan(0, 512).IndexOfAnyExcept(image[0]) < 0 && image[0] is 0 or 0xFF;

        // The flash ID a card was formatted with: its serial number less a sequence from the time.
        private static void CardFlashID(byte[] header, Span<byte> id)
        {
            ulong seed = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(12, 8));
            for (int i = 0; i < 12; i++)
            {
                seed = unchecked(seed * 0x41C64E6DuL + 0x3039uL) >> 16;
                id[i] = unchecked((byte)(header[i] - (byte)seed));
                seed = (unchecked(seed * 0x41C64E6DuL + 0x3039uL) >> 16) & 0x7FFF;
            }
        }

        private static bool KnownFlashID(byte[] header, int slot)
        {
            Span<byte> id = stackalloc byte[12];
            CardFlashID(header, id);
            return id.SequenceEqual(RAM.SRAM.AsSpan(0x14 + slot * 12, 12));
        }

        private static void SetCardFlashID(int slot)
        {
            Span<byte> id = stackalloc byte[12];
            CardFlashID(memoryCards[slot].Image, id);
            byte checksum = 0;
            for (int i = 0; i < 12; i++)
            {
                byte value = id[i];
                if (RAM.SRAM[0x14 + slot * 12 + i] != value)
                {
                    RAM.SRAM[0x14 + slot * 12 + i] = value;
                    SRAMDirty = true;
                }
                checksum = unchecked((byte)(checksum + value));
            }
            byte check = (byte)(checksum ^ 0xFF);
            if (RAM.SRAM[0x3A + slot] != check)
            {
                RAM.SRAM[0x3A + slot] = check;
                SRAMDirty = true;
            }
        }

        private static ushort Get16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
        private static void Put16(byte[] data, int offset, ushort value) => BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset, 2), value);

        private static void Checksum(byte[] data, int start, int end, int output)
        {
            uint sum = 0, inverse = 0;
            for (int i = start; i < end; i += 2)
            {
                ushort word = Get16(data, i);
                sum += word;
                inverse += word ^ 0xFFFFu;
            }
            ushort first = (ushort)sum, second = (ushort)inverse;
            Put16(data, output, first == 0xFFFF ? (ushort)0 : first);
            Put16(data, output + 2, second == 0xFFFF ? (ushort)0 : second);
        }

        private static void FormatCard(byte[] bytes, int slot)
        {
            Array.Fill(bytes, (byte)0xFF);
            Array.Clear(bytes, 0, 0x20);
            ulong formatSeconds = (ulong)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 946684800);
            BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(12, 8), formatSeconds * 40500000UL);
            // Formatted by this console, with the flash ID its SRAM has for the slot (a new one if none).
            Span<byte> id = stackalloc byte[12], sequence = stackalloc byte[12];
            RAM.SRAM.AsSpan(0x14 + slot * 12, 12).CopyTo(id);
            if (id.IndexOfAnyExcept((byte)0) < 0) RandomNumberGenerator.Fill(id);
            CardFlashID(bytes, sequence); // of a serial of zeros
            for (int i = 0; i < 12; i++) bytes[i] = unchecked((byte)(id[i] - sequence[i]));
            Put16(bytes, 0x20, 0); // device ID: the OS holds any other for a broken card, in both slots
            Put16(bytes, 0x22, (ushort)(bytes.Length / 131072));
            Put16(bytes, 0x24, 0); // Western character set
            Put16(bytes, 0x1FA, 0);
            Checksum(bytes, 0, 0x1FC, 0x1FC);
            for (int block = 1; block <= 2; block++)
            {
                int start = block * CardBlockBytes;
                Put16(bytes, start + 0x1FFA, 0);
                Checksum(bytes, start, start + 0x1FFC, start + 0x1FFC);
            }
            for (int block = 3; block <= 4; block++)
            {
                int start = block * CardBlockBytes;
                Array.Clear(bytes, start, CardBlockBytes);
                Put16(bytes, start + 6, (ushort)(bytes.Length / CardBlockBytes - 5));
                Put16(bytes, start + 8, 4);
                Checksum(bytes, start + 4, start + CardBlockBytes, start);
            }
        }

        private static string Key(byte[] entry, int offset) => Convert.ToHexString(entry.AsSpan(offset, 0x28));

        private static void ImportGci(Card card, string file)
        {
            byte[] gci = File.ReadAllBytes(file);
            if (gci.Length < 64 || (gci.Length - 64) % CardBlockBytes != 0) return;
            ushort count = Get16(gci, 0x38);
            if (count == 0 || count != (gci.Length - 64) / CardBlockBytes) return;
            byte[] raw = card.Image;
            int directory = CardBlockBytes;
            int entry = -1;
            for (int i = 0; i < 127; i++)
                if (raw[directory + i * 64] == 0xFF) { entry = i; break; }
            if (entry < 0) return;
            int startBlock = -1;
            for (int b = 5; b + count <= raw.Length / CardBlockBytes; b++)
            {
                bool empty = true;
                for (int j = 0; j < count; j++)
                    if (Get16(raw, 3 * CardBlockBytes + 0xA + (b + j - 5) * 2) != 0)
                    { empty = false; break; }
                if (empty) { startBlock = b; break; }
            }
            if (startBlock < 0) return;
            Buffer.BlockCopy(gci, 0, raw, directory + entry * 64, 64);
            Put16(raw, directory + entry * 64 + 0x36, (ushort)startBlock);
            Buffer.BlockCopy(gci, 64, raw, startBlock * CardBlockBytes, gci.Length - 64);
            for (int j = 0; j < count; j++)
                Put16(raw, 3 * CardBlockBytes + 0xA + (startBlock + j - 5) * 2,
                    (ushort)(j + 1 == count ? 0xFFFF : startBlock + j + 1));
            card.FileNames[Key(gci, 0)] = file;
            int bat = 3 * CardBlockBytes;
            Put16(raw, bat + 6, (ushort)(Get16(raw, bat + 6) - count));
            Put16(raw, bat + 8, (ushort)(startBlock + count - 1));
            Checksum(raw, bat + 4, bat + CardBlockBytes, bat);
            Checksum(raw, directory, directory + 0x1FFC, directory + 0x1FFC);
            Buffer.BlockCopy(raw, directory, raw, 2 * CardBlockBytes, CardBlockBytes);
            Buffer.BlockCopy(raw, bat, raw, 4 * CardBlockBytes, CardBlockBytes);
        }

        private static bool ValidBlockChecksum(byte[] data, int start, int end, int location)
        {
            uint sum = 0, inverse = 0;
            for (int i = start; i < end; i += 2)
            {
                ushort word = Get16(data, i);
                sum += word;
                inverse += word ^ 0xFFFFu;
            }
            ushort first = (ushort)sum, second = (ushort)inverse;
            return Get16(data, location) == (first == 0xFFFF ? 0 : first) &&
                Get16(data, location + 2) == (second == 0xFFFF ? 0 : second);
        }

        private static void ExportGci(Card card)
        {
            byte[] raw = card.Image;
            // Select the most recently updated directory/BAT pair, as the guest does.
            int directory = Get16(raw, CardBlockBytes + 0x1FFA) >= Get16(raw, 2 * CardBlockBytes + 0x1FFA) ? 1 : 2;
            int bat = Get16(raw, 3 * CardBlockBytes + 4) >= Get16(raw, 4 * CardBlockBytes + 4) ? 3 : 4;
            if (!ValidBlockChecksum(raw, directory * CardBlockBytes, directory * CardBlockBytes + 0x1FFC, directory * CardBlockBytes + 0x1FFC))
                directory = 3 - directory;
            if (!ValidBlockChecksum(raw, bat * CardBlockBytes + 4, (bat + 1) * CardBlockBytes, bat * CardBlockBytes))
                bat = 7 - bat;
            if (!ValidBlockChecksum(raw, directory * CardBlockBytes, directory * CardBlockBytes + 0x1FFC, directory * CardBlockBytes + 0x1FFC) ||
                !ValidBlockChecksum(raw, bat * CardBlockBytes + 4, (bat + 1) * CardBlockBytes, bat * CardBlockBytes))
                throw new InvalidDataException("GameCube memory card directory or allocation table is corrupt; folder exports were not changed.");
            byte[] header = new byte[CardBlockBytes];
            Buffer.BlockCopy(raw, 0, header, 0, header.Length);
            string head = Path.Combine(card.Path, "header.bin");
            File.WriteAllBytes(head + ".tmp", header);
            File.Move(head + ".tmp", head, true);
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int entry = 0; entry < 127; entry++)
            {
                int offset = directory * CardBlockBytes + entry * 64;
                if (raw[offset] == 0xFF) continue;
                int first = Get16(raw, offset + 0x36);
                int count = Get16(raw, offset + 0x38);
                if (first < 5 || count == 0 || count > raw.Length / CardBlockBytes - 5) continue;
                string key = Key(raw, offset);
                if (!card.FileNames.TryGetValue(key, out string? path))
                {
                    string game = System.Text.Encoding.ASCII.GetString(raw, offset, 4);
                    string name = System.Text.Encoding.ASCII.GetString(raw, offset + 8, 32).TrimEnd('\0', ' ');
                    game = string.Concat(game.Where(char.IsLetterOrDigit));
                    name = string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_'));
                    if (name.Length == 0) name = "save";
                    path = Path.Combine(card.Path, $"{game}_{name}_{key[..8]}.gci");
                    card.FileNames[key] = path;
                }
                byte[] output = new byte[64 + count * CardBlockBytes];
                Buffer.BlockCopy(raw, offset, output, 0, 64);
                int block = first;
                bool complete = true;
                var visited = new HashSet<int>();
                for (int j = 0; j < count; j++)
                {
                    if (block < 5 || block >= raw.Length / CardBlockBytes || !visited.Add(block)) { complete = false; break; }
                    Buffer.BlockCopy(raw, block * CardBlockBytes, output, 64 + j * CardBlockBytes, CardBlockBytes);
                    int next = Get16(raw, bat * CardBlockBytes + 0xA + (block - 5) * 2);
                    if (j + 1 < count) block = next;
                }
                if (!complete) continue;
                File.WriteAllBytes(path + ".tmp", output);
                File.Move(path + ".tmp", path, true);
                current.Add(path);
            }
            foreach (string old in card.FileNames.Values)
                if (!current.Contains(old) && File.Exists(old)) File.Delete(old);
            var previous = card.FileNames.Where(p => !current.Contains(p.Value)).Select(p => p.Key).ToArray();
            foreach (string key in previous) card.FileNames.Remove(key);
        }

        private static void ResetCardProtocol(int slot)
        {
            Card card = memoryCards[slot];
            card.Command = 0;
            card.Position = 0;
            card.Address = 0;
            card.ProgramBytes = 0;
            card.Status = 0xC1;
            card.Interrupt = 0;
            card.BusyCycles = 0;
            Array.Clear(card.Page);
        }

        private static void CardSelect(int slot, bool selected)
        {
            Card card = memoryCards[slot];
            if (card.Image.Length == 0) return;
            if (selected)
            {
                card.Position = 0;
                card.ProgramBytes = 0;
                return;
            }
            int length = card.Image.Length;
            bool wrote = false;
            if (card.Command == 0xF1 && card.Position > 2)
            {
                int address = card.Address & ~(CardBlockBytes - 1);
                if (address < length)
                {
                    Array.Fill(card.Image, (byte)0xFF, address, CardBlockBytes);
                    card.Dirty = true;
                    wrote = true;
                }
            }
            else if (card.Command == 0xF2 && card.Position >= 5)
            {
                int address = card.Address;
                for (int i = 0; i < card.ProgramBytes; i++)
                {
                    card.Image[address & (length - 1)] = card.Page[i & 127];
                    address = (address & ~0x1FF) | ((address + 1) & 0x1FF);
                }
                card.Dirty = true;
                wrote = true;
            }
            else if (card.Command == 0xF4 && card.Position > 2)
            {
                Array.Fill(card.Image, (byte)0xFF);
                card.Dirty = true;
                wrote = true;
            }
            if (wrote)
            {
                card.Status = 0xC0;
                card.BusyCycles = 5000;
            }
        }

        private static void AdvanceCards(ulong cycles)
        {
            for (int slot = 0; slot < 2; slot++)
            {
                Card card = memoryCards[slot];
                if (card.BusyCycles == 0) continue;
                if (cycles < card.BusyCycles)
                {
                    card.BusyCycles -= cycles;
                    continue;
                }
                card.BusyCycles = 0;
                if (card.Next != null)
                {
                    memoryCards[slot] = card.Next;
                    CardConnection(slot);
                    continue;
                }
                card.Status = (byte)((card.Status & ~0x80) | 1);
                if (card.Interrupt != 0) RAM.HW_REGS[BASE + slot * 5] |= 2;
            }
        }

        private static byte CardTransferByte(int slot, byte value)
        {
            Card card = memoryCards[slot];
            if (card.Image.Length == 0) return 0xFF;
            int position = card.Position++;
            if (position == 0)
            {
                card.Command = value;
                if (value == 0x89)
                {
                    card.Status = (byte)((card.Status & ~0x18) | (card.BusyCycles == 0 ? 1 : 0));
                    RAM.HW_REGS[BASE + slot * 5] &= ~2u;
                    card.Position = 0;
                }
                return 0xFF;
            }
            switch (card.Command)
            {
                case 0x00:
                    return position == 1 ? (byte)0x80 :
                        (byte)((card.Image.Length / 131072) >> (24 - (((position - 2) & 3) * 8)));
                case 0x83: return card.Status;
                case 0x85: return (byte)((position & 1) == 1 ? 0xC2 : 0x21);
                case 0x81: // Card interrupt enable
                    if (position == 1) card.Interrupt = value;
                    return 0xFF;
                case 0x52: // Read flash
                    if (position == 1) card.Address = value << 17;
                    else if (position == 2) card.Address |= value << 9;
                    else if (position == 3) card.Address |= (value & 3) << 7;
                    else if (position == 4) card.Address |= value & 0x7F;
                    if (position <= 8) return 0xFF;
                    byte result = card.Image[card.Address & (card.Image.Length - 1)];
                    card.Address = (card.Address & ~0x1FF) | ((card.Address + 1) & 0x1FF);
                    return result;
                case 0xF1: case 0xF2:
                    if (position == 1) card.Address = value << 17;
                    else if (position == 2) card.Address |= value << 9;
                    else if (position == 3) card.Address |= (value & 3) << 7;
                    else if (position == 4) card.Address |= value & 0x7F;
                    else if (card.Command == 0xF2)
                    {
                        card.Page[(position - 5) & 127] = value;
                        card.ProgramBytes = Math.Min(card.ProgramBytes + 1, 128);
                    }
                    return 0xFF;
                default: return 0xFF;
            }
        }
    }
}
