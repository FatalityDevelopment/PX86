using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    internal class Sio
    {
        private HWController hw;

        public Sio(HWController HW)
        {
            hw = HW;
        }

        // IOP SIO registers (PS1/PS2 style serial block)
        // base around 0x1F801040
        private static int IDX(int off) => off >> 2;

        private const int DATA = 0x1040;
        private const int STAT = 0x1044;
        private const int MODE = 0x1048;
        private const int CTRL = 0x104A;
        private const int BAUD = 0x104E;

        // simple status bits (starter)
        private const uint STAT_RX_RDY = 0x0002;
        private const uint STAT_TX_RDY = 0x0001;
        private const uint STAT_IRQ = 0x0200;

        private byte pendingRx;
        private bool hasPendingRx;

        internal void WriteState(System.IO.BinaryWriter writer)
        {
            writer.Write(pendingRx);
            writer.Write(hasPendingRx);
        }

        internal void ReadState(System.IO.BinaryReader reader)
        {
            pendingRx = reader.ReadByte();
            hasPendingRx = reader.ReadBoolean();
        }

        public void Reset()
        {
            pendingRx = 0;
            hasPendingRx = false;
            RAM.IOP_HW_REGS[IDX(DATA)] = 0;
            RAM.IOP_HW_REGS[IDX(STAT)] = STAT_TX_RDY;
            RAM.IOP_HW_REGS[IDX(MODE)] = 0;
            RAM.IOP_HW_REGS[IDX(CTRL)] = 0;
            RAM.IOP_HW_REGS[IDX(BAUD)] = 0;
        }

        // Event-driven: called from the IOP HW write path when SIO1 DATA (0x1F801040)
        // is written. The device consumes the TX byte and immediately presents its RX
        // response + raises the SIO interrupt. No periodic tick.
        public void WriteData(byte tx)
        {
            HandleTransmit(tx);

            if (hasPendingRx)
            {
                RAM.IOP_HW_REGS[IDX(DATA)] =
                    (RAM.IOP_HW_REGS[IDX(DATA)] & 0xFFFFFF00) | pendingRx;

                uint stat = RAM.IOP_HW_REGS[IDX(STAT)];
                stat |= STAT_RX_RDY;
                stat |= STAT_IRQ;
                RAM.IOP_HW_REGS[IDX(STAT)] = stat;

                IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.SIO0);

                hasPendingRx = false;
            }
        }

        private void HandleTransmit(byte tx)
        {
            // starter controller handshake examples

            switch (tx)
            {
                case 0x01:
                    // poll controller
                    QueueRx(0xFF);
                    break;

                case 0x42:
                    // standard pad command
                    QueueRx(0x41);
                    break;

                default:
                    QueueRx(0x00);
                    break;
            }
        }

        private void QueueRx(byte value)
        {
            pendingRx = value;
            hasPendingRx = true;
        }
    }
}
