using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal partial class Sio2
    {
        public static bool TracePadState = false;
        public static Sio2 instance;

        private const uint IOP_HW_BASE = 0x1F801000;
        private const uint SIO2_BASE = 0x1F808200;
        private const uint SIO2_HW_OFF = SIO2_BASE - IOP_HW_BASE;

        internal const uint CTRL = 0x68;
        internal const uint CMD_STAT = 0x6C;
        internal const uint PORT_STAT = 0x70;
        internal const uint FIFO_STAT = 0x74;
        internal const uint FIFO_TX_POS = 0x78;
        internal const uint FIFO_RX_POS = 0x7C;
        internal const uint ISTAT = 0x80;

        private const uint DMA11_MADR = 0x540;
        private const uint DMA12_MADR = 0x550;

        internal const uint CMD_STAT_DISCONNECTED = 0x0001D100;
        internal const uint CMD_STAT_CONNECTED = 0x00001100;
        internal const uint CMD_STAT_NO_DEVICES_MISSING = 0x00001000;
        internal const uint CMD_STAT_PORT_1_MISSING = 0x0001D000;
        internal const uint CMD_STAT_PORT_2_MISSING = 0x0002D000;
        internal const uint CMD_STAT_ONE_PORT_OPEN = 0x00000100;
        internal const uint CMD_STAT_TWO_PORTS_OPEN = 0x00000200;

        private readonly Queue<byte> fifoIn = new();
        private readonly SIO2.Sio2ByteFifo fifoOut = new();
        private byte[] dma11InputScratch = new byte[256];
        private readonly Queue<byte> commandScratch = new();
        internal readonly SIO2.Controller[,] controllers = new SIO2.Controller[2, 4];
        private readonly SIO2.Multitap multitap = new();
        private readonly SIO2.Infrared infrared = new();
        internal readonly SIO2.MemoryCard[,] memoryCards = new SIO2.MemoryCard[2, 4];

        private int queuePosition;
        private bool queueRead;
        private bool queueComplete;
        private int commandLength;
        private int dmaBlockSize;
        private int port;

        private bool dma12Pending;
        private uint dma12Madr;
        private uint dma12Bcr;
        private uint dma12Chcr;
        private int dma12CompletionDelay;
        private bool dma11Streaming;
        private uint dma11StreamingBlockBytes;

        private readonly uint[] portCtrl0 = new uint[4];
        private readonly uint[] portCtrl1 = new uint[4];
        private uint dataIn;
        private uint dataOut;
        private HWController hw;
        private const uint MemoryCardDirectoryFlushDelayTicks = 500000;
        private readonly ulong[] memoryCardLastWriteTick = new ulong[8];
        private readonly bool[] memoryCardFlushScheduled = new bool[8];
        private readonly Action<int> memoryCardDirectoryFlushEvent;

        public Sio2(HWController HW)
        {
            hw = HW;
            instance = this;
            memoryCardDirectoryFlushEvent = MemoryCardDirectoryFlushEvent;

            for (int p = 0; p < 2; p++)
            {
                for (int slot = 0; slot < 4; slot++)
                {
                    bool defaultPadInserted = p == 0 && slot == 0;

                    // Memory cards default to NOT inserted. A card becomes
                    // inserted only when a backing is set via SetMCDir /
                    // SetMCImage / NewMCImage (see Program.cs).
                    bool defaultMemcardInserted = false;

                    controllers[p, slot] = new SIO2.Controller((p * 4) + slot, defaultPadInserted);
                    memoryCards[p, slot] = new SIO2.MemoryCard((p * 4) + slot, defaultMemcardInserted);
                }
            }

            Reset();
        }

        internal void ScheduleMemoryCardDirectoryFlush(int cardIndex)
        {
            if ((uint)cardIndex >= 8u) return;
            memoryCardLastWriteTick[cardIndex] = hw.events.Tick;
            if (memoryCardFlushScheduled[cardIndex]) return;
            memoryCardFlushScheduled[cardIndex] = true;
            hw.events.Schedule(MemoryCardDirectoryFlushDelayTicks, memoryCardDirectoryFlushEvent, cardIndex);
        }

        private void MemoryCardDirectoryFlushEvent(int cardIndex)
        {
            if ((uint)cardIndex >= 8u) return;
            ulong elapsed = hw.events.Tick - memoryCardLastWriteTick[cardIndex];
            if (elapsed < MemoryCardDirectoryFlushDelayTicks) { hw.events.Schedule((uint)(MemoryCardDirectoryFlushDelayTicks - elapsed), memoryCardDirectoryFlushEvent, cardIndex); return; }
            memoryCardFlushScheduled[cardIndex] = false;
            memoryCards[cardIndex >> 2, cardIndex & 3].FlushDirectoryChanges();
        }

        public void Reset()
        {
            fifoIn.Clear();
            fifoOut.Clear();
            commandScratch.Clear();
            Array.Clear(dma11InputScratch);
            SIO2.KeyboardPad.ClearPressed();

            // Directory-backed cards may have pending host writes when a game
            // stops. Persist those before discarding their delayed flush events.
            for (int p = 0; p < 2; p++)
                for (int slot = 0; slot < 4; slot++)
                    memoryCards[p, slot].FlushDirectoryChanges();

            queuePosition = 0;
            queueRead = false;
            queueComplete = false;
            commandLength = 0;
            dmaBlockSize = 0;
            port = 0;
            dma12Pending = false;
            dma12Madr = 0;
            dma12Bcr = 0;
            dma12Chcr = 0;
            dma12CompletionDelay = 0;
            dma11Streaming = false;
            dma11StreamingBlockBytes = 0;

            for (int i = 0; i < 8; i++) { memoryCardLastWriteTick[i] = hw.events.Tick; memoryCardFlushScheduled[i] = false; }

            for (int p = 0; p < 2; p++)
            {
                for (int slot = 0; slot < 4; slot++)
                {
                    controllers[p, slot].Reset();
                    memoryCards[p, slot].Reset();
                }
            }

            multitap.Reset();

            Reg(CTRL) = 0x000003BC;
            Reg(CMD_STAT) = CMD_STAT_DISCONNECTED;
            Reg(PORT_STAT) = 0x0000000F;
            Reg(FIFO_STAT) = 0x00000000;
            Reg(FIFO_TX_POS) = 0x00000000;
            Reg(FIFO_RX_POS) = 0x00000000;
            Reg(ISTAT) = 0x00000000;

            for (int i = 0; i < 4; i++)
            {
                portCtrl0[i] = 0;
                portCtrl1[i] = 0;
                Reg(0x40u + ((uint)i << 2)) = 0;
                Reg(0x50u + ((uint)i << 2)) = 0;
            }

            dataIn = 0;
            dataOut = 0;
            Reg(0x60u) = 0;
            Reg(0x64u) = 0;
        }
        private void SoftReset()
        {
            queueRead = false;
            queuePosition = 0;
            commandLength = 0;
            dmaBlockSize = 0;
            queueComplete = false;
            fifoIn.Clear();
            Reg(CMD_STAT) = 0;
        }
        public void Tick() => Advance(1);

        public void Advance(uint cycles)
        {
            // Directory export pumping is a compatibility no-op in MemoryCard.
            // Keep the method for callers/API stability without eight empty calls per IOP slice.
        }

    }
}
