namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SPU
    {
        private static readonly int[] Steps = [7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767];
        private static readonly int[] IndexChange = [-1,-1,-1,-1,2,4,6,8];

        private int AdvanceChannel(int index, ref Channel c)
        {
            int format = (int)((c.Control >> 29) & 3);
            if (format == 3)
            {
                if (index < 8) { c.Sample = 0; return 0; }
                if (index < 14)
                {
                    c.Sample = c.Phase >= 7 - (int)((c.Control >> 24) & 7) ? 32767 : -32768;
                    c.Phase = (c.Phase + 1) & 7;
                }
                else
                {
                    c.Sample = (c.Noise & 1) != 0 ? -32768 : 32767;
                    c.Noise = (ushort)((c.Noise >> 1) ^ ((c.Noise & 1) != 0 ? 0x6000 : 0));
                }
                return 0;
            }
            int words = (int)c.Length + c.Loop;
            if (words < 4) { c.Sample = 0; return 0; }
            int end = words << (format == 0 ? 2 : format == 1 ? 1 : 3);
            int loop = c.Loop << (format == 0 ? 2 : format == 1 ? 1 : 3);
            if (format == 2)
            {
                if (c.HeaderPending)
                {
                    ErrorAddress = c.Source;
                    int result = tlb.TLB_Read(c.Source, 32, out uint header);
                    if (result < 0) return result;
                    c.Sample = (short)header;
                    c.StepIndex = Math.Min((int)((header >> 16) & 0x7F), 88);
                    c.Offset = 8;
                    c.HeaderPending = false;
                    if (loop < 8) loop = 8;
                    return 0;
                }
                loop = Math.Max(loop, 8);
            }
            if (c.Offset >= end)
            {
                switch ((c.Control >> 27) & 3)
                {
                    case 1:
                        if (loop >= end) { c.Sample = 0; return 0; }
                        c.Offset = loop;
                        if (format == 2 && c.LoopValid) { c.Sample = c.LoopSample; c.StepIndex = c.LoopIndex; }
                        break;
                    case 2:
                        c.Control &= 0x7FFFFFFF;
                        if ((c.Control & 0x8000) == 0) c.Sample = 0;
                        return 0;
                    default: c.Sample = 0; return 0;
                }
            }
            if (format == 2 && c.Offset == loop)
            {
                c.LoopSample = c.Sample;
                c.LoopIndex = c.StepIndex;
                c.LoopValid = true;
            }
            uint address = c.Source + (uint)(format == 0 ? c.Offset : format == 1 ? c.Offset * 2 : c.Offset >> 1);
            ErrorAddress = address;
            int read = tlb.TLB_Read(address, format == 1 ? 16 : 8, out uint data);
            if (read < 0) return read;
            switch (format)
            {
                case 0: c.Sample = (sbyte)data << 8; break;
                case 1: c.Sample = (short)data; break;
                case 2:
                    int nibble = (int)((data >> ((c.Offset & 1) * 4)) & 15);
                    int step = Steps[c.StepIndex];
                    int difference = (step >> 3) + ((nibble & 1) != 0 ? step >> 2 : 0) + ((nibble & 2) != 0 ? step >> 1 : 0) + ((nibble & 4) != 0 ? step : 0);
                    c.Sample = Math.Clamp(c.Sample + ((nibble & 8) != 0 ? -difference : difference), -32767, 32767);
                    c.StepIndex = Math.Clamp(c.StepIndex + IndexChange[nibble & 7], 0, 88);
                    break;
            }
            c.Offset++;
            return 0;
        }
    }
}
