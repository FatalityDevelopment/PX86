using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class Cartridge : IDisposable
    {
        public Cartridge()
        {
            Array.Fill(ROM, (byte)0xFF);
            Array.Fill(SRAM, (byte)0xFF);
            romPin = GCHandle.Alloc(ROM, GCHandleType.Pinned);
            sramPin = GCHandle.Alloc(SRAM, GCHandleType.Pinned);
            rom = (byte*)romPin.AddrOfPinnedObject();
            sram = (byte*)sramPin.AddrOfPinnedObject();
        }

        public int LoadROM(Stream stream, string directory)
        {
            if (Flush() < 0)
                return -2;

            Error = string.Empty;
            if (stream.Length < 0x200 || stream.Length > MAX_SIZE_ROM || (stream.Length & 1) != 0)
            {
                Error = "Genesis requires an un-interleaved cartridge ROM within the mapper address range.";
                return -2;
            }

            int size = (int)stream.Length;
            Span<byte> header = stackalloc byte[0x200];
            try
            {
                stream.ReadExactly(header);
            }
            catch (IOException ex)
            {
                Error = ex.Message;
                return -2;
            }

            if (header[0x100] != 'S' || header[0x101] != 'E' || header[0x102] != 'G' || header[0x103] != 'A')
            {
                Error = "Genesis cartridge does not contain an un-interleaved SEGA header.";
                return -2;
            }

            string system = System.Text.Encoding.ASCII.GetString(header.Slice(0x100, 16)).Trim(' ', '\0');
            bool banked = system.StartsWith("SEGA SSF", StringComparison.Ordinal) || size > SIZE_ROM;
            if (size > 0x800000 && !system.StartsWith("SEGA SSF", StringComparison.Ordinal))
            {
                Error = "Genesis cartridge does not declare an extended bank mapper.";
                return -2;
            }

            uint start = 0;
            uint end = 0;
            uint stride = 1;
            int saveSize = 0;
            bool battery = false;
            if (header[0x1B0] == 'R' && header[0x1B1] == 'A')
            {
                if ((header[0x1B3] & 0xE0) != 0x20 || (header[0x1B2] & 0x18) == 8)
                {
                    Error = "Genesis serial backup hardware is not implemented.";
                    return -2;
                }
                start = ((uint)header[0x1B4] << 24) | ((uint)header[0x1B5] << 16) |
                    ((uint)header[0x1B6] << 8) | header[0x1B7];
                end = ((uint)header[0x1B8] << 24) | ((uint)header[0x1B9] << 16) |
                    ((uint)header[0x1BA] << 8) | header[0x1BB];
                int lanes = (header[0x1B2] >> 3) & 3;
                stride = lanes == 0 ? 1u : 2u;
                bool valid = start < SIZE_ROM && end < SIZE_ROM && end >= start;
                if (valid && stride == 2)
                {
                    // Some headers give the range in whole words: only the declared lane holds RAM.
                    uint lane = (uint)(lanes & 1);
                    if ((start & 1) != lane) start++;
                    if ((end & 1) != lane) end--;
                    valid = end >= start && end < SIZE_ROM;
                }
                if (!valid || (end - start) / stride >= SIZE_SRAM)
                {
                    Error = "Genesis cartridge declares an unsupported SRAM range.";
                    return -2;
                }
                saveSize = (int)((end - start) / stride + 1);
                battery = (header[0x1B2] & 0x40) != 0;
            }

            // Reuse the mapped cartridge backing, as in the SNES and NDS loaders.
            // Only an actual change in mapped capacity requires a new array.
            int backingSize = Math.Max(SIZE_ROM, (size + SIZE_ROM_BANK - 1) & ~(SIZE_ROM_BANK - 1));
            byte[] backing = ROM.Length == backingSize ? ROM : new byte[backingSize];
            ROMSize = 0;
            try
            {
                header.CopyTo(backing);
                stream.ReadExactly(backing.AsSpan(header.Length, size - header.Length));
            }
            catch (IOException ex)
            {
                Error = ex.Message;
                return -2;
            }
            Array.Fill(backing, (byte)0xFF, size, backing.Length - size);

            string hash = Convert.ToHexString(MD5.HashData(backing.AsSpan(0, size)));
            string path = Path.Combine(directory, $"{hash}_sram_{saveSize}b.bin");
            Array.Fill(SRAM, (byte)0xFF);
            try
            {
                if (battery && saveSize != 0 && File.Exists(path))
                {
                    using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (file.Length != saveSize)
                    {
                        Error = "Genesis SRAM backing file size does not match the cartridge header.";
                        return -2;
                    }
                    file.ReadExactly(SRAM.AsSpan(0, saveSize));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
                return -2;
            }

            if (!ReferenceEquals(ROM, backing))
            {
                GCHandle nextPin = GCHandle.Alloc(backing, GCHandleType.Pinned);
                romPin.Free();
                ROM = backing;
                romPin = nextPin;
                rom = (byte*)romPin.AddrOfPinnedObject();
            }
            BankedROM = banked;
            string region = System.Text.Encoding.ASCII.GetString(header.Slice(0x1F0, 16))
                .Trim(' ', '\0').ToUpperInvariant();
            int regions = 0;
            switch (region)
            {
                case "JAPAN":
                case "JAP":
                case "JPN":
                    regions = 1;
                    break;
                case "USA":
                    regions = 4;
                    break;
                case "EUROPE":
                case "EUR":
                    regions = 8;
                    break;
                default:
                    if (region.Length == 1)
                    {
                        regions = region[0] switch
                        {
                            'J' or 'K' => 1,
                            'U' => 4,
                            'E' => 8,
                            >= '0' and <= '9' => region[0] - '0',
                            >= 'A' and <= 'F' => region[0] - 'A' + 10,
                            _ => 0
                        };
                    }
                    else
                    {
                        foreach (char country in region)
                        {
                            regions |= country switch
                            {
                                'J' or 'K' => 1,
                                'U' => 4,
                                'E' => 8,
                                _ => 0
                            };
                        }
                    }
                    break;
            }
            // Prefer overseas NTSC, then domestic NTSC, then supported PAL regions.
            PAL = (regions & 5) == 0 && (regions & 10) != 0;
            Overseas = PAL ? (regions & 8) != 0 : (regions & 4) != 0 || (regions & 1) == 0;

            ROMSize = size;
            SRAMSize = saveSize;
            Battery = battery;
            SRAMStart = start;
            SRAMEnd = end;
            SRAMStride = stride;
            Hash = hash;
            savePath = path;
            SaveReadOnly = false;
            nextSave = null;
            saveDirty = false;
            Reset();
            return 0;
        }

        public void Reset()
        {
            SRAMControl = (byte)(SRAMSize != 0 && SRAMStart >= ROMSize ? 1 : 0);
            ResetMapper();
        }

        public int Flush()
        {
            if (!saveDirty)
                return 0;
            try
            {
                WriteSave(false);
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = ex.Message;
                return -2;
            }
        }

        // The changed save to its file (create: also an unchanged one that has no file yet).
        public void WriteSave(bool create)
        {
            if (SRAMSize == 0 || !Battery || SaveReadOnly) return;
            if (!saveDirty && !(create && !File.Exists(savePath))) return;
            Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
            using (FileStream file = new(savePath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
                file.Write(SRAM.AsSpan(0, SRAMSize));
            File.Move(savePath + ".tmp", savePath, true);
            saveDirty = false;
        }

        public void InsertSave(string path, bool readOnly) => nextSave = (path, readOnly);

        // At a launch, with the console off: the save a debugger gave goes in, the old one to its
        // own file first (it stays when either file fails).
        public void ChangeSave()
        {
            if (nextSave is not { } next) return;
            nextSave = null;
            try
            {
                WriteSave(false);
                byte[] save = File.ReadAllBytes(next.Path);
                if (save.Length != SRAMSize) throw new IOException($"{next.Path} is not {SRAMSize} bytes");
                save.CopyTo(SRAM, 0);
                savePath = next.Path;
                SaveReadOnly = next.ReadOnly;
                saveDirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Genesis cartridge save not changed: " + ex.Message);
            }
        }

        public void Dispose()
        {
            if (romPin.IsAllocated)
                romPin.Free();
            if (sramPin.IsAllocated)
                sramPin.Free();
            rom = null;
            sram = null;
        }
    }
}
