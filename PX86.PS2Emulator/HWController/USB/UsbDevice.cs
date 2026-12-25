using System;
using System.Buffers.Binary;

namespace PX86.PS2Emulator.HWController
{
    // A device on a root port: its address and its control pipe. A device adds the requests it
    // knows and the endpoints it has.
    internal abstract class UsbDevice
    {
        // What a transaction gives besides a number of bytes.
        internal const int Nak = -1, Stall = -2, NoAnswer = -3, WrongToggle = -4;

        protected readonly byte[] control = new byte[256];
        protected int controlLength, controlOffset, expectedLength;
        protected byte request, requestType, configuration;
        protected ushort value;
        protected bool controlValid, controlIn, statusStage;
        public byte Address { get; protected set; }

        internal virtual void ResetBus()
        {
            Address = configuration = 0;
            controlValid = statusStage = false;
            controlOffset = controlLength = expectedLength = 0;
        }

        // Once for every frame of the bus.
        internal virtual void Frame() { }

        // One transaction. pid: 0 SETUP, 1 OUT, 2 IN; toggle: the data packet the host sends or
        // expects. More bytes than the packet holds are a babble: the device keeps its place.
        public int Transfer(int endpoint, int pid, Span<byte> packet, int toggle, uint frame) =>
            endpoint == 0 ? Control(pid, packet) : Data(endpoint, pid, packet, toggle, frame);

        // A transaction of another endpoint.
        protected abstract int Data(int endpoint, int pid, Span<byte> packet, int toggle, uint frame);

        // A request has arrived: false stalls it. An answer goes into control and controlLength.
        protected abstract bool Setup(ushort index);

        // The request's last stage is through: now it takes effect.
        protected abstract void CommitControl();

        private int Control(int pid, Span<byte> packet)
        {
            if (pid == 0)
            {
                controlValid = false;
                if (packet.Length != 8) return Stall;
                requestType = packet[0]; request = packet[1];
                value = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
                ushort index = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
                expectedLength = BinaryPrimitives.ReadUInt16LittleEndian(packet[6..]);
                controlOffset = controlLength = 0;
                controlIn = (requestType & 0x80) != 0;
                statusStage = expectedLength == 0;
                // The request itself is always taken; what follows it stalls.
                if (!Setup(index)) return 8;
                controlLength = Math.Min(controlLength, expectedLength);
                controlValid = true;
                return 8;
            }
            if (!controlValid) return Stall;
            // The host may end an answer early with the last stage.
            if (controlIn && pid == 1 && packet.Length == 0) statusStage = true;
            if (statusStage)
            {
                if (pid != (controlIn ? 1 : 2) || (pid == 1 && packet.Length != 0)) return Stall;
                CommitControl();
                controlValid = false;
                return 0;
            }
            if (controlIn)
            {
                if (pid != 2) return Stall;
                int length = Math.Min(packet.Length, controlLength - controlOffset);
                control.AsSpan(controlOffset, length).CopyTo(packet);
                controlOffset += length;
                if (controlOffset == expectedLength || length < packet.Length) statusStage = true;
                return length;
            }
            if (pid != 1 || controlOffset + packet.Length > expectedLength || expectedLength > control.Length) return Stall;
            packet.CopyTo(control.AsSpan(controlOffset));
            controlOffset += packet.Length;
            if (controlOffset == expectedLength) statusStage = true;
            return packet.Length;
        }

        // Answers GET_DESCRIPTOR for a string; the first is the list of languages.
        protected bool StringDescriptor(int id, ushort index, params ReadOnlySpan<string> strings)
        {
            if (index != 0 && index != 0x409 || id > strings.Length) return false;
            if (id == 0) { control[0] = 4; control[1] = 3; control[2] = 9; control[3] = 4; controlLength = 4; return true; }
            controlLength = 2 + System.Text.Encoding.Unicode.GetBytes(strings[id - 1], control.AsSpan(2));
            control[0] = (byte)controlLength; control[1] = 3;
            return true;
        }

        protected bool Answer(ReadOnlySpan<byte> data)
        {
            data.CopyTo(control);
            controlLength = data.Length;
            return true;
        }
    }
}
