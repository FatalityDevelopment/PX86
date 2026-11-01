using PX86;
using System;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal sealed partial class Controller
    {
        private readonly int portIndex;
        private readonly bool defaultInserted;

        public bool Inserted { get; set; }

        private bool configMode;
        private bool analogMode;
        // DualShock2 pressure mode (pad ID 0x79): entered when 0x4F selects all 18
        // response bytes (mask 0x03FFFF). Poll then carries the 12 pressure bytes after
        // the sticks, and games that enabled it read button presses from THOSE bytes.
        private bool pressureMode;
        private uint responseBytes;
        private bool analogLocked;
        private ulong lastAnalogToggleSequence;
        private byte currentCommand;
        private int commandBytesReceived;
        private byte lastModeByte;
        private ushort lastPolledButtons = 0xFFFF;
        private readonly byte[] motorMap = { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };

        // A poll response is laid out as [0xFF][padId][0x5A][buttons_lo][buttons_hi]...
        // so the button data starts 3 bytes past the response header.
        private const int PollButtonByteOffset = 3;

        // Offset of this pad's button bytes within the SIO2 output FIFO for the
        // poll currently in flight (-1 when none). Resolved to an absolute IOP
        // address by the SIO2 receive-DMA via ResolvePollAddress().
        private int pendingPollFifoOffset = -1;

        // Retained for debugging: the IOP RAM address the SIO2 DMA last wrote
        // this pad's button bytes to, and the button bits that were written.
        public uint LastPollAddress { get; private set; }
        public ushort LastPollButtons { get; private set; } = 0xFFFF;

        private uint reportedPollAddress;
        private ushort reportedPollButtons = 0xFFFF;

        // Poll() is called once per response byte (indices 0-5) within a single poll
        // transaction, but the pad state can't change mid-transaction -- cache the
        // snapshot when returning the pad ID and reuse it instead of re-locking
        // and re-walking KeyboardPad's button map 6x per poll, every frame, per pad.
        private PadSnapshot cachedPollSnapshot;

        public Controller(int portIndex, bool inserted)
        {
            this.portIndex = portIndex;
            defaultInserted = inserted;
            Inserted = inserted;
            lastAnalogToggleSequence = KeyboardPad.AnalogToggleSequence;
        }

        public void Reset()
        {
            Inserted = defaultInserted;
            FullReset();
        }

        private void FullReset()
        {
            configMode = false;
            // Default to analog (DualShock2, ID 0x73) as if the ANALOG button/LED were on.
            // Preserve the existing startup mode; the keyboard Analog button and the
            // game's SetMode (0x44) command can change it after startup.
            analogMode = true;
            pressureMode = false;
            responseBytes = 0;
            analogLocked = false;
            lastAnalogToggleSequence = KeyboardPad.AnalogToggleSequence;
            currentCommand = 0;
            commandBytesReceived = 0;
            lastModeByte = 0;

            for (int i = 0; i < motorMap.Length; i++)
                motorMap[i] = 0xFF;
        }

        private void SoftReset()
        {
            currentCommand = 0;
            commandBytesReceived = 1;
            lastModeByte = 0;
        }

        public void Process(Sio2 sio2, int port, int commandLength, int dmaBlockSize, Queue<byte> input, Sio2ByteFifo output)
        {
            if (!Inserted)
            {
                sio2.MarkMissingDevice(port);
                output.Enqueue(0xFF);

                while (input.Count != 0)
                {
                    input.Dequeue();
                    output.Enqueue(0xFF);
                }

                return;
            }

            sio2.MarkPortAccessed();
            sio2.Reg(Sio2.CMD_STAT) |= Sio2.CMD_STAT_NO_DEVICES_MISSING;
            sio2.Reg(Sio2.PORT_STAT) = 0x00000000;
            sio2.Reg(Sio2.FIFO_STAT) = 0x00000000;

            output.Enqueue(0xFF);
            SoftReset();

            while (input.Count != 0)
            {
                byte value = input.Dequeue();
                output.Enqueue(SendCommandByte(value));
            }
        }

    }
}
