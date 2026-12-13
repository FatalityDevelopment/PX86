namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        private readonly uint[] video = new uint[0x1000 / 4];
        private void ResetVideo() => Array.Clear(video);

        private int ReadVideo(uint offset, out uint value)
        {
            value = 0;
            switch (offset)
            {
                // Debug/arbitration configuration words: electrical FIFO thresholds
                // are retained, but their effect on memory-bus contention is not modeled.
                case 0x88: case 0x8C:
                case 0x100: case 0x140: case 0x700: case 0xB00:
                // Two independently programmed overlay buffers.
                case >= 0x900 and <= 0x95C:
                    value = video[offset >> 2]; return 0;
                case 0x704: return 0; // write-only stop command
                default: return -2;
            }
        }
        private int WriteVideo(uint offset, uint mask, uint value)
        {
            ref uint register = ref video[offset >> 2];
            switch (offset)
            {
                case 0x88: case 0x8C: case 0xB00: case >= 0x900 and <= 0x95C:
                    register = (register & ~mask) | value; return 0;
                case 0x100: register &= ~(value & 0x11); return 0;
                case 0x140: register = ((register & ~mask) | value) & 0x11; return 0;
                case 0x700:
                    // Do not claim an overlay has been submitted without the Vulkan
                    // overlay path. Disabled buffers do not require processing.
                    uint next = ((register & ~mask) | value) & 0x11;
                    if (next != 0) return -2;
                    register = next; return 0;
                case 0x704: if ((value & 1) != 0) video[0x700 / 4] = 0; return 0;
                default: return -2;
            }
        }
    }
}
