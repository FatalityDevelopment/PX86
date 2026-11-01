using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        private void MagicGateWriteData()
        {
            byte[] p = sParam.ToArray();

            if (mgSize + p.Length > mgMaxSize || mgSize + p.Length > mgBuffer.Length)
            {
                sResult.Enqueue(0x80);
                return;
            }

            NativeHelpers.CopyUnmanaged(p, 0u, mgBuffer, (uint)mgSize, (uint)p.Length);
            mgSize += p.Length;
            sResult.Enqueue(0x00);
        }

        private void MagicGateReadData()
        {
            int count = Math.Min(16, mgSize);
            for (int i = 0; i < count; i++)
                sResult.Enqueue(mgBuffer[i]);

            if (count > 0)
            {
                NativeHelpers.CopyUnmanaged(mgBuffer, (uint)count, mgBuffer, 0u, (uint)(mgSize - count));
                Array.Clear(mgBuffer, mgSize - count, count);
                mgSize -= count;
            }
        }

        private void MagicGateWriteHeaderStart()
        {
            byte[] p = sParam.ToArray();
            mgSize = 0;
            mgDataType = 1;
            mgMaxSize = p.Length >= 3 ? (p[1] | (p[2] << 8)) : 0;
            if (mgMaxSize > mgBuffer.Length)
                mgMaxSize = mgBuffer.Length;

            Array.Clear(mgBuffer, 0, mgBuffer.Length);
            Array.Clear(mgKbit, 0, mgKbit.Length);
            Array.Clear(mgKcon, 0, mgKcon.Length);
            sResult.Enqueue(0x00);
        }

        private void MagicGateWriteDataInLength()
        {
            byte[] p = sParam.ToArray();
            mgSize = 0;
            mgDataType = 0;
            mgMaxSize = p.Length >= 2 ? (p[0] | (p[1] << 8)) : 0;
            if (mgMaxSize > mgBuffer.Length)
                mgMaxSize = mgBuffer.Length;

            Array.Clear(mgBuffer, 0, mgBuffer.Length);
            sResult.Enqueue(0x00);
        }

        private void MagicGateWriteDataOutLength()
        {
            byte[] p = sParam.ToArray();
            int expected = p.Length >= 2 ? (p[0] | (p[1] << 8)) : 0;

            if (expected == mgSize && mgDataType == 0)
            {
                mgMaxSize = 0;
                sResult.Enqueue(0x00);
            }
            else
                sResult.Enqueue(0x80);
        }

        private void MagicGateReadBitLength()
        {
            int bitOffset = MagicGateBitOffset();
            if (bitOffset < 0 || bitOffset + 5 > mgSize || bitOffset >= mgBuffer.Length)
            {
                sResult.Enqueue(0x80);
                sResult.Enqueue(0x00);
                sResult.Enqueue(0x00);
                return;
            }

            int blocks = mgBuffer[bitOffset + 4];
            int copyLength = 8 + (16 * blocks);
            if (copyLength < 0 || bitOffset + copyLength > mgSize || copyLength > mgBuffer.Length)
            {
                sResult.Enqueue(0x80);
                sResult.Enqueue(0x00);
                sResult.Enqueue(0x00);
                return;
            }

            NativeHelpers.CopyUnmanaged(mgBuffer, (uint)bitOffset, mgBuffer, 0u, (uint)copyLength);
            mgMaxSize = 0;
            mgSize = copyLength;

            sResult.Enqueue((byte)(mgDataType == 1 ? 0x00 : 0x80));
            sResult.Enqueue((byte)(mgSize & 0xFF));
            sResult.Enqueue((byte)((mgSize >> 8) & 0xFF));
        }

        private int MagicGateBitOffset()
        {
            if (mgSize < 0x20)
                return -1;

            int count = ReadU16LE(mgBuffer, 0x1A);
            int offset = 0x20 + (count * 0x10);

            int flags = ReadU16LE(mgBuffer, 0x18);
            if ((flags & 1) != 0)
            {
                if (offset < 0 || offset >= mgSize)
                    return -1;
                offset += mgBuffer[offset];
            }

            if ((flags & 0xF000) == 0)
                offset += 8;

            offset += 0x20;

            if (offset < 0 || offset + 0x18 > mgSize || offset + 0x18 > mgBuffer.Length)
                return -1;

            NativeHelpers.CopyUnmanaged(mgBuffer, (uint)(offset - 0x20), mgKbit, 0u, (uint)Math.Min(16, mgKbit.Length));
            NativeHelpers.CopyUnmanaged(mgBuffer, (uint)(offset - 0x10), mgKcon, 0u, (uint)Math.Min(16, mgKcon.Length));
            return offset;
        }

        private void MagicGateFinalizeAuth()
        {
            if (mgDataType == 1)
            {
                int headerSize = ReadU16LE(mgBuffer, 0x14);
                if (mgMaxSize != mgSize || mgSize < 0x20 || mgSize != headerSize)
                {
                    sResult.Enqueue(0x80);
                    return;
                }

                int bitOffset = MagicGateBitOffset();
                if (bitOffset < 0x20 || bitOffset > mgBuffer.Length || bitOffset + 8 > mgSize)
                {
                    sResult.Enqueue(0x80);
                    return;
                }

                int blocks = ReadU16LE(mgBuffer, bitOffset + 4);
                int expectedEnd = (blocks * 16) + bitOffset + 8 + 16;
                if (mgBuffer[bitOffset + 5] != 0 ||
                    mgBuffer[bitOffset + 6] != 0 ||
                    mgBuffer[bitOffset + 7] != 0 ||
                    expectedEnd != headerSize)
                {
                    sResult.Enqueue(0x80);
                    return;
                }
            }

            sResult.Enqueue(0x00);
        }

        private static int ReadU16LE(byte[] buffer, int offset)
        {
            if (buffer == null || offset < 0 || offset + 1 >= buffer.Length)
                return 0;

            return buffer[offset] | (buffer[offset + 1] << 8);
        }




    }
}
