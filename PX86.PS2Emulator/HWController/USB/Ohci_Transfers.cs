using PX86;
using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    internal static unsafe partial class Ohci
    {
        private static readonly Action<ulong> frameEvent = OnFrameEvent;
        private static ulong eventGeneration, frameCycles;
        private static uint frameNumber;
        private static uint lastIopCount;
        private static int doneDelay = 7, portResetFrames;
        private static bool frameScheduled;
        private static readonly byte[] packetBuffer = new byte[1024];

        public static void Initialize()
        {
            Reset();
        }

        private unsafe static void StartFrames()
        {
            if (frameScheduled || HWController.instance == null) return;
            lastIopCount = HWController.instance.iop.CPr[9];
            frameCycles = 0;
            frameScheduled = true;
            HWController.instance.ScheduleEvent(1, frameEvent, ++eventGeneration);
        }

        private static void StopFrames()
        {
            eventGeneration++;
            frameScheduled = false;
            frameCycles = 0;
        }

        private unsafe static void OnFrameEvent(ulong generation)
        {
            if (generation != eventGeneration || !frameScheduled) return;
            uint count = HWController.instance.iop.CPr[9];
            // IOP 36.864 MHz / USB full-speed 12 MHz = 384 / 125.
            // COUNT is the existing retired-cycle source; no wall-clock worker or
            // special SystemAdvance path is needed, and uint subtraction handles wrap.
            frameCycles += unchecked(count - lastIopCount) * 125ul;
            lastIopCount = count;
            // Work stays bounded per scheduler dispatch; retained credit is processed
            // by subsequent events instead of monopolizing an emulation advance.
            ulong framePeriod = ((regs[HcFmInterval >> 2] & 0x3FFF) + 1ul) * 384;
            for (int i = 0; i < 8 && frameCycles >= framePeriod; i++)
            {
                frameCycles -= framePeriod;
                RunFrame();
            }
            if (frameScheduled) HWController.instance.ScheduleEvent(1, frameEvent, generation);
        }

        private unsafe static uint FrameRemaining()
        {
            uint interval = regs[HcFmInterval >> 2] & 0x3FFF;
            ulong elapsed = frameCycles;
            if (frameScheduled && HWController.instance?.iop != null)
                elapsed += unchecked(HWController.instance.iop.CPr[9] - lastIopCount) * 125ul;
            uint remaining = (uint)(interval - Math.Min(interval, elapsed / 384));
            return remaining | (regs[HcFmInterval >> 2] & 0x80000000);
        }

        internal static void RunFrame()
        {
            if ((regs[HcControl >> 2] & 0xC0) != 0x80) return;
            if (portResetFrames != 0 && --portResetFrames == 0)
            {
                uint port = regs[HcRhPortStatus1 >> 2];
                if ((port & (PortPower | PortConnected | 0x10)) == (PortPower | PortConnected | 0x10))
                {
                    regs[HcRhPortStatus1 >> 2] = (port & ~0x14u) | PortEnabled | 0x100000;
                    Usb.Keyboard.ResetBus();
                    MirrorToIopHw(HcRhPortStatus1);
                    RaiseInterrupt(0x40);
                }
            }
            frameNumber++;
            regs[HcFmNumber >> 2] = frameNumber & 0xFFFF;
            if ((frameNumber & 0x7FFF) == 0) RaiseInterrupt(0x20);
            MirrorToIopHw(HcFmNumber);
            uint hcca = regs[HcHcca >> 2];
            if (hcca == 0) { RaiseInterrupt(4); return; }
            if (!ValidMemory(hcca, 256)) { ControllerError(); return; }
            WriteWord(hcca + 128, frameNumber & 0xFFFF); // frame number plus zero pad
            int budget = 256;
            uint control = regs[HcControl >> 2];
            if ((control & 4) != 0)
                ServiceList(ReadWord(hcca + (frameNumber & 31) * 4), HcPeriodCurrentEd, true, ref budget);
            if ((control & 0x10) != 0 && (regs[HcCommandStatus >> 2] & CommandControlListFilled) != 0)
                if (!ServiceList(regs[HcControlHeadEd >> 2], HcControlCurrentEd, false, ref budget))
                    regs[HcCommandStatus >> 2] &= ~CommandControlListFilled;
            if ((control & 0x20) != 0 && (regs[HcCommandStatus >> 2] & CommandBulkListFilled) != 0)
                if (!ServiceList(regs[HcBulkHeadEd >> 2], HcBulkCurrentEd, false, ref budget))
                    regs[HcCommandStatus >> 2] &= ~CommandBulkListFilled;
            MirrorToIopHw(HcCommandStatus);
            if (doneDelay == 0 && regs[HcDoneHead >> 2] != 0 && (regs[HcInterruptStatus >> 2] & 2) == 0)
            {
                uint done = regs[HcDoneHead >> 2];
                if ((regs[HcInterruptStatus >> 2] & regs[HcInterruptEnable >> 2] & ~2u) != 0) done |= 1;
                WriteWord(hcca + 132, done);
                regs[HcDoneHead >> 2] = 0;
                doneDelay = 7;
                RaiseInterrupt(2);
            }
            if (doneDelay > 0 && doneDelay < 7) doneDelay--;
            MirrorToIopHw(HcDoneHead);
            RaiseInterrupt(4);
        }

        private static bool ServiceList(uint address, uint currentRegister, bool periodic, ref int budget)
        {
            bool active = false;
            int endpoints = 0;
            while ((address &= 0xFFFFFFF0) != 0 && budget > 0 && endpoints++ < 256)
            {
                if (!ValidMemory(address, 16)) { ControllerError(); break; }
                regs[currentRegister >> 2] = address;
                uint flags = ReadWord(address), tail = ReadWord(address + 4) & 0xFFFFFFF0;
                uint head = ReadWord(address + 8), next = ReadWord(address + 12);
                if ((flags & 0xC000) == 0 && (head & 1) == 0)
                {
                    while ((head & 0xFFFFFFF0) != tail && budget-- > 0)
                    {
                        active = true;
                        if (!ServiceTd(address, flags, head)) break;
                        head = ReadWord(address + 8);
                        if (periodic || (head & 1) != 0) break;
                    }
                }
                if (next == address) break;
                address = next;
            }
            regs[currentRegister >> 2] = 0;
            MirrorToIopHw(currentRegister);
            return active;
        }

        private static bool ServiceTd(uint ed, uint edFlags, uint head)
        {
            uint td = head & 0xFFFFFFF0;
            if (!ValidMemory(td, 16)) { ControllerError(); return false; }
            uint flags = ReadWord(td), cbp = ReadWord(td + 4), next = ReadWord(td + 8), end = ReadWord(td + 12);
            int direction = (int)((edFlags >> 11) & 3);
            if (direction == 0) direction = (int)((flags >> 19) & 3);
            int length = 0;
            if (cbp != 0)
            {
                if ((cbp & ~4095u) == (end & ~4095u))
                {
                    if (end < cbp) { ControllerError(); return false; }
                    length = (int)(end - cbp + 1);
                }
                else length = (int)(4096 - (cbp & 4095) + (end & 4095) + 1);
            }
            int maxPacket = (int)((edFlags >> 16) & 0x7FF);
            if (maxPacket == 0 || maxPacket > packetBuffer.Length || direction > 2) { ControllerError(); return false; }
            int requested = Math.Min(length, maxPacket);
            Span<byte> packet = packetBuffer.AsSpan(0, requested);
            if (!TransferMemory(cbp, end, packet, false, direction != 2)) { ControllerError(); return false; }
            bool connected = Usb.KeyboardInserted && (regs[HcRhPortStatus1 >> 2] & 0x117) == 0x103 &&
                (edFlags & 127) == Usb.Keyboard.Address;
            int result = connected ? Usb.Keyboard.Transfer((int)((edFlags >> 7) & 15), direction, packet, frameNumber) : -3;
            if (result == UsbKeyboard.Nak) return false;
            int cc = 0;
            if (result == UsbKeyboard.Stall) cc = 4;
            else if (result < 0)
            {
                uint errors = ((flags >> 26) & 3) + 1;
                if (errors < 3) { WriteWord(td, (flags & ~0x0C000000u) | (errors << 26)); return false; }
                cc = 5;
            }
            else
            {
                if (result > requested) cc = 8;
                else
                {
                    if (direction == 2 && !TransferMemory(cbp, end, packet[..result], true, true)) { ControllerError(); return false; }
                    int toggle = (flags & 0x02000000) == 0 ? (int)((head >> 1) & 1) : (int)((flags >> 24) & 1);
                    head = (head & ~2u) | (uint)((toggle ^ 1) << 1);
                    flags = (flags & ~0x0F000000u) | 0x02000000u | (uint)((toggle ^ 1) << 24);
                    cbp = result == length ? 0 : AdvanceBuffer(cbp, end, result);
                    WriteWord(td + 4, cbp);
                    if (result == requested && result < length)
                    {
                        WriteWord(td, flags);
                        WriteWord(ed + 8, head);
                        return true;
                    }
                    if (result < length && (flags & 0x40000) == 0) cc = 9;
                }
            }
            WriteWord(td, (flags & 0x03FFFFFFu) | ((uint)cc << 28));
            WriteWord(ed + 8, (next & 0xFFFFFFF0) | (head & 2) | (cc != 0 ? 1u : 0u));
            WriteWord(td + 8, regs[HcDoneHead >> 2]);
            regs[HcDoneHead >> 2] = td;
            doneDelay = Math.Min(doneDelay, (int)((flags >> 21) & 7));
            return cc == 0;
        }

        private static uint AdvanceBuffer(uint cbp, uint end, int count) =>
            (cbp & 4095) + count >= 4096 ? (end & ~4095u) + ((cbp + (uint)count) & 4095) : cbp + (uint)count;

        private static bool TransferMemory(uint cbp, uint end, Span<byte> packet, bool write, bool copy)
        {
            if (packet.Length == 0) return true;
            int first = Math.Min(packet.Length, 4096 - (int)(cbp & 4095));
            uint second = end & ~4095u;
            if (!ValidMemory(cbp, first) || (first < packet.Length && !ValidMemory(second, packet.Length - first))) return false;
            if (!copy) return true;
            Span<byte> ram = RAM.Bytes(RAM.IOP, RAM.SIZE_IOP);
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + cbp, (uint)first, write);
            if (first < packet.Length) global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + second, (uint)(packet.Length - first), write);
            if (write)
            {
                packet[..first].CopyTo(ram.Slice((int)cbp, first));
                Invalidate(cbp, first);
                if (first < packet.Length)
                {
                    packet[first..].CopyTo(ram.Slice((int)second, packet.Length - first));
                    Invalidate(second, packet.Length - first);
                }
            }
            else
            {
                ram.Slice((int)cbp, first).CopyTo(packet);
                if (first < packet.Length) ram.Slice((int)second, packet.Length - first).CopyTo(packet[first..]);
            }
            return true;
        }

        private static bool ValidMemory(uint address, int bytes) => (ulong)address + (uint)bytes <= 0x200000;
        private static uint ReadWord(uint address) => global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.IOP[address >> 2]);
        private static void WriteWord(uint address, uint value)
        {
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + (address & ~3u), 4, true);
            RAM.IOP[address >> 2] = value;
            Invalidate(address, 4);
        }
        private static void Invalidate(uint address, int bytes) => HWController.instance?.iop?.InvalidateICacheWriteRange(
            (int)(address >> 2), (int)(((address & 3) + bytes + 3) >> 2), RAM.IOP);
        private static void ControllerError()
        {
            regs[HcControl >> 2] = (regs[HcControl >> 2] & ~0xC0u) | 0xC0;
            StopFrames();
            RaiseInterrupt(0x10);
        }
    }
}
