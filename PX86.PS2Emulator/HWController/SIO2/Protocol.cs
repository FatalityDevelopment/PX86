using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal partial class Sio2
    {
        private bool LoadNextCommand()
        {
            if (queuePosition >= 16)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, "[SIO2] Data after command queue exhausted");
                return false;
            }

            uint currentCmd = Reg((uint)(queuePosition * 4));

            int rawPort = (int)(currentCmd & 0x03);
            int pcx2Port = (int)(currentCmd & 0x01);
            int commandLen = (int)((currentCmd >> 8) & 0x3FF);
            int altLenBits = (int)((currentCmd >> 18) & 0xFF);

            port = pcx2Port;
            commandLength = commandLen;

            //ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, $"[SIO2 CMD] slot={queuePosition} cmd=0x{currentCmd:X8} rawPort={rawPort} port={port} len={commandLength} altLen={altLenBits} dmaBlock={dmaBlockSize}");

            queueRead = true;
            queueComplete = commandLength == 0;
            fifoIn.Clear();
            return !queueComplete;
        }

        private void ProcessDmaCommandBlockFromCtrl()
        {
            if (dmaBlockSize <= 0)
                return;

            queuePosition = 0;
            queueRead = false;
            queueComplete = false;

            while (fifoIn.Count != 0 && queuePosition < 16)
            {
                uint currentCmd = Reg((uint)(queuePosition * 4));
                if (currentCmd == 0)
                    break;

                int rawPort = (int)(currentCmd & 0x03);
                int pcx2Port = (int)(currentCmd & 0x01);
                int lenLow = (int)((currentCmd >> 8) & 0x3FF);
                int lenReal = (int)((currentCmd >> 18) & 0xFF);

                int len = lenLow != 0 ? lenLow : lenReal;
                if (len == 0)
                    break;

                port = pcx2Port;
                commandLength = len;

                Queue<byte> commandInput = commandScratch;
                commandInput.Clear();
                int take = Math.Min(len, fifoIn.Count);
                for (int i = 0; i < take; i++)
                    commandInput.Enqueue(fifoIn.Dequeue());

                ProcessOneCommand(commandInput, dmaBacked: true);

                queuePosition++;

                if (dmaBlockSize > 0 && fifoIn.Count != 0)
                {
                    int mod = fifoIn.Count % dmaBlockSize;
                    if (mod != 0)
                    {
                        int skip = Math.Min(mod, fifoIn.Count);
                        for (int i = 0; i < skip; i++)
                            fifoIn.Dequeue();
                    }
                }
            }

            fifoIn.Clear();
            queueRead = false;
            queueComplete = false;
            Reg(FIFO_RX_POS) = (uint)fifoOut.Count;
            Reg(FIFO_TX_POS) = 0;
        }

        private void ProcessOneCommand(Queue<byte> commandInput, bool dmaBacked)
        {
            if (commandInput.Count == 0)
                return;

            byte sioMode = commandInput.Dequeue();

            switch (sioMode)
            {
                case 0x01:
                    controllers[port & 1, multitap.GetPadSlot(port)].Process(this, port, commandLength, dmaBacked ? dmaBlockSize : 0, commandInput, fifoOut);
                    break;

                case 0x21:
                    multitap.Process(this, port, commandLength, dmaBacked ? dmaBlockSize : 0, commandInput, fifoOut);
                    break;

                case 0x61:
                    infrared.Process(this, port, commandLength, dmaBacked ? dmaBlockSize : 0, commandInput, fifoOut);
                    break;

                case 0x81:
                    memoryCards[port & 1, multitap.GetMemcardSlot(port)].Process(this, port, commandLength, dmaBacked ? dmaBlockSize : 0, commandInput, fifoOut);
                    break;

                default:
                    ConsoleOutput.PrintLine(ConsoleColor.Red, $"[SIO2] Unhandled mode=0x{sioMode:X2} port={port} len={commandLength} dmaBlock={(dmaBacked ? dmaBlockSize : 0)}");
                    MarkMissingDevice(port);
                    DrainInputAsMissing(input: commandInput, output: fifoOut, includeLeadByte: true);
                    break;
            }
            if (dmaBacked && dmaBlockSize > 0)
            {
                int diff = fifoOut.Count % dmaBlockSize;
                if (diff > 0)
                {
                    int padding = dmaBlockSize - diff;
                    for (int i = 0; i < padding; i++)
                        fifoOut.Enqueue(0x00);
                }
            }
            else
            {
            }
        }

        private void WriteByte(byte data)
        {
            if (!queueRead && !LoadNextCommand())
                return;

            if (queueComplete)
                return;

            fifoIn.Enqueue(data);

            bool directCommandReady = dmaBlockSize == 0 && fifoIn.Count == commandLength;
            bool dmaCommandReady = dmaBlockSize > 0 && fifoIn.Count == dmaBlockSize;

            if (!directCommandReady && !dmaCommandReady)
                return;

            queueRead = false;
            queuePosition++;

            Queue<byte> commandInput = commandScratch;
            commandInput.Clear();
            while (fifoIn.Count != 0)
                commandInput.Enqueue(fifoIn.Dequeue());
            fifoIn.Clear();
            ProcessOneCommand(commandInput, dmaBacked: dmaBlockSize > 0);
        }

        private void TrimLastOutputByte()
        {
            fifoOut.RemoveLast();
        }

        private uint ReadDataOut32()
        {
            byte b0 = ReadByte();
            byte b1 = ReadByte();
            byte b2 = ReadByte();
            byte b3 = ReadByte();

            return (uint)(b0 | (b1 << 8) | (b2 << 16) | (b3 << 24));
        }

        private byte ReadByte()
        {
            byte value = fifoOut.DequeueOr(0xFF);

            dataOut = value;
            Reg(0x64u) = value;
            Reg(FIFO_RX_POS) = (uint)fifoOut.Count;
            Reg(FIFO_STAT) = 0;

            return value;
        }

        internal void MarkPortAccessed()
        {
            if ((Reg(CMD_STAT) & CMD_STAT_ONE_PORT_OPEN) != 0)
            {
                Reg(CMD_STAT) &= ~CMD_STAT_ONE_PORT_OPEN;
                Reg(CMD_STAT) |= CMD_STAT_TWO_PORTS_OPEN;
            }
            else
            {
                Reg(CMD_STAT) |= CMD_STAT_ONE_PORT_OPEN;
            }
        }

        internal void MarkMissingDevice(int port)
        {
            MarkPortAccessed();
            Reg(CMD_STAT) |= CMD_STAT_NO_DEVICES_MISSING;
            Reg(CMD_STAT) |= port == 0 ? CMD_STAT_PORT_1_MISSING : CMD_STAT_PORT_2_MISSING;
            Reg(PORT_STAT) = 0x0000000F;
            Reg(FIFO_STAT) = 0x00000000;
        }

        internal void MarkMissingMultitap(int port)
        {
            _ = port;

            // A missing multitap is a missing adapter, not a missing pad on the
            // selected logical port.  MTAPMAN probes both ports through the
            // multitap command path and expects the adapter-absent status shape;
            // reporting "port 2 missing" for raw port 3 keeps it retrying a live
            // multitap path even though no multitap is attached.
            MarkPortAccessed();
            Reg(CMD_STAT) |= CMD_STAT_NO_DEVICES_MISSING | CMD_STAT_PORT_1_MISSING;
            Reg(PORT_STAT) = 0x0000000F;
            Reg(FIFO_STAT) = 0x00000000;
        }

        internal void MarkMemoryCardDisconnected()
        {
            Reg(CMD_STAT) = CMD_STAT_DISCONNECTED;
            Reg(PORT_STAT) = 0x0000000F;
            Reg(FIFO_STAT) = 0x00000000;
        }

        internal void MarkMemoryCardConnected()
        {
            Reg(CMD_STAT) = CMD_STAT_CONNECTED;
            Reg(PORT_STAT) = 0x00000000;
            Reg(FIFO_STAT) = 0x00000000;
        }

        internal void MarkConnectedDevice()
        {
            MarkMemoryCardConnected();
        }

        internal static void DrainInput(Queue<byte> input)
        {
            input.Clear();
        }

        internal static void DrainInputAsMissing(Queue<byte> input, SIO2.Sio2ByteFifo output, bool includeLeadByte = false)
        {
            if (includeLeadByte)
                output.Enqueue(0xFF);

            while (input.Count != 0)
            {
                input.Dequeue();
                output.Enqueue(0xFF);
            }
        }

        internal static void DrainInputAsZero(Queue<byte> input, SIO2.Sio2ByteFifo output, bool includeLeadByte = false)
        {
            if (includeLeadByte)
                output.Enqueue(0x00);

            while (input.Count != 0)
            {
                input.Dequeue();
                output.Enqueue(0x00);
            }
        }

    }
}
