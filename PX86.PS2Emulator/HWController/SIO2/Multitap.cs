using PX86;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal class Multitap
    {
        public static bool MultitapInserted = false;

        private readonly int[] padSlot = { 0, 0 };
        private readonly int[] memcardSlot = { 0, 0 };

        public int GetPadSlot(int port)
        {
            port &= 1;
            return padSlot[port] & 3;
        }

        public int GetMemcardSlot(int port)
        {
            port &= 1;
            return memcardSlot[port] & 3;
        }

        public void Reset()
        {
            for (int i = 0; i < 2; i++)
            {
                padSlot[i] = 0;
                memcardSlot[i] = 0;
            }
        }

        public void Process(Sio2 sio2, int port, int commandLength, int dmaBlockSize, Queue<byte> input, Sio2ByteFifo output)
        {
            port &= 1;

            byte command = input.Count != 0 ? input.Dequeue() : (byte)0x00;

            if (!MultitapInserted)
            {
                sio2.MarkMissingMultitap(port);

                int responseCount = (command == 0x21 || command == 0x22) ? 7 : 6;
                for (int i = 0; i < responseCount; i++)
                    output.Enqueue(0xFF);

                Sio2.DrainInput(input);
                return;
            }

            sio2.MarkPortAccessed();
            sio2.Reg(Sio2.CMD_STAT) |= Sio2.CMD_STAT_NO_DEVICES_MISSING;
            sio2.Reg(Sio2.FIFO_STAT) = 0x00000000;
            sio2.Reg(Sio2.PORT_STAT) = 0x00000000;

            switch (command)
            {
                case 0x12: // PAD_SUPPORT_CHECK
                case 0x13: // MEMCARD_SUPPORT_CHECK
                    output.Enqueue(0xFF);
                    output.Enqueue(0x80);
                    output.Enqueue(0x5A);
                    output.Enqueue(0x04);
                    output.Enqueue(0x00);
                    output.Enqueue(0x5A);
                    Sio2.DrainInput(input);
                    return;

                case 0x21: // SELECT_PAD
                case 0x22: // SELECT_MEMCARD
                    {
                        byte newSlot = input.Count != 0 ? input.Dequeue() : (byte)0xFF;
                        bool valid = newSlot < 4;

                        if (valid)
                        {
                            if (command == 0x21)
                                padSlot[port] = newSlot;
                            else
                                memcardSlot[port] = newSlot;
                        }

                        output.Enqueue(0xFF);
                        output.Enqueue(0x80);
                        output.Enqueue(0x5A);
                        output.Enqueue(0x00);
                        output.Enqueue(0x00);
                        output.Enqueue(valid ? newSlot : (byte)0xFF);
                        output.Enqueue(valid ? (byte)0x5A : (byte)0x66);

                        Sio2.DrainInput(input);
                        return;
                    }

                default:
                    ConsoleOutput.PrintLine(ConsoleColor.DarkYellow,
                        $"[SIO2 MTAP] Unhandled command=0x{command:X2}, draining as missing");
                    output.Enqueue(0xFF);
                    Sio2.DrainInputAsMissing(input, output);
                    return;
            }
        }

        public byte[] DumpState()
        {
            byte[] data = new byte[16];
            int offset = 0;

            for (int i = 0; i < 2; i++)
            {
                int v = padSlot[i];
                data[offset++] = (byte)v;
                data[offset++] = (byte)(v >> 8);
                data[offset++] = (byte)(v >> 16);
                data[offset++] = (byte)(v >> 24);
            }

            for (int i = 0; i < 2; i++)
            {
                int v = memcardSlot[i];
                data[offset++] = (byte)v;
                data[offset++] = (byte)(v >> 8);
                data[offset++] = (byte)(v >> 16);
                data[offset++] = (byte)(v >> 24);
            }

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            for (int i = 0; i < 2; i++)
            {
                padSlot[i] = stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24);
                offset += 4;
            }

            for (int i = 0; i < 2; i++)
            {
                memcardSlot[i] = stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24);
                offset += 4;
            }
        }
    }
}
