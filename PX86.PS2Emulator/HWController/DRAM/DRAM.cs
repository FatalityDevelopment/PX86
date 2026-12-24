using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal class Dram
    {
        private const int REG_CTRL0 = 0xF100 >> 2;
        private const int REG_CTRL1 = 0xF120 >> 2;
        private const int REG_STAT = 0xF130 >> 2;
        private const int REG_TIM0 = 0xF140 >> 2;
        private const int REG_TIM1 = 0xF150 >> 2;

        private const int REG_CMD_FIFO = 0xF180 >> 2;

        private const int REG_F410 = 0xF410 >> 2;

        private const int REG_MCH_RICM = 0xF430 >> 2;
        private const int REG_MCH_DRD = 0xF440 >> 2;

        private const int REG_DMAC_ENABLER = 0xF520 >> 2;
        private const int REG_DMAC_ENABLEW = 0xF590 >> 2;

        private const uint STAT_READY = 0x0001;
        private const uint STAT_FIFO_BUSY = 0x8000;

        private readonly uint[] DMAC_VALS =
        {
                0x00001201, 0x00002000, 0x00002101,
                0x00002002, 0x00002102, 0x00002104,
                0x0000210C, 0x0000210F, 0x00002110
        };

        public int selectedIdIndex = 0;

        private bool configured;
        private bool ready;
        private bool idLatched;

        private int fifoBusyTicks;

        // Internal MCH state
        private uint MCH_RICM = 0;
        private uint MCH_DRD = 0;
        private int rdram_sdevid;

        public string consoleOutput = "";
        private readonly System.Text.StringBuilder iopLine = new();
        private bool iopLineReturned;

        private HWController hw;
        public static Dram instance;
        public Dram(HWController HW)
        {
            instance = this;
            hw = HW;
            Reset();
        }

        public static int RDRAM_SDevID = 0;
        public static int RDRAM_Devices = 2; // Hardcoded 2 devices (16 MB each) for 32MB Total
        public static byte oldSuspend = 0; 

        internal void WriteState(System.IO.BinaryWriter writer)
        {
            writer.Write(selectedIdIndex); writer.Write(configured); writer.Write(ready); writer.Write(idLatched);
            writer.Write(fifoBusyTicks); writer.Write(MCH_RICM); writer.Write(MCH_DRD); writer.Write(rdram_sdevid);
            writer.Write(RDRAM_SDevID); writer.Write(RDRAM_Devices); writer.Write(oldSuspend);
        }

        internal void ReadState(System.IO.BinaryReader reader)
        {
            selectedIdIndex = reader.ReadInt32(); configured = reader.ReadBoolean(); ready = reader.ReadBoolean(); idLatched = reader.ReadBoolean();
            fifoBusyTicks = reader.ReadInt32(); MCH_RICM = reader.ReadUInt32(); MCH_DRD = reader.ReadUInt32(); rdram_sdevid = reader.ReadInt32();
            RDRAM_SDevID = reader.ReadInt32(); RDRAM_Devices = reader.ReadInt32(); oldSuspend = reader.ReadByte();
        }

        public void Reset()
        {
            selectedIdIndex = 0;
            configured = false;
            ready = false;
            idLatched = false;
            fifoBusyTicks = 0;
            MCH_RICM = 0;
            MCH_DRD = 0;
            rdram_sdevid = 0;
            consoleOutput = "";
            iopLine.Clear();
            iopLineReturned = false;

            RAM.HW_REGS[0xF260 >> 2] = 0x1D000060;
            RAM.HW_REGS[0xF520 >> 2] = 0x1201;  // DMAC_ENABLER
            RAM.HW_REGS[0xF590 >> 2] = 0x1201;  // DMAC_ENABLEW

            RDRAM_SDevID = 0;
            RDRAM_Devices = 2;
            oldSuspend = 0;
        }

        public static void WriteConsoleFifoF180(byte u8)
        {
            if (u8 != 0)
            {
                char c = (char)u8;

                if ((u8 == 0x0a) || (u8 == 0x00))
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Blue, instance.consoleOutput);

                    instance.consoleOutput = "";
                }
                else
                {
                    instance.consoleOutput += ($"{c}");
                }
            }
        }

        // The IOP's STDOUT port, 0x1F80380C: one character per write, printed a line at a time.
        // CR, LF and CR LF each end one line.
        public static void WriteIopStdout(byte u8)
        {
            Dram dram = instance;
            bool afterReturn = dram.iopLineReturned;
            dram.iopLineReturned = u8 == '\r';

            if (u8 == 0 || (u8 == '\n' && afterReturn))
                return;

            bool lineEnd = u8 == '\r' || u8 == '\n';
            if (!lineEnd)
                dram.iopLine.Append((char)u8);

            if (lineEnd || dram.iopLine.Length == 1024)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, dram.iopLine.ToString());
                dram.iopLine.Clear();
            }
        }

        private void HandleConsoleFifo()
        {
            uint cmd = RAM.HW_REGS[REG_CMD_FIFO];

            if (cmd != 0)
            {
                byte u8 = (byte)(cmd & 0xff);
                char c = (char)u8;

                if (u8 == 0x0a)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Blue, consoleOutput);

                    consoleOutput = "";
                }
                else
                {
                    consoleOutput += ($"{c}");
                }

                RAM.HW_REGS[REG_STAT] |= STAT_FIFO_BUSY;
                RAM.HW_REGS[REG_CMD_FIFO] = 0;
                fifoBusyTicks = 3;

            }

            if (fifoBusyTicks > 0)
            {
                fifoBusyTicks--;
                if (fifoBusyTicks == 0)
                    RAM.HW_REGS[REG_STAT] &= ~STAT_FIFO_BUSY;
            }
        }

    }
}
