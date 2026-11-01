using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal partial class MemoryCard
    {
        private void ReplyAuthF3(Queue<byte> input, Sio2ByteFifo output)
        {
            DrainInput(input);

            if (!Inserted)
            {
                output.Enqueue(0xFF);
                output.Enqueue(0xFF);
                output.Enqueue(0xFF);
                output.Enqueue(0xFF);
                return;
            }

            terminator = 0x55;
            output.Enqueue(0x00);
            output.Enqueue(0x2B);
            output.Enqueue(terminator);
        }

        private void ReplyAuthF7(Queue<byte> input, Sio2ByteFifo output)
        {
            DrainInput(input);
            output.Enqueue(0x00);
            output.Enqueue(0x2B);
            output.Enqueue(terminator);
        }

        private void ReplyAuthXor(Queue<byte> input, Sio2ByteFifo output)
        {
            byte mode = input.Count > 0 ? input.Dequeue() : (byte)0x00;

            switch (mode)
            {
                case 0x01:
                case 0x02:
                case 0x04:
                case 0x0F:
                case 0x11:
                case 0x13:
                    output.Enqueue(0x00);
                    output.Enqueue(0x2B);
                    byte xor = 0x00;
                    for (int i = 0; i < 8; i++)
                    {
                        byte value = input.Count > 0 ? input.Dequeue() : (byte)0x00;
                        xor ^= value;
                        output.Enqueue(0x00);
                    }
                    output.Enqueue(xor);
                    output.Enqueue(terminator);
                    DrainInput(input);
                    return;

                case 0x06:
                case 0x07:
                case 0x0B:
                    DrainInput(input);
                    AppendZeros(output, 10);
                    output.Enqueue(0x2B);
                    output.Enqueue(terminator);
                    return;

                case 0x00:
                case 0x03:
                case 0x05:
                case 0x08:
                case 0x09:
                case 0x0A:
                case 0x0C:
                case 0x0D:
                case 0x0E:
                case 0x10:
                case 0x12:
                case 0x14:
                default:
                    DrainInput(input);
                    output.Enqueue(0x00);
                    output.Enqueue(0x2B);
                    output.Enqueue(terminator);
                    return;
            }
        }

    }
}
