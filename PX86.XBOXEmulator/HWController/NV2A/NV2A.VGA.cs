namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        private readonly byte[] sequencer = new byte[8], graphicsController = new byte[16], attribute = new byte[32];
        private readonly byte[] palette = new byte[256 * 3];
        private readonly byte[] crtcScratch = new byte[256];
        private byte sequencerIndex, graphicsIndex, attributeIndex, miscellaneousOutput, featureControl, vgaEnable;
        private byte dacMask, dacState;
        private int dacRead, dacWrite;
        private bool attributeData, attributeDisplayEnabled, crtcUnlocked;
        private uint crtcConfig;
        private readonly uint[] ramdac = new uint[0x1000 / 4];

        private void ResetVGA()
        {
            crtcIndex = sequencerIndex = graphicsIndex = attributeIndex = 0;
            miscellaneousOutput = 1; featureControl = 0; vgaEnable = 1;
            dacMask = 0xFF; dacState = 0; dacRead = dacWrite = 0;
            attributeData = crtcUnlocked = false;
            // Attribute palette access begins in display mode until the guest changes it.
            attributeDisplayEnabled = true;
            crtcConfig = 0;
            Array.Clear(crtc); Array.Clear(crtcScratch); Array.Clear(sequencer);
            Array.Clear(graphicsController); Array.Clear(attribute); Array.Clear(palette); Array.Clear(ramdac);
        }

        // PRMCIO/PRMVIO/PRMDIO expose the byte-wide indexed VGA registers.
        // A 16-bit index/data write is two ordered byte writes, never a DWORD latch.
        private int ReadVGA(uint address, int width, out uint value)
        {
            value = 0;
            if (width == 8) { int rc = ReadVGA(address, out byte data); value = data; return rc; }
            if (width != 16) return -2;
            int result = ReadVGA(address, out byte lo);
            if (result < 0) return result;
            result = ReadVGA(address + 1, out byte hi);
            value = (uint)(lo | hi << 8); return result;
        }
        private int WriteVGA(uint address, int width, uint value)
        {
            if (width == 8) return WriteVGA(address, (byte)value);
            if (width != 16) return -2;
            int result = WriteVGA(address, (byte)value);
            return result < 0 ? result : WriteVGA(address + 1, (byte)(value >> 8));
        }
        private int ReadVGA(uint address, out byte value)
        {
            value = 0;
            switch (address)
            {
                case 0x0C03C2: value = 0; return 0; // input status 0, no monitor sense pins modeled
                case 0x0C03C3: value = vgaEnable; return 0;
                case 0x0C03C4: value = sequencerIndex; return 0;
                case 0x0C03C5: value = sequencer[sequencerIndex]; return 0;
                case 0x0C03CC: value = miscellaneousOutput; return 0;
                case 0x0C03CE: value = graphicsIndex; return 0;
                case 0x0C03CF: value = graphicsController[graphicsIndex]; return 0;
                case 0x6013C0: value = (byte)(attributeIndex | (attributeDisplayEnabled ? 0x20 : 0)); return 0;
                case 0x6013C1: value = attribute[attributeIndex]; return 0;
                case 0x6013B4: case 0x6013D4: value = crtcIndex; return 0;
                case 0x6013B5: case 0x6013D5: return ReadCRTC(crtcIndex, out value);
                case 0x6013BA: case 0x6013DA:
                    attributeData = false;
                    if (displayNumerator != 0)
                    {
                        ulong linePixels = (ulong)horizontalTotal + 1;
                        uint line = (uint)(displayPosition / linePixels), pixel = (uint)(displayPosition % linePixels);
                        bool sync = verticalSyncStart <= verticalSyncEnd ? line >= verticalSyncStart && line <= verticalSyncEnd : line >= verticalSyncStart || line <= verticalSyncEnd;
                        bool blank = line < verticalValidStart || line > verticalValidEnd || pixel < horizontalValidStart || pixel > horizontalValidEnd;
                        value = (byte)((sync ? 8 : 0) | (blank ? 1 : 0));
                    }
                    return 0;
                case 0x6013CA: value = featureControl; return 0;
                case 0x6813C6: value = dacMask; return 0;
                case 0x6813C7: value = dacState; return 0;
                case 0x6813C8: value = (byte)(dacWrite / 3); return 0;
                case 0x6813C9: value = palette[dacRead]; if (++dacRead == palette.Length) dacRead = 0; return 0;
                default: return -2;
            }
        }
        private int WriteVGA(uint address, byte value)
        {
            switch (address)
            {
                case 0x0C03C2: miscellaneousOutput = value; return 0;
                case 0x0C03C3: vgaEnable = (byte)(value & 1); return 0;
                case 0x0C03C4: sequencerIndex = (byte)(value & 7); return 0;
                case 0x0C03C5: sequencer[sequencerIndex] = value; return 0;
                case 0x0C03CE: graphicsIndex = (byte)(value & 15); return 0;
                case 0x0C03CF: graphicsController[graphicsIndex] = value; return 0;
                case 0x6013C0:
                    if (!attributeData) { attributeIndex = (byte)(value & 31); attributeDisplayEnabled = (value & 0x20) != 0; }
                    else attribute[attributeIndex] = value;
                    attributeData = !attributeData; return 0;
                case 0x6013B4: case 0x6013D4: crtcIndex = value; return 0;
                case 0x6013B5: case 0x6013D5: return WriteCRTC(crtcIndex, value);
                case 0x6013BA: case 0x6013DA: featureControl = value; return 0;
                case 0x6813C6: dacMask = value; return 0;
                case 0x6813C7: dacRead = value * 3; dacState = 3; return 0;
                case 0x6813C8: dacWrite = value * 3; dacState = 0; return 0;
                case 0x6813C9: palette[dacWrite] = value; if (++dacWrite == palette.Length) dacWrite = 0; return 0;
                default: return -2;
            }
        }

        private int ReadCRTC(byte index, out byte value)
        {
            value = 0;
            switch (index)
            {
                case 0x1F: value = crtcUnlocked ? (byte)1 : (byte)0; return 0;
                case 0x26: value = (byte)(attributeIndex | (attributeDisplayEnabled ? 0x20 : 0)); return 0;
                case 0x58: value = crtcScratch[crtc[0x57]]; return 0;
                case <= 0x18:
                case 0x19: case 0x1A: case 0x1B: case 0x1C: case 0x20: case 0x21: case 0x25:
                case 0x28: case 0x2D: case 0x2E: case 0x2F: case 0x30: case 0x31: case 0x33:
                case 0x39: case 0x3B: case 0x3C: case 0x41: case 0x43: case 0x44: case 0x45: case 0x46:
                case 0x49: case 0x4B: case 0x52: case 0x53: case 0x54: case 0x57: case 0x59:
                    value = crtc[index]; return 0;
                default: return -2;
            }
        }
        private int WriteCRTC(byte index, byte value)
        {
            if (index == 0x1F)
            {
                if (value == 0x57) crtcUnlocked = true;
                else if (value == 0x99) crtcUnlocked = false;
                return 0;
            }
            if (index <= 7 && (crtc[0x11] & 0x80) != 0)
            {
                if (index == 7) crtc[7] = (byte)((crtc[7] & ~0x10) | (value & 0x10));
                return 0;
            }
            switch (index)
            {
                case <= 0x18: crtc[index] = value; return 0;
                case 0x26: return 0; // read-only attribute index mirror
                case 0x58: if (crtcUnlocked) crtcScratch[crtc[0x57]] = value; return 0;
                case 0x19: case 0x1A: case 0x1B: case 0x1C: case 0x20: case 0x21: case 0x25:
                case 0x28: case 0x2D: case 0x2E: case 0x2F: case 0x30: case 0x31: case 0x33:
                case 0x39: case 0x3B: case 0x3C: case 0x41: case 0x43: case 0x44: case 0x45: case 0x46:
                case 0x49: case 0x4B: case 0x52: case 0x53: case 0x54: case 0x57: case 0x59:
                    if (crtcUnlocked) crtc[index] = value; return 0;
                default: return -2;
            }
        }
    }
}
