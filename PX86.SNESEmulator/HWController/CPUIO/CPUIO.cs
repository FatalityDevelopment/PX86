namespace PX86.SNESEmulator.HWController
{
    public sealed partial class CPUIO
    {
        public byte NMITIMEN;
        public byte WRIO = 0xFF;
        public byte RDIO = 0xFF;
        public byte MEMSEL;
        public ushort HTIME = 0x1FF;
        public ushort VTIME = 0x1FF;
        public ushort WRDIV = 0xFFFF;
        public ushort RDDIV;
        public ushort RDMPY;
        public byte WRMPYA = 0xFF;
        public byte RDNMI = 0x02;
        public byte TIMEUP;
        public bool VBlank;
        public bool HBlank;
        public bool JoyBusy;
        private long mathReady;
        private ushort pendingDivision;
        private ushort pendingProduct;

        public void Reset()
        {
            NMITIMEN = 0;
            WRIO = 0xFF;
            RDIO = 0xFF;
            MEMSEL = 0;
            HTIME = 0x1FF;
            VTIME = 0x1FF;
            WRDIV = 0xFFFF;
            RDDIV = 0;
            RDMPY = 0;
            WRMPYA = 0xFF;
            RDNMI = 0x02;
            TIMEUP = 0;
            VBlank = false;
            HBlank = false;
            JoyBusy = false;
            mathReady = 0;
            pendingDivision = 0;
            pendingProduct = 0;
        }

        public void Write(ushort address, byte value, long count)
        {
            AdvanceMath(count);

            switch (address)
            {
                case 0x4200:
                    NMITIMEN = value;
                    if ((value & 0x30) == 0)
                        TIMEUP = 0;
                    break;

                case 0x4201:
                    WRIO = value;
                    RDIO = value;
                    break;

                case 0x4202:
                    WRMPYA = value;
                    break;

                case 0x4203:
                    pendingDivision = RDDIV;
                    pendingProduct = (ushort)(WRMPYA * value);
                    mathReady = count + 48;
                    break;

                case 0x4204:
                    WRDIV = (ushort)((WRDIV & 0xFF00) | value);
                    break;

                case 0x4205:
                    WRDIV = (ushort)((WRDIV & 0x00FF) | (value << 8));
                    break;

                case 0x4206:
                    pendingDivision = value == 0 ? (ushort)0xFFFF : (ushort)(WRDIV / value);
                    pendingProduct = value == 0 ? WRDIV : (ushort)(WRDIV % value);
                    mathReady = count + 96;
                    break;

                case 0x4207:
                    HTIME = (ushort)((HTIME & 0x100) | value);
                    break;

                case 0x4208:
                    HTIME = (ushort)((HTIME & 0xFF) | ((value & 1) << 8));
                    break;

                case 0x4209:
                    VTIME = (ushort)((VTIME & 0x100) | value);
                    break;

                case 0x420A:
                    VTIME = (ushort)((VTIME & 0xFF) | ((value & 1) << 8));
                    break;

                case 0x420D:
                    MEMSEL = (byte)(value & 1);
                    break;
            }
        }

        public byte Read(ushort address, byte openBus, long count)
        {
            AdvanceMath(count);

            switch (address)
            {
                case 0x4210:
                {
                    byte value = (byte)((openBus & 0x70) | RDNMI);
                    RDNMI &= 0x7F;
                    return value;
                }

                case 0x4211:
                {
                    byte value = (byte)((openBus & 0x7F) | TIMEUP);
                    TIMEUP = 0;
                    return value;
                }

                case 0x4212:
                    return (byte)((openBus & 0x3E) | (VBlank ? 0x80 : 0) | (HBlank ? 0x40 : 0) | (JoyBusy ? 1 : 0));

                case 0x4213:
                    return RDIO;

                case 0x4214:
                    return (byte)RDDIV;

                case 0x4215:
                    return (byte)(RDDIV >> 8);

                case 0x4216:
                    return (byte)RDMPY;

                case 0x4217:
                    return (byte)(RDMPY >> 8);

                default:
                    return openBus;
            }
        }

        private void AdvanceMath(long count)
        {
            if (mathReady == 0 || count < mathReady)
                return;

            RDDIV = pendingDivision;
            RDMPY = pendingProduct;
            mathReady = 0;
        }
    }
}
