using System.Runtime.InteropServices;

namespace PX86.PS1Emulator.HWController
{
    public sealed partial class SIO
    {
        internal void DumpState(BinaryWriter writer)
        {
            Pad pad = pads[0];
            writer.Write(position);
            writer.Write(pad.responseLength);
            writer.Write(cardSelected);
            writer.Write(pad.analogMode);
            writer.Write(pad.configMode);
            writer.Write(pad.analogLocked);
            writer.Write(ackPending);
            writer.Write(pad.padCommand);
            writer.Write(pad.padWatchdog);
            writer.Write(ackCycles);
            writer.Write(MemoryMarshal.AsBytes(read.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(count.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(transmitCycles.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(transmit.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(pad.padResponse.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(pad.motorMap.AsSpan()));
            for (int y = 0; y < receive.GetLength(0); y++)
                for (int x = 0; x < receive.GetLength(1); x++)
                    writer.Write(receive[y, x]);
            foreach (MemoryCard card in cards)
                card.DumpState(writer);
            pad = pads[1];
            writer.Write(pad.responseLength);
            writer.Write(pad.analogMode);
            writer.Write(pad.configMode);
            writer.Write(pad.analogLocked);
            writer.Write(pad.padCommand);
            writer.Write(pad.padWatchdog);
            writer.Write(pad.padResponse);
            writer.Write(pad.motorMap);
            writer.Write(controller1Port);
            writer.Write(pads[0].connected);
        }

        internal void LoadState(BinaryReader reader, int version)
        {
            Pad pad = pads[0];
            position = reader.ReadInt32();
            pad.responseLength = reader.ReadInt32();
            cardSelected = reader.ReadBoolean();
            pad.analogMode = reader.ReadBoolean();
            pad.configMode = reader.ReadBoolean();
            pad.analogLocked = reader.ReadBoolean();
            ackPending = reader.ReadBoolean();
            pad.padCommand = reader.ReadByte();
            pad.padWatchdog = reader.ReadInt64();
            ackCycles = reader.ReadInt64();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(read.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(count.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(transmitCycles.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(transmit.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(pad.padResponse.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(pad.motorMap.AsSpan()));
            for (int y = 0; y < receive.GetLength(0); y++)
                for (int x = 0; x < receive.GetLength(1); x++)
                    receive[y, x] = reader.ReadByte();
            foreach (MemoryCard card in cards)
                card.LoadState(reader);
            pad.seenAnalogSequence = Volatile.Read(ref pad.analogSequence);
            pad = pads[1];
            pad.responseLength = 0;
            pad.analogMode = pad.configMode = pad.analogLocked = false;
            pad.padCommand = 0;
            pad.padWatchdog = 0;
            Array.Clear(pad.padResponse);
            Array.Fill(pad.motorMap, (byte)0xFF);
            if (version >= 8)
            {
                pad.responseLength = reader.ReadInt32();
                pad.analogMode = reader.ReadBoolean();
                pad.configMode = reader.ReadBoolean();
                pad.analogLocked = reader.ReadBoolean();
                pad.padCommand = reader.ReadByte();
                pad.padWatchdog = reader.ReadInt64();
                reader.BaseStream.ReadExactly(pad.padResponse);
                reader.BaseStream.ReadExactly(pad.motorMap);
            }
            pad.seenAnalogSequence = Volatile.Read(ref pad.analogSequence);
            controller1Port = version >= 10 ? reader.ReadInt32() : 1;
            pads[0].connected = version < 10 || reader.ReadBoolean();
            if (controller1Port is not (1 or 2)) throw new InvalidDataException("Invalid controller port.");
            if (pads[0].responseLength is < 0 or > 9 || pad.responseLength is < 0 or > 9)
                throw new InvalidDataException("Invalid controller response length.");
            for (int i = 0; i < 2; i++)
                if (read[i] is < 0 or > 7 || count[i] is < 0 or > 8)
                    throw new InvalidDataException("Invalid SIO FIFO.");
        }
    }
}
