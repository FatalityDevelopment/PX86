using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    // The commands of the stick: a removable direct-access device with one unit.
    internal sealed partial class UsbStorage
    {
        // Sense keys, and codes with their qualifier in the low byte.
        private const byte NotReady = 2, MediumError = 3, IllegalRequest = 5, UnitAttention = 6, DataProtect = 7, Miscompare = 14;
        private const ushort WriteError = 0x0C00, ReadError = 0x1100, MiscompareInVerify = 0x1D00, InvalidCommand = 0x2000,
            OutOfRange = 0x2100, InvalidField = 0x2400, NoSuchUnit = 0x2500, WriteProtected = 0x2700, MediumChanged = 0x2800,
            CannotSave = 0x3900, NoMedium = 0x3A00;

        private enum Kind : byte { Answer, Read, Write, Verify }

        private byte senseKey;
        private ushort senseCode;
        private uint senseSector;
        private bool attention;         // told once after the stick was plugged in
        private bool unloaded;          // the console ejected the medium
        private Kind transfer;
        private long sector, sectorsLeft;

        private void PowerOnScsi()
        {
            senseKey = 0; senseCode = 0; senseSector = 0;
            attention = true;
            unloaded = false;
            transfer = Kind.Answer;
            sector = sectorsLeft = 0;
        }

        private void Fail(byte key, ushort code, long at = 0)
        {
            senseKey = key; senseCode = code; senseSector = (uint)Math.Min(at, uint.MaxValue);
            status = Failed;
            transferLeft = 0;
        }

        // Carries a command out as far as it needs no data, and sets up the data it has.
        // sends: that data goes to the host.
        private void Execute(ReadOnlySpan<byte> command, int unit, out bool sends)
        {
            byte operation = command[0];
            transfer = Kind.Answer;
            sends = true;
            if (operation != 0x03) { senseKey = 0; senseCode = 0; senseSector = 0; }
            if (unit != 0 && operation is not (0x03 or 0x12)) { Fail(IllegalRequest, NoSuchUnit); return; }
            if (attention && operation is not (0x03 or 0x12 or 0xA0))
            {
                attention = false;
                Fail(UnitAttention, MediumChanged);
                return;
            }
            switch (operation)
            {
                case 0x00: Ready(); break;                                            // TEST UNIT READY
                case 0x03: RequestSense(command[4], unit); break;
                case 0x08: ReadWrite(Kind.Read, Triple(command, 1) & 0x1FFFFF, command[4] == 0 ? 256u : command[4]); break;
                case 0x0A: sends = false; ReadWrite(Kind.Write, Triple(command, 1) & 0x1FFFFF, command[4] == 0 ? 256u : command[4]); break;
                case 0x12: Inquiry(command, unit); break;
                case 0x1A: ModeSense(command, command[4], false); break;
                case 0x5A: ModeSense(command, Word(command, 7), true); break;
                case 0x1B: StartStop(command[4]); break;
                case 0x1E: Ready(); break;                                            // PREVENT ALLOW MEDIUM REMOVAL: a stick has no lock
                case 0x23: FormatCapacities(Word(command, 7)); break;
                case 0x25: Capacity(command); break;
                case 0x9E when (command[1] & 0x1F) == 0x10: Capacity16(Long(command, 10)); break;
                case 0x28: ReadWrite(Kind.Read, Long(command, 2), Word(command, 7)); break;
                case 0xA8: ReadWrite(Kind.Read, Long(command, 2), Long(command, 6)); break;
                case 0x88: ReadWrite(Kind.Read, BinaryPrimitives.ReadUInt64BigEndian(command[2..]), Long(command, 10)); break;
                case 0x2A or 0x2E: sends = false; ReadWrite(Kind.Write, Long(command, 2), Word(command, 7)); break;
                case 0xAA: sends = false; ReadWrite(Kind.Write, Long(command, 2), Long(command, 6)); break;
                case 0x8A: sends = false; ReadWrite(Kind.Write, BinaryPrimitives.ReadUInt64BigEndian(command[2..]), Long(command, 10)); break;
                case 0x2B: if (Ready()) InRange(Long(command, 2), 1); break;          // SEEK
                case 0x2F:                                                            // VERIFY, with the host's data or without
                    if ((command[1] & 2) != 0) { sends = false; ReadWrite(Kind.Verify, Long(command, 2), Word(command, 7)); }
                    else if (Ready()) InRange(Long(command, 2), Word(command, 7));
                    break;
                case 0x35 or 0x91:                                                    // SYNCHRONIZE CACHE
                    if (Ready() && !Flush(false)) Fail(MediumError, WriteError);
                    break;
                case 0xA0: ReportUnits(Long(command, 6)); break;
                default: Fail(IllegalRequest, InvalidCommand); break;
            }
        }

        private static ushort Word(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
        private static uint Long(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
        private static uint Triple(ReadOnlySpan<byte> data, int at) => (uint)(data[at] << 16 | data[at + 1] << 8 | data[at + 2]);

        // ---- Answers -----------------------------------------------------------------------------
        // An empty answer of this many bytes to fill in; the host takes as much as it allowed for.
        private Span<byte> Reply(int length, uint allowed)
        {
            buffer.AsSpan(0, length).Clear();
            bufferOffset = 0;
            bufferLength = (int)Math.Min((uint)length, allowed);
            transferLeft = (uint)bufferLength;
            return buffer.AsSpan(0, length);
        }

        private bool Ready()
        {
            if (!unloaded) return true;
            Fail(NotReady, NoMedium);
            return false;
        }

        private bool InRange(ulong first, uint count)
        {
            ulong sectors = (ulong)Medium!.Sectors;
            if (first < sectors && count <= sectors - first || count == 0 && first == sectors) return true;
            Fail(IllegalRequest, OutOfRange, (long)Math.Min(first, uint.MaxValue));
            return false;
        }

        private void RequestSense(byte allowed, int unit)
        {
            if (unit != 0) { senseKey = IllegalRequest; senseCode = NoSuchUnit; }
            else if (senseKey == 0 && attention) { senseKey = UnitAttention; senseCode = MediumChanged; attention = false; }
            else if (senseKey == 0 && unloaded) { senseKey = NotReady; senseCode = NoMedium; }
            Span<byte> reply = Reply(18, allowed);
            reply[0] = (byte)(senseSector != 0 ? 0xF0 : 0x70);
            reply[2] = senseKey;
            BinaryPrimitives.WriteUInt32BigEndian(reply[3..], senseSector);
            reply[7] = 10;
            BinaryPrimitives.WriteUInt16BigEndian(reply[12..], senseCode);
            senseKey = 0; senseCode = 0; senseSector = 0;
        }

        private void Inquiry(ReadOnlySpan<byte> command, int unit)
        {
            uint allowed = Word(command, 3);
            byte type = (byte)(unit == 0 ? 0x00 : 0x7F);
            if ((command[1] & 1) == 0)
            {
                if (command[2] != 0) { Fail(IllegalRequest, InvalidField); return; }
                Span<byte> reply = Reply(36, allowed);
                reply[0] = type; reply[1] = 0x80; reply[2] = 4; reply[3] = 2; reply[4] = 31;
                Encoding.ASCII.GetBytes("PX86    USB Storage     1.00", reply[8..]);
                return;
            }
            switch (command[2])
            {
                case 0x00:
                    Span<byte> pages = Reply(7, allowed);
                    pages[0] = type; pages[3] = 3; pages[5] = 0x80; pages[6] = 0x83;
                    break;
                case 0x80:
                    Span<byte> number = Reply(4 + Serial.Length, allowed);
                    number[0] = type; number[1] = 0x80; number[3] = (byte)Serial.Length;
                    Encoding.ASCII.GetBytes(Serial, number[4..]);
                    break;
                case 0x83:
                    Span<byte> name = Reply(16 + Serial.Length, allowed);
                    name[0] = type; name[1] = 0x83; name[3] = (byte)(12 + Serial.Length);
                    name[4] = 2; name[5] = 1; name[7] = (byte)(8 + Serial.Length); // text: maker and number
                    Encoding.ASCII.GetBytes("PX86    " + Serial, name[8..]);
                    break;
                default: Fail(IllegalRequest, InvalidField); break;
            }
        }

        private void ModeSense(ReadOnlySpan<byte> command, uint allowed, bool wide)
        {
            if (!Ready()) return;
            int page = command[2] & 0x3F, control = command[2] >> 6;
            if (control == 3) { Fail(IllegalRequest, CannotSave); return; }
            if (page is not (0 or 0x08 or 0x1C or 0x3F)) { Fail(IllegalRequest, InvalidField); return; }
            int header = wide ? 8 : 4, at = header;
            Span<byte> reply = Reply(header + (page is 0x08 or 0x3F ? 20 : 0) + (page is 0x1C or 0x3F ? 12 : 0), allowed);
            // Nothing can be changed: control 1 asks for a mask of what can.
            if (page is 0x08 or 0x3F)
            {
                reply[at] = 0x08; reply[at + 1] = 18;
                if (control != 1) reply[at + 2] = 4; // writes are kept back until SYNCHRONIZE CACHE or a pause
                at += 20;
            }
            if (page is 0x1C or 0x3F) { reply[at] = 0x1C; reply[at + 1] = 10; }
            byte locked = (byte)(Medium!.ReadOnly ? 0x80 : 0);
            if (wide) { BinaryPrimitives.WriteUInt16BigEndian(reply, (ushort)(reply.Length - 2)); reply[3] = locked; }
            else { reply[0] = (byte)(reply.Length - 1); reply[2] = locked; }
        }

        private void StartStop(byte action)
        {
            if ((action & 0xF0) != 0) return; // power states: always awake
            bool start = (action & 1) != 0, eject = (action & 2) != 0;
            if (eject && start) unloaded = false;
            if (!Ready() || start) return;
            if (!Flush(true)) { Fail(MediumError, WriteError); return; }
            unloaded |= eject;
        }

        private void FormatCapacities(uint allowed)
        {
            Span<byte> reply = Reply(12, allowed);
            reply[3] = 8;
            BinaryPrimitives.WriteUInt32BigEndian(reply[4..], (uint)Math.Min(Medium!.Sectors, uint.MaxValue));
            BinaryPrimitives.WriteUInt32BigEndian(reply[8..], StorageMedium.SectorSize);
            reply[8] = (byte)(unloaded ? 3 : 2); // no medium, or a formatted one
        }

        private void Capacity(ReadOnlySpan<byte> command)
        {
            if (!Ready()) return;
            if ((command[8] & 1) == 0 && Long(command, 2) != 0) { Fail(IllegalRequest, InvalidField); return; }
            Span<byte> reply = Reply(8, 8);
            BinaryPrimitives.WriteUInt32BigEndian(reply, (uint)Math.Min(Medium!.Sectors - 1, uint.MaxValue));
            BinaryPrimitives.WriteUInt32BigEndian(reply[4..], StorageMedium.SectorSize);
        }

        private void Capacity16(uint allowed)
        {
            if (!Ready()) return;
            Span<byte> reply = Reply(32, allowed);
            BinaryPrimitives.WriteUInt64BigEndian(reply, (ulong)Medium!.Sectors - 1);
            BinaryPrimitives.WriteUInt32BigEndian(reply[8..], StorageMedium.SectorSize);
        }

        private void ReportUnits(uint allowed)
        {
            Span<byte> reply = Reply(16, allowed);
            reply[3] = 8;
        }

        // ---- Sectors -----------------------------------------------------------------------------
        private void ReadWrite(Kind kind, ulong first, uint count)
        {
            if (!Ready() || !InRange(first, count)) return;
            if (kind == Kind.Write && Medium!.ReadOnly) { Fail(DataProtect, WriteProtected); return; }
            ulong bytes = (ulong)count * StorageMedium.SectorSize;
            // More than a command block can ask for.
            if (bytes > uint.MaxValue) { Fail(IllegalRequest, InvalidField); return; }
            transfer = kind;
            sector = (long)first;
            sectorsLeft = count;
            transferLeft = (uint)bytes;
            bufferOffset = bufferLength = 0;
            // A frame for the stick to find its place.
            busyFrames = kind == Kind.Read ? 1 : 0;
        }

        // The next sectors to send.
        private bool FillBuffer()
        {
            if (transfer != Kind.Read || sectorsLeft == 0) return false;
            int count = (int)Math.Min(sectorsLeft, buffer.Length / StorageMedium.SectorSize);
            bufferOffset = 0;
            bufferLength = count * StorageMedium.SectorSize;
            try { Medium!.Read(sector, buffer.AsSpan(0, bufferLength)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                bufferLength = 0;
                Fail(MediumError, ReadError, sector);
                return false;
            }
            sector += count;
            sectorsLeft -= count;
            return true;
        }

        // Puts the whole sectors that have arrived in their place.
        private void StoreBuffer()
        {
            int length = bufferLength & ~(StorageMedium.SectorSize - 1);
            bufferLength = 0;
            if (length == 0 || Medium == null) return;
            Span<byte> data = buffer.AsSpan(0, length);
            busyFrames = 1;
            try
            {
                if (transfer == Kind.Verify)
                {
                    Span<byte> stored = stackalloc byte[StorageMedium.SectorSize];
                    for (int at = 0; at < length; at += stored.Length, sector++)
                    {
                        Medium.Read(sector, stored);
                        if (!stored.SequenceEqual(data.Slice(at, stored.Length))) { Fail(Miscompare, MiscompareInVerify, sector); return; }
                    }
                    return;
                }
                idleFrames = 0;
                if (!Medium.Write(sector, data)) { Fail(DataProtect, WriteProtected, sector); return; }
                sector += length / StorageMedium.SectorSize;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Fail(MediumError, transfer == Kind.Verify ? ReadError : WriteError, sector);
            }
        }

        private void SaveScsi(BinaryWriter writer)
        {
            writer.Write(senseKey); writer.Write(senseCode); writer.Write(senseSector);
            writer.Write(attention); writer.Write(unloaded);
            writer.Write((byte)transfer); writer.Write(sector); writer.Write(sectorsLeft);
        }

        private void LoadScsi(BinaryReader reader)
        {
            senseKey = reader.ReadByte(); senseCode = reader.ReadUInt16(); senseSector = reader.ReadUInt32();
            attention = reader.ReadBoolean(); unloaded = reader.ReadBoolean();
            transfer = (Kind)reader.ReadByte(); sector = reader.ReadInt64(); sectorsLeft = reader.ReadInt64();
        }
    }
}
