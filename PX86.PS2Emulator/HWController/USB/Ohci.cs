using PX86;
using System;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    internal static partial class Ohci
    {
        private const uint Base = 0x0600;
        private const uint End = 0x068F;

        private const uint HcRevision = 0x00;
        private const uint HcControl = 0x04;
        private const uint HcCommandStatus = 0x08;
        private const uint HcInterruptStatus = 0x0C;
        private const uint HcInterruptEnable = 0x10;
        private const uint HcInterruptDisable = 0x14;
        private const uint HcHcca = 0x18;
        private const uint HcPeriodCurrentEd = 0x1C;
        private const uint HcControlHeadEd = 0x20;
        private const uint HcControlCurrentEd = 0x24;
        private const uint HcBulkHeadEd = 0x28;
        private const uint HcBulkCurrentEd = 0x2C;
        private const uint HcDoneHead = 0x30;
        private const uint HcFmInterval = 0x34;
        private const uint HcFmRemaining = 0x38;
        private const uint HcFmNumber = 0x3C;
        private const uint HcPeriodicStart = 0x40;
        private const uint HcLsThreshold = 0x44;
        private const uint HcRhDescriptorA = 0x48;
        private const uint HcRhDescriptorB = 0x4C;
        private const uint HcRhStatus = 0x50;
        private const uint HcRhPortStatus1 = 0x54;
        private const uint HcRhPortStatus2 = 0x58;
        private const uint Ps2UsbControl = 0x80;

        private const uint InterruptMasterEnable = 0x80000000;
        private const uint CommandHostControllerReset = 0x00000001;
        private const uint CommandControlListFilled = 0x00000002;
        private const uint CommandBulkListFilled = 0x00000004;

        private const uint PortPower = 0x00000100;
        private const uint PortConnected = 0x00000001;
        private const uint PortEnabled = 0x00000002;
        private const uint PortChangeMask = 0x001F0000;

        private static readonly uint[] regs = new uint[0x90 / 4];

        static Ohci()
        {
            Reset();
        }

        public static bool Contains(uint pAddr) => pAddr >= Base && pAddr <= End;

        public static uint Read32(uint pAddr)
        {
            uint offset = pAddr - Base;

            return offset switch
            {
                HcRevision => 0x00000010u,
                HcCommandStatus => regs[offset >> 2],
                HcInterruptDisable => regs[HcInterruptEnable >> 2],
                HcFmRemaining => FrameRemaining(),
                HcRhDescriptorA => regs[offset >> 2],
                HcRhDescriptorB => regs[offset >> 2],
                HcRhStatus => regs[HcRhStatus >> 2],
                HcRhPortStatus1 => GetPortStatus(0),
                HcRhPortStatus2 => GetPortStatus(1),
                Ps2UsbControl => regs[offset >> 2],
                _ => regs[offset >> 2]
            };
        }

        public static ushort Read16(uint pAddr)
        {
            uint aligned = pAddr & ~3u;
            int shift = (int)((pAddr & 2u) * 8u);
            return (ushort)(Read32(aligned) >> shift);
        }

        public static byte Read8(uint pAddr)
        {
            uint aligned = pAddr & ~3u;
            int shift = (int)((pAddr & 3u) * 8u);
            return (byte)(Read32(aligned) >> shift);
        }

        public static void Write32(uint pAddr, uint value)
        {
            uint offset = pAddr - Base;

            switch (offset)
            {
                case HcRevision:
                    break;

                case HcControl:
                    uint previousState = regs[offset >> 2] & 0xC0;
                    regs[offset >> 2] = value;
                    if ((value & 0xC0) != previousState)
                    {
                        if ((value & 0xC0) == 0x80) StartFrames();
                        else if ((value & 0xC0) == 0) ResetRootHub();
                        else if ((value & 0xC0) == 0xC0)
                        {
                            StopFrames();
                            regs[HcInterruptStatus >> 2] &= ~4u;
                            MirrorToIopHw(HcInterruptStatus);
                            UpdateInterruptLine();
                        }
                    }
                    break;

                case HcCommandStatus:
                    if ((value & CommandHostControllerReset) != 0)
                        ResetControllerState();
                    else
                        regs[offset >> 2] |= value & (CommandControlListFilled | CommandBulkListFilled);
                    break;

                case HcInterruptStatus:
                    regs[offset >> 2] &= ~value;
                    UpdateInterruptLine();
                    break;

                case HcInterruptEnable:
                    regs[offset >> 2] |= value;
                    UpdateInterruptLine();
                    break;

                case HcInterruptDisable:
                    regs[HcInterruptEnable >> 2] &= ~value;
                    UpdateInterruptLine();
                    break;

                case HcHcca:
                    regs[offset >> 2] = value & 0xFFFFFF00u;
                    break;
                case HcPeriodCurrentEd:
                case HcControlHeadEd:
                case HcControlCurrentEd:
                case HcBulkHeadEd:
                case HcBulkCurrentEd:
                    regs[offset >> 2] = value & 0x0FFFFFF0u;
                    break;

                case HcDoneHead:
                    break;

                case HcFmInterval:
                    if (((regs[offset >> 2] ^ value) & 0x3FFF) != 0)
                    {
                        regs[offset >> 2] = value;
                        RestartFrameEvent();
                    }
                    regs[offset >> 2] = value;
                    break;

                case HcFmRemaining:
                    break;

                case HcFmNumber:
                    break;

                case HcPeriodicStart:
                case HcLsThreshold:
                    regs[offset >> 2] = value;
                    break;

                case HcRhDescriptorA:
                    regs[offset >> 2] = (value & 0xFF001F00u) | 2u;
                    break;
                case HcRhDescriptorB:
                    regs[offset >> 2] = value & 0x00060006u;
                    break;

                case HcRhStatus:
                    if ((value & 1) != 0)
                    {
                        WritePortStatus(HcRhPortStatus1, 0x200);
                        WritePortStatus(HcRhPortStatus2, 0x200);
                    }
                    if ((value & 0x10000) != 0)
                    {
                        WritePortStatus(HcRhPortStatus1, 0x100);
                        WritePortStatus(HcRhPortStatus2, 0x100);
                    }
                    regs[offset >> 2] &= ~(value & 0x00020000u);
                    break;

                case HcRhPortStatus1:
                case HcRhPortStatus2:
                    WritePortStatus(offset, value);
                    break;

                case Ps2UsbControl:
                    regs[offset >> 2] = value;
                    break;

                default:
                    regs[offset >> 2] = value;
                    break;
            }

            MirrorToIopHw(offset);
        }

        public static void Write16(uint pAddr, ushort value)
        {
            uint aligned = pAddr & ~3u;
            int shift = (int)((pAddr & 2u) * 8u);
            uint mask = 0xFFFFu << shift;
            uint merged = WriteOneRegister(aligned - Base) ? (uint)value << shift : (Read32(aligned) & ~mask) | ((uint)value << shift);
            Write32(aligned, merged);
        }

        public static void Write8(uint pAddr, byte value)
        {
            uint aligned = pAddr & ~3u;
            int shift = (int)((pAddr & 3u) * 8u);
            uint mask = 0xFFu << shift;
            uint merged = WriteOneRegister(aligned - Base) ? (uint)value << shift : (Read32(aligned) & ~mask) | ((uint)value << shift);
            Write32(aligned, merged);
        }

        internal static void Reset()
        {
            for (int i = 0; i < regs.Length; i++)
                regs[i] = 0;

            ResetControllerState();
            regs[HcControl >> 2] = 0;
            ResetRootHub();
            MirrorToIopHw(HcControl);
        }

        private static void ResetControllerState()
        {
            StopFrames();
            doneDelay = 7;
            frameNumber = 0;
            // HCR resets the host engine, not root-port/device state. The guest
            // subsequently selects USBReset to reset the bus and rediscover devices.
            regs[HcControl >> 2] = (regs[HcControl >> 2] & 0x100u) | 0xC0u;
            regs[HcCommandStatus >> 2] = 0;
            regs[HcInterruptStatus >> 2] = 0;
            regs[HcInterruptEnable >> 2] = InterruptMasterEnable;
            regs[HcHcca >> 2] = 0;
            regs[HcPeriodCurrentEd >> 2] = 0;
            regs[HcControlHeadEd >> 2] = 0;
            regs[HcControlCurrentEd >> 2] = 0;
            regs[HcBulkHeadEd >> 2] = 0;
            regs[HcBulkCurrentEd >> 2] = 0;
            regs[HcDoneHead >> 2] = 0;
            regs[HcFmInterval >> 2] = 0x00002EDFu;
            regs[HcFmRemaining >> 2] = 0x00002EDFu;
            regs[HcFmNumber >> 2] = 0;
            regs[HcPeriodicStart >> 2] = 0x00002A2Fu;
            regs[HcLsThreshold >> 2] = 0x00000628u;
            for (uint off = 0; off < 0x90; off += 4)
                MirrorToIopHw(off);

            UpdateInterruptLine();
        }

        private static void ResetRootHub()
        {
            StopFrames();
            Array.Clear(portResetFrames);
            regs[HcRhDescriptorA >> 2] = 0x00001202u;
            regs[HcRhDescriptorB >> 2] = 0;
            regs[HcRhStatus >> 2] = 0;
            regs[HcRhPortStatus1 >> 2] = BuildPortStatus(0);
            regs[HcRhPortStatus2 >> 2] = BuildPortStatus(1);
            for (int port = 0; port < 2; port++) Usb.Device(port)?.ResetBus();
            for (uint off = HcRhDescriptorA; off <= HcRhPortStatus2; off += 4)
                MirrorToIopHw(off);
            if (((regs[HcRhPortStatus1 >> 2] | regs[HcRhPortStatus2 >> 2]) & PortConnected) != 0)
                RaiseInterrupt(0x40);
        }

        public static void RefreshRootHub()
        {
            for (int port = 0; port < 2; port++)
            {
                uint off = HcRhPortStatus1 + (uint)port * 4;
                bool connected = Usb.Device(port) != null;
                uint old = regs[off >> 2];
                if (((old & PortConnected) != 0) == connected) continue;
                regs[off >> 2] = (old & ~(PortConnected | PortEnabled | 0x14u)) | 0x10000u | (connected ? PortConnected : 0) |
                    ((old & PortEnabled) != 0 ? 0x20000u : 0);
                portResetFrames[port] = 0;
                Usb.Device(port)?.ResetBus();
                RaiseInterrupt(0x40);
                MirrorToIopHw(off);
            }
        }

        private static uint BuildPortStatus(int port)
        {
            uint status = PortPower;

            if (Usb.Device(port) != null)
                status |= PortConnected | 0x10000u;

            return status;
        }

        private static uint GetPortStatus(int port)
        {
            uint offset = port == 0 ? HcRhPortStatus1 : HcRhPortStatus2;
            return regs[offset >> 2];
        }

        private static void WritePortStatus(uint offset, uint value)
        {
            uint current = regs[offset >> 2];

            if ((value & 0x00000100u) != 0)
                current |= PortPower;
            if ((value & 0x00000200u) != 0)
                current &= ~(PortPower | PortEnabled | 0x14u);

            if ((value & 1) != 0) current &= ~PortEnabled;
            if ((value & 2) != 0 && (current & (PortConnected | PortPower)) == (PortConnected | PortPower)) current |= PortEnabled;
            if ((value & 4) != 0 && (current & PortEnabled) != 0) current |= 4;
            if ((value & 8) != 0 && (current & 4) != 0) current = (current & ~4u) | 0x40000;
            if ((value & 0x10) != 0 && (current & (PortConnected | PortPower)) == (PortConnected | PortPower))
            {
                current = (current | 0x10) & ~PortEnabled;
                portResetFrames[(offset - HcRhPortStatus1) >> 2] = 10;
            }

            current &= ~(value & PortChangeMask);
            regs[offset >> 2] = current;
            if ((current & PortChangeMask) != 0) RaiseInterrupt(0x40);
        }

        private static bool WriteOneRegister(uint off) => off is HcCommandStatus or HcInterruptStatus or
            HcInterruptEnable or HcInterruptDisable or HcRhStatus or HcRhPortStatus1 or HcRhPortStatus2;

        private static void RaiseInterrupt(uint bits)
        {
            regs[HcInterruptStatus >> 2] |= bits;
            MirrorToIopHw(HcInterruptStatus);
            UpdateInterruptLine();
        }

        private static void MirrorToIopHw(uint offset)
        {
            RAM.IOP_HW_REGS[(Base + offset) >> 2] = Read32(Base + offset);
        }

        private static void UpdateInterruptLine()
        {
            uint enabled = regs[HcInterruptEnable >> 2];
            uint pending = regs[HcInterruptStatus >> 2];

            if ((enabled & InterruptMasterEnable) != 0 && (pending & enabled & ~InterruptMasterEnable) != 0)
                IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.USB);
        }
    }
}
