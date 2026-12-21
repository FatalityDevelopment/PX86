namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class LPC
    {
        internal ushort pmStatus, pmEnable, pmControl;
        internal ushort gpeStatus, gpeEnable;
        private ushort reg26;
        private byte reg49;
        private ushort globalSticky, globalEnable, globalControl;
        private byte smiCommand;
        private readonly PIC pic;
        private bool IRQ => (pmControl & 1) != 0 && ((pmStatus & pmEnable) != 0 || (gpeStatus & gpeEnable) != 0);

        public LPC(PIC controller) { pic = controller; }
        internal void SetEvent(ushort bits)
        {
            gpeStatus |= bits;
            pic.SetInterrupt(PIC.IRQ.LPC, IRQ);
        }
        internal string ReadDebugState() => $"LPC PM timer={timer:X8} status={pmStatus:X4} enable={pmEnable:X4} control={pmControl:X4} GPE={gpeStatus:X4}/{gpeEnable:X4} global={GlobalStatus:X4}/{globalEnable:X4}/{globalControl:X4}";

        // PM28 is a summary of enabled sources plus independently latched events.
        // The bit layout here follows the related AMD-766 PM register map;
        // the MCPX-specific undocumented source mappings remain unverified.
        private uint GlobalStatus => (uint)globalSticky |
            ((pmStatus & pmEnable & 0x0721) != 0 ? 0x0004u : 0u) |
            (uint)(gpeStatus & 0x4720) |
            (pic.InterruptAsserted(PIC.IRQ.SMBus) ? 0x0800u : 0u);
        internal bool SMI => (globalControl & 1) != 0 && (GlobalStatus & globalEnable) != 0;
        // MCPX GPIO window C0-D9. Configuration latches only; external
        // GPIO signal levels and peripheral pin effects are not yet modeled.
        private readonly byte[] gpio = new byte[0x1A];
        // GPIO0 bit 5 is the TV encoder's FIELD output: it changes level at
        // every vertical blank (one field per blank in interlaced modes).
        // D3D's VBlank handler samples it to track the even/odd field.
        internal Func<ulong>? FieldCount;
        private uint GpioByte(uint index) => index == 0
            ? (gpio[0] & ~0x20u) | (((uint)(FieldCount?.Invoke() ?? 0) & 1) << 5)
            : gpio[index];
        private ulong remainder;
        private uint timer;
        public void Reset()
        {
            pmStatus = pmEnable = pmControl = 0;
            gpeStatus = gpeEnable = 0;
            reg26 = reg49 = smiCommand = 0;
            globalSticky = globalEnable = globalControl = 0;
            Array.Clear(gpio);
            remainder = 0; timer = 0;
            pic.SetInterrupt(PIC.IRQ.LPC, false);
        }
        public void Advance(int cycles)
        {
            // ACPI PM timer: 3,579,545 Hz relative to 733 1/3 MHz CPU.
            ulong scaled = remainder + (ulong)(uint)cycles * 10738635;
            uint ticks = (uint)(scaled / 2200000000UL);
            remainder = scaled % 2200000000UL;
            uint next = timer + ticks;
            if (((next ^ timer) & 0x800000) != 0) { pmStatus |= 1; pic.SetInterrupt(PIC.IRQ.LPC, IRQ); }
            timer = next & 0xFFFFFF;
        }
        public int Read(uint offset, int width, out uint value)
        {
            value = 0;
            switch (offset)
            {
                case 0 when width == 32: value = (uint)pmStatus | ((uint)pmEnable << 16); return 0;
                case 0 when width == 16: value = pmStatus; return 0;
                case 0 when width == 8: value = (byte)pmStatus; return 0;
                case 1 when width == 8: value = (uint)pmStatus >> 8; return 0;
                case 2 when width == 16: value = pmEnable; return 0;
                case 2 when width == 8: value = (byte)pmEnable; return 0;
                case 3 when width == 8: value = (uint)pmEnable >> 8; return 0;
                case 4 when width == 16: value = pmControl; return 0;
                case 4 when width == 8: value = (byte)pmControl; return 0;
                case 5 when width == 8: value = (uint)pmControl >> 8; return 0;
                case 8 when width == 32: value = timer; return 0;
                case 8 or 10 when width == 16: value = (timer >> ((int)(offset - 8) * 8)) & 0xFFFF; return 0;
                case >= 8 and <= 11 when width == 8: value = (timer >> ((int)(offset - 8) * 8)) & 0xFF; return 0;
                case 0x28 when width == 32: value = GlobalStatus | ((uint)globalEnable << 16); return 0;
                case 0x28 when width == 16: value = GlobalStatus; return 0;
                case 0x28 when width == 8: value = GlobalStatus & 0xFF; return 0;
                case 0x29 when width == 8: value = GlobalStatus >> 8; return 0;
                case 0x2A when width == 16: value = globalEnable; return 0;
                case 0x2A when width == 8: value = (byte)globalEnable; return 0;
                case 0x2B when width == 8: value = (uint)globalEnable >> 8; return 0;
                case 0x2C when width == 16: value = globalControl; return 0;
                case 0x2C when width == 8: value = (byte)globalControl; return 0;
                case 0x2D when width == 8: value = (uint)globalControl >> 8; return 0;
                case 0x1E or 0x2F when width == 8: value = smiCommand; return 0;
                case 0x26 when width == 16: value = reg26; return 0;
                case 0x26 when width == 8: value = (byte)reg26; return 0;
                case 0x27 when width == 8: value = (uint)reg26 >> 8; return 0;
                case 0x49 when width == 8: value = reg49; return 0;
                case 0x20 when width == 32: value = (uint)gpeStatus | ((uint)gpeEnable << 16); return 0;
                case 0x20 when width == 16: value = gpeStatus; return 0;
                case 0x22 when width == 16: value = gpeEnable; return 0;
                case 0x20 when width == 8: value = (byte)gpeStatus; return 0;
                case 0x21 when width == 8: value = (uint)gpeStatus >> 8; return 0;
                case 0x22 when width == 8: value = (byte)gpeEnable; return 0;
                case 0x23 when width == 8: value = (uint)gpeEnable >> 8; return 0;
                case >= 0xC0 and <= 0xD9 when width == 8:
                    value = GpioByte(offset - 0xC0); return 0;
                case >= 0xC0 and <= 0xD8 when width == 16:
                    value = GpioByte(offset - 0xC0) | (GpioByte(offset - 0xBF) << 8); return 0;
                case >= 0xC0 and <= 0xD6 when width == 32:
                    value = GpioByte(offset - 0xC0) | (GpioByte(offset - 0xBF) << 8) |
                            (GpioByte(offset - 0xBE) << 16) | (GpioByte(offset - 0xBD) << 24); return 0;
                default: return -2;
            }
        }
        public int Write(uint offset, int width, uint value)
        {
            switch (offset)
            {
                case 0 when width == 32:
                    if ((value & 0x20) != 0) globalControl &= 0xFFFD;
                    pmStatus &= (ushort)~value; pmEnable = (ushort)(value >> 16); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0 when width == 16:
                case 0 when width == 8:
                    if ((value & 0x20) != 0) globalControl &= 0xFFFD;
                    pmStatus &= (ushort)~(width == 8 ? (byte)value : (ushort)value); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 1 when width == 8: pmStatus &= (ushort)~((byte)value << 8); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 2 when width == 16: pmEnable = (ushort)value; pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 2 when width == 8: pmEnable = (ushort)((pmEnable & 0xFF00) | (byte)value); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 3 when width == 8: pmEnable = (ushort)((pmEnable & 0x00FF) | ((byte)value << 8)); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 4 when width == 16 && (value & 0x2000) == 0:
                    if ((value & 4) != 0) globalSticky |= 0x40;
                    pmControl = (ushort)((value & 0xFFFFu) | (pmControl & 4u)); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 4 when width == 8:
                    if ((value & 4) != 0) globalSticky |= 0x40;
                    pmControl = (ushort)((pmControl & 0xFF04) | (byte)value); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 5 when width == 8 && (value & 0x20) == 0: pmControl = (ushort)((pmControl & 0x00FF) | ((byte)value << 8)); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                // PM28: clear only latched events. Live summary bits are read-only.
                case 0x28 when width == 32:
                    globalEnable = (ushort)((value >> 16) & 0x7FFF);
                    if ((value & 0x40) != 0) pmControl &= 0xFFFB;
                    globalSticky &= (ushort)~(value & 0xC0);
                    gpeStatus &= (ushort)~(value & (width == 8 ? 0x20u : 0x4720u)); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0x28 when width is 8 or 16:
                    if ((value & 0x40) != 0) pmControl &= 0xFFFB;
                    globalSticky &= (ushort)~(value & 0xC0);
                    gpeStatus &= (ushort)~(value & (width == 8 ? 0x20u : 0x4720u)); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0x29 when width == 8: gpeStatus &= (ushort)~((value & 0x47) << 8); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0x2A when width == 16: globalEnable = (ushort)(value & 0x7FFF); return 0;
                case 0x2A when width == 8: globalEnable = (ushort)((globalEnable & 0x7F00) | (byte)value); return 0;
                case 0x2B when width == 8: globalEnable = (ushort)((globalEnable & 0xFF) | ((value & 0x7F) << 8)); return 0;
                case 0x2C when width is 8 or 16:
                    // Locking or SMM-active behavior is not implemented by the CPU.
                    if ((value & 0x10) != 0) return -2;
                    globalControl = (ushort)((globalControl & 2) | (value & 1));
                    if ((value & 2) != 0) { globalControl |= 2; pmStatus |= 0x20; pic.SetInterrupt(PIC.IRQ.LPC, IRQ); }
                    return 0;
                case 0x2D when width == 8: return 0; // reserved high byte
                case 0x1E or 0x2F when width == 8:
                    smiCommand = (byte)value; globalSticky |= 0x80; return 0;
                // Observed chipset configuration latches, no fabricated GPIO input.
                case 0x26 when width == 16: reg26 = (ushort)value; return 0;
                case 0x26 when width == 8: reg26 = (ushort)((reg26 & 0xFF00) | (byte)value); return 0;
                case 0x27 when width == 8: reg26 = (ushort)((reg26 & 0xFF) | ((value & 0xFF) << 8)); return 0;
                case 0x49 when width == 8: reg49 = (byte)value; return 0;
                case 0x20 when width == 32: gpeStatus &= (ushort)~value; gpeEnable = (ushort)(value >> 16); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0x20 when width == 16: gpeStatus &= (ushort)~value; pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0x22 when width == 16: gpeEnable = (ushort)value; pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0x20 when width == 8: gpeStatus &= (ushort)~(byte)value; pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0x21 when width == 8: gpeStatus &= (ushort)~((byte)value << 8); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0x22 when width == 8: gpeEnable = (ushort)((gpeEnable & 0xFF00) | (byte)value); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case 0x23 when width == 8: gpeEnable = (ushort)((gpeEnable & 0x00FF) | ((byte)value << 8)); pic.SetInterrupt(PIC.IRQ.LPC, IRQ); return 0;
                case >= 0xC0 and <= 0xD9 when width == 8:
                    gpio[offset - 0xC0] = (byte)value; return 0;
                case >= 0xC0 and <= 0xD8 when width == 16:
                    gpio[offset - 0xC0] = (byte)value;
                    gpio[offset - 0xBF] = (byte)(value >> 8); return 0;
                case >= 0xC0 and <= 0xD6 when width == 32:
                    gpio[offset - 0xC0] = (byte)value;
                    gpio[offset - 0xBF] = (byte)(value >> 8);
                    gpio[offset - 0xBE] = (byte)(value >> 16);
                    gpio[offset - 0xBD] = (byte)(value >> 24); return 0;
                default: return -2;
            }
        }
    }
}
