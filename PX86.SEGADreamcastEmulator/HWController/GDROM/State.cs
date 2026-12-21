namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class GDROM
    {
        public byte[] DumpState()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            WriteState(writer);
            return stream.ToArray();
        }

        public void LoadState(byte[] stateData)
        {
            using MemoryStream stream = new(stateData, false);
            using BinaryReader reader = new(stream);
            ReadState(reader);
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid GDROM state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put<byte>([status, error, features, intReason, sectorCount, driveSelect, deviceControl, audioStatus]);
            writer.Write(byteCount); writer.Write(intrq); writer.Write((int)phase);
            writer.Write(packet); writer.Write(packetBytes);
            writer.Write(bufferLength); writer.Write(bufferPosition);
            writer.Write(buffer, 0, bufferLength);
            writer.Write(senseKey); writer.Write(senseCode);
            writer.Write(driveState); writer.Write(discFormat); writer.Write(packetDue);
            writer.Write(modeData);
            writer.Write(readFad); writer.Write(readRemaining); writer.Write(readSectorBytes); writer.Write(readSelect); writer.Write(readForm);
            writer.Write(sector); writer.Write(sectorOffset); writer.Write(sectorLength);
            writer.Write(dmaBytes); writer.Write(dmaDue); writer.Write(dmaArmed);
            writer.Write(playFad); writer.Write(playEnd); writer.Write(playRepeat); writer.Write(playStart);
            writer.Write(cdda); writer.Write(cddaPosition);
        }

        internal void ReadState(BinaryReader reader)
        {
            Span<byte> b = stackalloc byte[8];
            reader.Get(b);
            status = b[0]; error = b[1]; features = b[2]; intReason = b[3]; sectorCount = b[4]; driveSelect = b[5]; deviceControl = b[6]; audioStatus = b[7];
            byteCount = reader.ReadUInt16(); intrq = reader.ReadBoolean();
            int p = reader.ReadInt32();
            if (p < 0 || p > (int)Phase.Busy) throw new InvalidDataException("Invalid GD-ROM phase.");
            phase = (Phase)p;
            reader.BaseStream.ReadExactly(packet);
            packetBytes = reader.Count(packet.Length);
            bufferLength = reader.Count(buffer.Length);
            bufferPosition = reader.Count(bufferLength);
            reader.BaseStream.ReadExactly(buffer, 0, bufferLength);
            senseKey = reader.ReadInt32(); senseCode = reader.ReadInt32();
            driveState = reader.ReadInt32(); discFormat = reader.ReadInt32(); packetDue = reader.ReadUInt64();
            reader.BaseStream.ReadExactly(modeData);
            readFad = reader.ReadInt32(); readRemaining = reader.ReadInt32(); readSectorBytes = reader.ReadInt32();
            readSelect = reader.ReadInt32(); readForm = reader.ReadInt32();
            if (readSectorBytes < 0 || readSectorBytes > 2352 || readSelect is < 0 or > 15 || readForm is < 0 or > 4)
                throw new InvalidDataException("Invalid GD-ROM read state.");
            reader.BaseStream.ReadExactly(sector);
            sectorOffset = reader.Count(sector.Length); sectorLength = reader.Count(sector.Length);
            dmaBytes = reader.ReadUInt32(); dmaDue = reader.ReadUInt64(); dmaArmed = reader.ReadBoolean();
            playFad = reader.ReadInt32(); playEnd = reader.ReadInt32(); playRepeat = reader.ReadInt32(); playStart = reader.ReadInt32();
            reader.BaseStream.ReadExactly(cdda);
            cddaPosition = reader.Count(cdda.Length);
        }
    }
}
