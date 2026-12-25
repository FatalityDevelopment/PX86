using PX86;
using System;
using System.Buffers.Binary;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    // A storage stick: SCSI commands (UsbStorage_Scsi.cs) in bulk-only transport. A command block
    // comes in on the OUT endpoint, its data goes over one of the two, and a status block ends it.
    internal sealed partial class UsbStorage : UsbDevice
    {
        private const int PacketSize = 64, InEndpoint = 1, OutEndpoint = 2;
        private const uint CommandSignature = 0x43425355, StatusSignature = 0x53425355;
        private const byte Passed = 0, Failed = 1, PhaseError = 2;
        // Written data goes to the host after a second without a write. What is in the middle of a
        // change waits for the rest, five seconds more at most.
        private const int FlushFrames = 1000, LastFlushFrames = 6000;

        private enum Stage : byte { Command, DataOut, DataIn, Status }

        internal StorageMedium? Medium { get; private set; }

        private Stage stage;
        private uint tag, residue, hostLeft; // hostLeft: what the host still wants to transfer
        private byte status;
        private uint transferLeft;           // what the command still has or takes
        private bool haltedIn, haltedOut, resetNeeded;
        private int toggleIn, toggleOut, busyFrames;
        private ushort controlIndex;
        // The part of the data that is between the bus and the medium.
        private readonly byte[] buffer = new byte[0x10000];
        private int bufferOffset, bufferLength;
        private int idleFrames;
        private bool flushFailed;

        internal void Insert(StorageMedium medium)
        {
            Medium = medium;
            flushFailed = false;
            idleFrames = 0;
            PowerOn();
        }

        // Pulled out: whole sectors that arrived are kept, and everything goes to the host.
        internal void Remove()
        {
            if (Medium == null) return;
            EndTransfer();
            if (!Flush(true))
                try { Medium.Rescue(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "[USB] Written data is lost: " + error.Message);
                }
            Medium.Dispose();
            Medium = null;
        }

        internal void PowerOn()
        {
            base.ResetBus();
            ClearTransport();
            resetNeeded = haltedIn = haltedOut = false;
            toggleIn = toggleOut = 0;
            PowerOnScsi();
        }

        internal override void ResetBus()
        {
            base.ResetBus();
            EndTransfer();
            resetNeeded = haltedIn = haltedOut = false;
            toggleIn = toggleOut = 0;
        }

        internal override void Frame()
        {
            if (busyFrames != 0) busyFrames--;
            if (Medium is not { Dirty: true }) return;
            idleFrames++;
            if (idleFrames is FlushFrames or LastFlushFrames) Flush(idleFrames == LastFlushFrames);
        }

        internal bool FlushMedium() => Flush(false);

        private bool Flush(bool last)
        {
            if (Medium is not { Dirty: true }) return true;
            try
            {
                Medium.Flush(last);
                flushFailed = false;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!flushFailed || last) ConsoleOutput.PrintLine(ConsoleColor.Red, "[USB] Storage could not be written: " + error.Message);
                flushFailed = true;
                return false;
            }
        }

        private void ClearTransport()
        {
            stage = Stage.Command;
            residue = hostLeft = transferLeft = 0;
            bufferOffset = bufferLength = busyFrames = 0;
        }

        private void EndTransfer()
        {
            if (stage == Stage.DataOut) StoreBuffer();
            ClearTransport();
        }

        // ---- Control requests --------------------------------------------------------------------
        private static readonly byte[] DeviceDescriptor =
            { 18, 1, 0x10, 1, 0, 0, 0, PacketSize, 0, 0, 1, 0, 0, 1, 1, 2, 3, 1 };
        private static readonly byte[] ConfigurationDescriptor =
        {
            9, 2, 32, 0, 1, 1, 0, 0x80, 50,
            9, 4, 0, 0, 2, 8, 6, 0x50, 0, // mass storage, SCSI commands, bulk-only transport
            7, 5, 0x80 | InEndpoint, 2, PacketSize, 0, 0,
            7, 5, OutEndpoint, 2, PacketSize, 0, 0
        };
        private const string Serial = "505838360001";

        protected override bool Setup(ushort index)
        {
            controlIndex = index;
            bool endpoint = index is (0x80 | InEndpoint) or OutEndpoint;
            switch (requestType << 8 | request)
            {
                case 0x8000: return value == 0 && index == 0 && Answer([0, 0]);
                case 0x8100: return value == 0 && index == 0 && configuration != 0 && Answer([0, 0]);
                case 0x8200:
                    if (value != 0) return false;
                    if ((index & 0x7F) == 0) return Answer([0, 0]);
                    return endpoint && configuration != 0 && Answer([(byte)((index == OutEndpoint ? haltedOut : haltedIn) ? 1 : 0), 0]);
                // The halt of the control pipe ends by itself.
                case 0x0201: return value == 0 && expectedLength == 0 && ((index & 0x7F) == 0 || endpoint && configuration != 0);
                case 0x0203: return value == 0 && expectedLength == 0 && endpoint && configuration != 0;
                case 0x0005: return value < 128 && index == 0 && expectedLength == 0;
                case 0x8006:
                    return (value >> 8) switch
                    {
                        1 => (value & 255) == 0 && Answer(DeviceDescriptor),
                        2 => (value & 255) == 0 && Answer(ConfigurationDescriptor),
                        3 => StringDescriptor(value & 255, index, "PX86", "USB Storage", Serial),
                        _ => false
                    };
                case 0x8008: return value == 0 && index == 0 && Answer([configuration]);
                case 0x0009: return value <= 1 && index == 0 && expectedLength == 0;
                case 0x810A: return value == 0 && index == 0 && configuration != 0 && Answer([0]);
                case 0x010B: return value == 0 && index == 0 && configuration != 0 && expectedLength == 0;
                case 0xA1FE: return value == 0 && index == 0 && configuration != 0 && Answer([0]); // the highest unit
                case 0x21FF: return value == 0 && index == 0 && configuration != 0 && expectedLength == 0;
                default: return false;
            }
        }

        protected override void CommitControl()
        {
            switch (requestType << 8 | request)
            {
                case 0x0005: Address = (byte)value; break;
                case 0x0009:
                    EndTransfer();
                    configuration = (byte)value;
                    goto case 0x010B;
                case 0x010B:
                    haltedIn = haltedOut = resetNeeded;
                    toggleIn = toggleOut = 0;
                    break;
                // After a command block that made no sense both halts stay until the reset.
                case 0x0201 when controlIndex == OutEndpoint: haltedOut = resetNeeded; toggleOut = 0; break;
                case 0x0201 when controlIndex == (0x80 | InEndpoint): haltedIn = resetNeeded; toggleIn = 0; break;
                case 0x0203: if (controlIndex == OutEndpoint) haltedOut = true; else haltedIn = true; break;
                // The reset leaves halts and toggles; the host clears them next.
                case 0x21FF: EndTransfer(); resetNeeded = false; break;
            }
        }

        // ---- Bulk endpoints ----------------------------------------------------------------------
        protected override int Data(int endpoint, int pid, Span<byte> packet, int toggle, uint frame)
        {
            if (configuration == 0) return NoAnswer;
            int result;
            if (endpoint == OutEndpoint && pid == 1)
            {
                if (haltedOut) return Stall;
                if (packet.Length > PacketSize) return NoAnswer;
                // The packet of before once more: taken, and forgotten.
                if (toggle != toggleOut) return packet.Length;
                result = Receive(packet);
                if (result >= 0) toggleOut ^= 1;
                else if (result == Stall) haltedOut = true;
                return result;
            }
            if (endpoint != InEndpoint || pid != 2) return NoAnswer;
            if (haltedIn) return Stall;
            result = Send(packet);
            if (result == Stall) haltedIn = true;
            if (result < 0 || result > packet.Length) return result;
            toggleIn ^= 1;
            return toggle == toggleIn ? WrongToggle : result;
        }

        private int Receive(ReadOnlySpan<byte> packet)
        {
            if (stage == Stage.Command)
            {
                if (Begin(packet)) return packet.Length;
                resetNeeded = haltedIn = true;
                return Stall;
            }
            if (stage != Stage.DataOut || busyFrames != 0) return Nak;
            // The command takes no more.
            if (transferLeft == 0) { stage = Stage.Status; return Stall; }
            int length = (int)Math.Min((uint)packet.Length, transferLeft);
            packet[..length].CopyTo(buffer.AsSpan(bufferLength));
            bufferLength += length;
            transferLeft -= (uint)length;
            residue -= (uint)length;
            hostLeft -= Math.Min(hostLeft, (uint)packet.Length);
            if (bufferLength == buffer.Length || transferLeft == 0 || hostLeft == 0) StoreBuffer();
            if (hostLeft == 0) stage = Stage.Status;
            return packet.Length;
        }

        private int Send(Span<byte> packet)
        {
            if (stage is Stage.Command or Stage.DataOut || busyFrames != 0) return Nak;
            if (stage == Stage.Status)
            {
                if (packet.Length < 13) return 13;
                BinaryPrimitives.WriteUInt32LittleEndian(packet, StatusSignature);
                BinaryPrimitives.WriteUInt32LittleEndian(packet[4..], tag);
                BinaryPrimitives.WriteUInt32LittleEndian(packet[8..], residue);
                packet[12] = status;
                stage = Stage.Command;
                return 13;
            }
            // A failed command stops here; a shorter answer is filled up, and the residue tells.
            if (transferLeft == 0 && status != Passed) { stage = Stage.Status; return Stall; }
            int length = (int)Math.Min(PacketSize, hostLeft);
            if (length > packet.Length) return length;
            int filled = 0;
            while (filled < length && transferLeft != 0)
            {
                if (bufferOffset == bufferLength && !FillBuffer())
                {
                    // The error ends the data after what is already in this packet.
                    transferLeft = 0;
                    if (filled != 0) break;
                    stage = Stage.Status;
                    return Stall;
                }
                int part = Math.Min(length - filled, bufferLength - bufferOffset);
                buffer.AsSpan(bufferOffset, part).CopyTo(packet[filled..]);
                bufferOffset += part;
                filled += part;
                transferLeft -= (uint)part;
                residue -= (uint)part;
            }
            packet[filled..length].Clear();
            hostLeft -= (uint)length;
            if (hostLeft == 0) stage = Stage.Status;
            return length;
        }

        // A command block. False when it is none: only a reset helps then.
        private bool Begin(ReadOnlySpan<byte> block)
        {
            if (block.Length != 31 || BinaryPrimitives.ReadUInt32LittleEndian(block) != CommandSignature ||
                (block[12] & 0x7F) != 0 || (block[13] & 0xF0) != 0 || block[14] is 0 or > 16) return false;
            ClearTransport();
            tag = BinaryPrimitives.ReadUInt32LittleEndian(block[4..]);
            residue = hostLeft = BinaryPrimitives.ReadUInt32LittleEndian(block[8..]);
            bool toHost = (block[12] & 0x80) != 0;
            status = Passed;
            Execute(block.Slice(15, 16), block[13], out bool sends);
            // The host and the command want different things: nothing is written, and at most what
            // the host asked for is sent.
            if (transferLeft != 0 && (sends != toHost || transferLeft > hostLeft))
            {
                status = PhaseError;
                transferLeft = sends && toHost ? hostLeft : 0;
            }
            stage = hostLeft == 0 ? Stage.Status : toHost ? Stage.DataIn : Stage.DataOut;
            return true;
        }

        // ---- Save states -------------------------------------------------------------------------
        internal void Save(BinaryWriter writer)
        {
            writer.Write(Address); writer.Write(configuration);
            writer.Write(controlLength); writer.Write(controlOffset); writer.Write(expectedLength);
            writer.Write(request); writer.Write(requestType); writer.Write(value); writer.Write(controlIndex);
            writer.Write(controlValid); writer.Write(controlIn); writer.Write(statusStage); writer.Write(control);
            writer.Write((byte)stage); writer.Write(tag); writer.Write(residue); writer.Write(hostLeft);
            writer.Write(status); writer.Write(transferLeft);
            writer.Write(haltedIn); writer.Write(haltedOut); writer.Write(resetNeeded);
            writer.Write((byte)toggleIn); writer.Write((byte)toggleOut); writer.Write(busyFrames);
            SaveScsi(writer);
            writer.Write(bufferOffset); writer.Write(bufferLength); writer.Write(buffer, 0, bufferLength);
        }

        internal bool Load(BinaryReader reader)
        {
            Address = reader.ReadByte(); configuration = reader.ReadByte();
            controlLength = reader.ReadInt32(); controlOffset = reader.ReadInt32(); expectedLength = reader.ReadInt32();
            request = reader.ReadByte(); requestType = reader.ReadByte(); value = reader.ReadUInt16(); controlIndex = reader.ReadUInt16();
            controlValid = reader.ReadBoolean(); controlIn = reader.ReadBoolean(); statusStage = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(control);
            stage = (Stage)reader.ReadByte(); tag = reader.ReadUInt32(); residue = reader.ReadUInt32(); hostLeft = reader.ReadUInt32();
            status = reader.ReadByte(); transferLeft = reader.ReadUInt32();
            haltedIn = reader.ReadBoolean(); haltedOut = reader.ReadBoolean(); resetNeeded = reader.ReadBoolean();
            toggleIn = reader.ReadByte() & 1; toggleOut = reader.ReadByte() & 1; busyFrames = reader.ReadInt32();
            LoadScsi(reader);
            bufferOffset = reader.ReadInt32(); bufferLength = reader.ReadInt32();
            if (Address > 127 || configuration > 1 || stage > Stage.Status || busyFrames is < 0 or > 1000 ||
                controlLength < 0 || controlLength > control.Length || controlOffset < 0 || controlOffset > control.Length ||
                expectedLength is < 0 or > 65535 || transferLeft > hostLeft || hostLeft > residue ||
                bufferLength < 0 || bufferLength > buffer.Length || bufferOffset < 0 || bufferOffset > bufferLength) return false;
            reader.BaseStream.ReadExactly(buffer.AsSpan(0, bufferLength));
            return true;
        }
    }
}
