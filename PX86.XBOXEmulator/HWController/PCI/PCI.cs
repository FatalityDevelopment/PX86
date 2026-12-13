namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class PCI
    {
        public uint Address;
        public byte Revision = 0xB2;
        private readonly Memory.RAM ram;
        private readonly PIC pic;
        internal readonly uint[] config = new uint[0x10100 / 4];
        public bool ROMDisabled;
        public uint GPUBase = 0xFD000000;
        public uint LPCBase;
        public uint SMBBase;
        public uint SMBAuxBase;
        public uint GPUCommand, LPCCommand, SMBCommand;
        public uint IDEBase;
        public uint USB0Base, USB1Base;
        public uint NICBase;
        public uint NICCommand => config[0x2004 >> 2] & 0xFFFF;
        public uint USB0Command => config[0x1004 >> 2] & 0xFFFF;
        public uint USB1Command => config[0x1804 >> 2] & 0xFFFF;
        public uint APUBase;
        public uint AC97Base, AC97CodecBase, AC97BusBase;
        public uint AC97Command => config[0x3004 >> 2] & 0xFFFF;
        public uint APUCommand => config[0x2804 >> 2] & 0xFFFF;
        public uint IDECommand => config[0x4804 >> 2] & 0xFFFF;
        public PCI(Memory.RAM memory, PIC controller) { ram = memory; pic = controller; }
        public void Reset()
        {
            Address = 0; ROMDisabled = false; ram.RestoreOverlay();
            Array.Clear(config);
            GPUBase = 0xFD000000; GPUCommand = 2; LPCCommand = SMBCommand = 0;
            LPCBase = SMBBase = SMBAuxBase = IDEBase = APUBase = AC97Base = AC97CodecBase = AC97BusBase = USB0Base = USB1Base = NICBase = 0;
            config[0x10010 >> 2] = GPUBase;
            config[0x10014 >> 2] = 0xF0000008;
            // BAR attribute bits are fixed even before firmware assigns a base.
            // Sizes below follow the Xbox PCI hardware dump, not its booted bases.
            config[0x10 >> 2] = 8;
            config[0x910 >> 2] = 1;
            config[0x2014 >> 2] = 1;
            config[0x3010 >> 2] = 1;
            config[0x3014 >> 2] = 1;
            config[0x10018 >> 2] = 8;
            config[0x810 >> 2] = Revision == 0xB2 ? 1u : 0u;
            config[0x884 >> 2] = Revision == 0xC3 ? 1u : 0u;
            // MCPX interrupt-routing registers. PIRQ C is the NV2A/AGP input.
            config[0x864 >> 2] = 0x00000B0C;
            config[0x868 >> 2] = 0x00031000;
            config[0x86C >> 2] = 0x0E065491;
            pic.SetRoute(PIC.IRQ.LPC, 12);
            pic.SetRoute(PIC.IRQ.SMBus, 11);
            pic.SetRoute(PIC.IRQ.GPU, 3);
            pic.SetRoute(PIC.IRQ.APU, 5);
            pic.SetRoute(PIC.IRQ.AC97, 6);
            pic.SetRoute(PIC.IRQ.USB0, 1);
            pic.SetRoute(PIC.IRQ.USB1, 9);
            config[0x914 >> 2] = 1;
            config[0x918 >> 2] = 1;
            // MCPX IDE: legacy task-file ports are fixed, not programmable BARs.
            // BAR4 is a 16-byte bus-master I/O window.
            config[0x4820 >> 2] = 1;
            config[0x4804 >> 2] = 0x00100000; // capabilities-list status bit
            config[0x4834 >> 2] = 0x44;
            config[0x483C >> 2] = 0x01030000;
            config[0x4844 >> 2] = 0x00020001; // PM capability, version 2
            config[0x484C >> 2] = 0x00000900;
            // Initial timing latches use the documented DVT4 register values
            // as defaults; their electrical reset values are not documented.
            config[0x4858 >> 2] = 0x20202020;
            config[0x485C >> 2] = 0xFFFF00FF;
            config[0x4860 >> 2] = 0xC0C0C0C0;

            // Configuration-space values observed on DVT4 (xboxdevwiki.net/PCI).
            // These are initial model values, not a claim of measured power-on reset values.
            // Do not copy the booted machine's programmed BARs or command enables.
            config[0x04 >> 2] = 0x00100000;
            config[0x34 >> 2] = 0x40;
            config[0x40 >> 2] = 0x00206002;
            config[0x44 >> 2] = 0x1F000217;
            config[0x48 >> 2] = 0x00000014;
            config[0x4C >> 2] = 1;
            config[0x54 >> 2] = 0x10000000;
            config[0x60 >> 2] = 0x20010008;
            config[0x68 >> 2] = 0x10;
            config[0x88 >> 2] = 1;
            config[0x8C >> 2] = 0x3FF6F417;
            config[0x94 >> 2] = 0xF9FEFFFF;
            config[0xA4 >> 2] = 0x2001;
            config[0xB0 >> 2] = 1;
            config[0xC0 >> 2] = config[0xC4 >> 2] = 0x00033333;
            config[0xC8 >> 2] = 0x13;
            config[0xD4 >> 2] = 1;
            config[0xE0 >> 2] = 0x00400006;
            config[0xE4 >> 2] = 0x01FF75B7;
            config[0xF0 >> 2] = 0xF0000001;
            config[0x304 >> 2] = 0x00200000;
            config[0x804 >> 2] = 0x00B00000;
            config[0x834 >> 2] = 0x50;
            config[0x844 >> 2] = 0x20000000;
            config[0x848 >> 2] = 0x440;
            config[0x850 >> 2] = 0x01410008;
            config[0x858 >> 2] = 0xA0;
            config[0x898 >> 2] = 0x811CED04;
            config[0x8A4 >> 2] = 0x01500044;
            config[0x8A8 >> 2] = 0x00150004;
            config[0x8AC >> 2] = 0x00070001;
            config[0x8B0 >> 2] = 0x02010000;
            config[0x8BC >> 2] = 0x01008001;
            config[0x8D0 >> 2] = 0x607F7E7C;
            config[0x8D4 >> 2] = 0x7C7E7C78;
            config[0x8D8 >> 2] = 0x00007E7F;
            config[0x8F0 >> 2] = 0xF00;
            config[0x904 >> 2] = 0x00B00000;
            config[0x934 >> 2] = 0x44;
            config[0x93C >> 2] = 0x01030100;
            config[0x944 >> 2] = 0x00020001;
            config[0x1004 >> 2] = config[0x1804 >> 2] = config[0x2004 >> 2] =
                config[0x2804 >> 2] = config[0x3004 >> 2] = 0x00B00000;
            config[0x1034 >> 2] = config[0x1834 >> 2] = config[0x2034 >> 2] =
                config[0x2834 >> 2] = config[0x3034 >> 2] = config[0x4034 >> 2] = 0x44;
            config[0x103C >> 2] = config[0x183C >> 2] = 0x01030100;
            config[0x1044 >> 2] = config[0x1844 >> 2] = 0xDA020001;
            config[0x104C >> 2] = 2;
            config[0x184C >> 2] = 3;
            config[0x1050 >> 2] = 0x0F;
            config[0x1850 >> 2] = 0x30;
            config[0x203C >> 2] = 0x14010100;
            config[0x2044 >> 2] = 0xFE020001;
            config[0x204C >> 2] = 4;
            config[0x283C >> 2] = 0x0C010100;
            config[0x2844 >> 2] = 0x00020001;
            config[0x284C >> 2] = 0x50A;
            config[0x303C >> 2] = 0x05020100;
            config[0x3044 >> 2] = 0x00020001;
            config[0x304C >> 2] = 0x01010106;
            config[0x4004 >> 2] = 0x00A00000;
            config[0x401C >> 2] = 0x02800000;
            config[0x4044 >> 2] = 0x00020001;
            config[0x404C >> 2] = 0xB08;
            config[0x4050 >> 2] = 0xD0C;
            config[0x4054 >> 2] = 0xF0E;
            config[0xF004 >> 2] = 0x02200000;
            config[0xF040 >> 2] = 1;
            config[0xF044 >> 2] = 0x80000000;
            config[0xF048 >> 2] = 0x14;
            config[0xF054 >> 2] = 0x10000000;
            config[0x10004 >> 2] = 0x02B00000;
            config[0x10034 >> 2] = 0x60;
            config[0x1003C >> 2] = 0x01050100;
            config[0x10044 >> 2] = 0x00200002;
            config[0x10048 >> 2] = 0x1F000017;
            config[0x10058 >> 2] = 0x0023D6CE;
            config[0x10060 >> 2] = 0x00024401;
            config[0x10080 >> 2] = 0x2B16D065;

        }
        public int Read(ushort port, int width, out uint value)
        {
            value = 0;
            uint mask = width switch { 8 => 0xFFu, 16 => 0xFFFFu, 32 => uint.MaxValue, _ => 0 };
            switch (port)
            {
                case 0xCF8 when width is 8 or 16 or 32:
                case 0xCF9 when width == 8:
                case 0xCFA when width is 8 or 16:
                case 0xCFB when width == 8:
                    value = (Address >> ((port - 0xCF8) * 8)) & mask; return 0;
                case 0xCFC when width is 8 or 16 or 32:
                case 0xCFD when width == 8:
                case 0xCFE when width is 8 or 16:
                case 0xCFF when width == 8:
                    break;
                default: return -2;
            }
            if ((Address & 0x80000000) == 0) { value = mask; return 0; }
            return ReadConfig((Address & 0x00FFFFFC) | (uint)(port - 0xCFC), width, out value);
        }
        internal int ReadConfig(uint address, int width, out uint value)
        {
            value = 0;
            int shift = (int)(address & 3) * 8;
            uint mask = width switch { 8 => 0xFFu, 16 when shift <= 16 => 0xFFFFu, 32 when shift == 0 => uint.MaxValue, _ => 0 };
            if (mask == 0) return -2;
            uint reg = address & 0x00FFFFFC;

            uint id;
            uint classCode;
            switch (reg & 0xFFFF00)
            {
                case 0x000000: id = 0x02A510DE; classCode = 0x060000A1; break;
                case 0x000300: id = 0x02A610DE; classCode = 0x050000A1; break;
                case 0x000800: id = 0x01B210DE; classCode = 0x06010000u | Revision; break;
                case 0x000900: id = 0x01B410DE; classCode = 0x0C0500B1; break;
                case 0x001000: case 0x001800: id = 0x01C210DE; classCode = 0x0C0310B1; break;
                case 0x002000: id = 0x01C310DE; classCode = 0x020000B1; break;
                case 0x002800: id = 0x01B010DE; classCode = 0x040100B1; break;
                case 0x003000: id = 0x01B110DE; classCode = 0x040100B1; break;
                case 0x004000: id = 0x01B810DE; classCode = 0x060400B1; break;
                case 0x004800: id = 0x01BC10DE; classCode = 0x01018AB1; break;
                case 0x00F000: id = 0x01B710DE; classCode = 0x060400A1; break;
                case 0x010000: id = 0x02A010DE; classCode = 0x030000A1; break;
                default: value = mask; return 0; // no target: PCI master abort
            }
            uint data;
            switch (reg & 0xFC)
            {
                case 0: data = id; break;
                case 8: data = classCode; break;
                case 0x0C:
                    data = (reg & 0xFFFF00) switch { 0xF000 or 0x4000 => 0x00010000, 0 or 0x300 or 0x800 or 0x900 or 0x3000 => 0x00800000, _ => 0 };
                    data |= config[reg >> 2]; break;
                case 4 when reg == 0x10004: data = config[reg >> 2] | GPUCommand; break;
                case 4: case 0x10: case 0x14: case 0x18: case 0x1C: case 0x20: case 0x24: case 0x28: case 0x2C: case 0x30: case 0x34: case 0x38: case 0x3C:
                    data = config[reg >> 2]; break;
                default:
                    // PCI configuration is readable throughout a present function's
                    // 256-byte space. This is not a device MMIO or I/O access.
                    // Uncharacterized zero-valued slots use the observed configuration
                    // image; no peripheral behavior is inferred from those slots.
                    switch (reg)
                    {
                        case 0x58: case 0x5C: case >= 0x70 and <= 0x7C:
                        case >= 0xF058 and <= 0xF0FC:
                            data = uint.MaxValue; break;
                        // The documented APU config dump repeats the PM capability above 50h.
                        case >= 0x2850 and <= 0x28FC:
                            data = config[0x2844 >> 2]; break;
                        default:
                            data = config[reg >> 2]; break;
                    }
                    break;
            }
            value = (data >> shift) & mask;
            return 0;
        }
        public int Write(ushort port, int width, uint value)
        {
            uint mask = width switch { 8 => 0xFFu, 16 => 0xFFFFu, 32 => uint.MaxValue, _ => 0 };
            int shift;
            switch (port)
            {
                case 0xCF8 when width is 8 or 16 or 32:
                case 0xCF9 when width == 8:
                case 0xCFA when width is 8 or 16:
                case 0xCFB when width == 8:
                    shift = (port - 0xCF8) * 8; mask <<= shift;
                    Address = ((Address & ~mask) | ((value << shift) & mask)) & 0x80FFFFFC; return 0;
                case 0xCFC when width is 8 or 16 or 32:
                case 0xCFD when width == 8:
                case 0xCFE when width is 8 or 16:
                case 0xCFF when width == 8:
                    shift = (port - 0xCFC) * 8; mask <<= shift; break;
                default: return -2;
            }
            if ((Address & 0x80000000) == 0) return 0;
            return WriteConfig((Address & 0x00FFFFFC) | (uint)(port - 0xCFC), width, value);
        }
        internal int WriteConfig(uint address, int width, uint value)
        {
            int shift = (int)(address & 3) * 8;
            uint mask = width switch { 8 => 0xFFu, 16 when shift <= 16 => 0xFFFFu, 32 when shift == 0 => uint.MaxValue, _ => 0 };
            if (mask == 0) return -2;
            mask <<= shift;
            uint reg = address & 0x00FFFFFC;

            switch (reg & 0xFFFF00)
            {
                case 0: case 0x300: case 0x800: case 0x900: case 0x1000: case 0x1800: case 0x2000: case 0x2800:
                case 0x3000: case 0x4000: case 0x4800: case 0xF000: case 0x10000: break;
                default: return 0; // absent device does not latch data
            }
            uint data = (config[reg >> 2] & ~mask) | ((value << shift) & mask);
            switch (reg)
            {
                case 0x810 when Revision == 0xB2:
                case 0x884 when Revision == 0xC3:
                    // A BAR size probe does not remap the live port window.
                    data = (data & 0xFFFFFF00) | 1;
                    if (value != uint.MaxValue || width != 32) LPCBase = data & 0xFF00;
                    break;
                case 0x810: case 0x884:
                    // The other revision's decode register is not implemented.
                    return 0;
                case 0x914: data = (data & 0xFFFFFFF0) | 1; if (value != uint.MaxValue || width != 32) SMBBase = data & 0xFFF0; break;
                case 0x918: data = (data & 0xFFFFFFE0) | 1; if (value != uint.MaxValue || width != 32) SMBAuxBase = data & 0xFFE0; break;
                case 0x10010:
                    data &= 0xFF000000;
                    // This CPU's native RAM aperture is fixed; reject overlapping BARs
                    // until dynamic RAM/MMIO arbitration is implemented.
                    if (data == 0xFF000000 && value == uint.MaxValue && width == 32) break;
                    if (data < Memory.RAM.RAM_APERTURE || data >= 0xFF000000 || data is >= 0xF0000000 and < 0xF8000000) return -2;
                    GPUBase = data; break;
                case 0x10014:
                    // The unified-memory BAR currently supports its retail aperture.
                    data = (data & 0xF8000000) | 8;
                    if (data is not (0xF0000008 or 0xF8000008)) return -2;
                    if (data == 0xF8000008 && value != uint.MaxValue) return -2;
                    break;
                case 0x4804:
                    // Keep the fixed PCI capability-list status bit; command
                    // writes must not accidentally erase status during byte I/O.
                    data = 0x00100000 | (data & 0x00000145);
                    break;
                // BAR address masks and fixed attributes for the PCI functions.
                // These update PCI configuration only; an assigned BAR does not
                // supply a missing device's MMIO/I/O engine.
                case 0x10: data = (data & 0xC0000000) | 8; break;
                case 0x910: data = (data & 0xFFFFFFF0) | 1; break;
                case 0x1010: case 0x1810:
                    data &= 0xFFFFF000;
                    if (value != uint.MaxValue || width != 32)
                    {
                        if (reg == 0x1010) USB0Base = data;
                        else USB1Base = data;
                    }
                    break;
                case 0x2010:
                    data &= 0xFFFFFC00;
                    if (value != uint.MaxValue || width != 32)
                        NICBase = data;
                    break;
                case 0x2014: data = (data & 0xFFFFFFF8) | 1; break;
                case 0x2810:
                    data &= 0xFFF80000;
                    if (value != uint.MaxValue || width != 32)
                    {
                        if (data != 0 && (data < Memory.RAM.RAM_APERTURE || data >= 0xFF000000 || data is >= 0xF0000000 and < 0xF8000000)) return -2;
                        APUBase = data;
                    }
                    break;
                case 0x3010:
                    data = (data & 0xFFFFFF00) | 1;
                    if (value != uint.MaxValue || width != 32) AC97CodecBase = data & 0xFF00;
                    break;
                case 0x3014:
                    data = (data & 0xFFFFFF80) | 1;
                    if (value != uint.MaxValue || width != 32) AC97BusBase = data & 0xFF80;
                    break;
                case 0x3018:
                    data &= 0xFFFFF000;
                    if (value != uint.MaxValue || width != 32)
                    {
                        if (data != 0 && (data < Memory.RAM.RAM_APERTURE || data >= 0xFF000000 || data is >= 0xF0000000 and < 0xF8000000)) return -2;
                        AC97Base = data;
                    }
                    break;
                case 0x10018: data = (data & 0xFFF80000) | 8; break;
                case 0x4820:
                    data = (data & 0xFFFFFFF0) | 1;
                    if (value != uint.MaxValue || width != 32) IDEBase = data & 0xFFF0;
                    break;
                case 0x483C:
                    data = 0x01030000 | (data & 0xFF);
                    break;
                // PM capability headers and fixed identification/configuration data.
                case 0x40: case 0x44: case 0x60: case 0x850:
                case 0x944: case 0x1044: case 0x1844: case 0x2044:
                case 0x2844: case 0x3044: case 0x4044:
                case 0x104C: case 0x184C: case 0x204C: case 0x284C: case 0x304C:
                case 0x10044: case 0x10048: case 0x10060: case 0x10080:
                case 0x58: case 0x5C: case >= 0x70 and <= 0x7C:
                case >= 0xF058 and <= 0xF0FC:
                case >= 0x2850 and <= 0x28FC:
                case 0x4844: case 0x484C:
                    return 0; // fixed capability and observed capability extension
                case 0x948: case 0x1048: case 0x1848: case 0x2048:
                case 0x2848: case 0x3048: case 0x4048: case 0x10064:
                case 0x4848:
                    // D0 is the only modeled power state. Do not silently claim
                    // the ATA engine supports a power transition.
                    if ((data & 3) != 0) return -2;
                    data = 0;
                    break;
                case 0x4840: case 0x4850: case 0x4854:
                case 0x4858: case 0x485C: case 0x4860:
                    // IDE configuration and timing latches. Timing effects and
                    // the ATA/ATAPI transfer engines are separate hardware work.
                    break;
                case >= 0x4864 and <= 0x48FC:
                    return 0; // reserved IDE configuration space
                case 0x804: LPCCommand = data & 0x147; data = (config[reg >> 2] & 0xFFFF0000 & ~((value << shift) & mask & 0xF9000000)) | LPCCommand; break;
                case 0x904: SMBCommand = data & 0x147; data = (config[reg >> 2] & 0xFFFF0000 & ~((value << shift) & mask & 0xF9000000)) | SMBCommand; break;
                case 0x10004:
                    GPUCommand = ((GPUCommand & ~mask) | ((value << shift) & mask)) & 0x147;
                    config[reg >> 2] &= ~((value << shift) & mask & 0xF9000000);
                    return 0;
                case 0x880:
                    if ((data & 2) != 0 && !ROMDisabled) { ram.HideOverlay(); ROMDisabled = true; }
                    if (ROMDisabled) data |= 2;
                    break;
                // The existing byte-enable merge above applies to each IRQ routing byte.
                case 0x864:
                    pic.SetRoute(PIC.IRQ.LPC, (byte)data);
                    pic.SetRoute(PIC.IRQ.SMBus, (byte)(data >> 8));
                    break;
                case 0x868:
                    pic.SetRoute(PIC.IRQ.GPU, (byte)(data >> 16));
                    break;
                case 0x86C:
                    pic.SetRoute(PIC.IRQ.APU, (byte)((data >> 12) & 15));
                    pic.SetRoute(PIC.IRQ.AC97, (byte)((data >> 16) & 15));
                    break;
                case 0x64: case 0x6C: case 0x80: case 0x84:
                case 0x340: case 0x344: case 0x35C: case 0x364: case 0x368: case 0x36C:
                case 0x84C: case 0x854: case 0x860: case 0x888: case 0x88C: case 0x89C: case 0x8B4: case 0x8C8:
                case 0x48: case 0x4C: case 0x54: case 0x68: case 0x88: case 0x8C:
                case 0x94: case 0xA4: case 0xB0: case 0xC0: case 0xC4: case 0xC8:
                case 0xD4: case 0xD8: case 0xE0: case 0xE4: case 0xF0:
                case 0x844: case 0x848: case 0x858: case 0x898: case 0x8A4: case 0x8A8:
                case 0x8AC: case 0x8B0: case 0x8BC: case 0x8D0: case 0x8D4: case 0x8D8: case 0x8F0:
                // Observed device-specific configuration locations. These retain
                // programmed values; electrical effects are not implemented here.
                case 0x940: case 0x1040: case 0x1840: case 0x2040:
                case 0x2840: case 0x3040: case 0x4040: case 0x10040:
                case 0x1050: case 0x1850: case 0x404C: case 0x4050: case 0x4054:
                case 0xF040: case 0xF044: case 0xF048: case 0xF054:
                case 0x1004C: case 0x10054: case 0x10058: case 0x1005C:
                case 0xF04C:
                    // Configuration latches; physical link/DRAM timing is not yet modeled.
                    break;
                default:
                    switch (reg & 0xFC)
                    {
                        case 0: case 8: case 0x34: case 0x38: return 0;
                        case 4: data = (config[reg >> 2] & 0xFFFF0000 & ~((value << shift) & mask & 0xF9000000)) | (data & 0x147); break;
                        case 0x0C: data &= 0x0000FFFF; break;
                        // Type 1 bridge windows, not Type 0 endpoint BARs.
                        case 0x18 when (reg & 0xFFFF00) is 0xF000 or 0x4000:
                        case 0x20 when (reg & 0xFFFF00) is 0xF000 or 0x4000:
                        case 0x24 when (reg & 0xFFFF00) is 0xF000 or 0x4000:
                        case 0x28 when (reg & 0xFFFF00) is 0xF000 or 0x4000:
                        case 0x2C when (reg & 0xFFFF00) is 0xF000 or 0x4000:
                        case 0x30 when (reg & 0xFFFF00) is 0xF000 or 0x4000:
                            break;
                        case 0x1C when (reg & 0xFFFF00) is 0xF000 or 0x4000:
                            // Secondary status is not an ordinary writable latch.
                            data = (data & 0xFFFF) | (config[reg >> 2] & 0xFFFF0000 & ~((value << shift) & mask & 0xF9000000));
                            break;
                        case 0x3C when (reg & 0xFFFF00) is 0xF000 or 0x4000:
                            data = (data & 0x0FFF00FF) | (config[reg >> 2] & 0x0000FF00);
                            break;
                        case 0x3C:
                            data = (config[reg >> 2] & 0xFFFFFF00) | (data & 0xFF);
                            break;
                        // All implemented BARs are handled above. Unused BARs,
                        // absent CardBus CIS pointers and absent expansion ROMs
                        // are hardwired zero: writes, including probes, do not latch.
                        case 0x10: case 0x14: case 0x18: case 0x1C:
                        case 0x20: case 0x24: case 0x28: case 0x2C: case 0x30:
                            return 0;
                        default:
                            // Zero writes to uncharacterized zero-valued configuration
                            // locations do not change this model. Do not invent a writable
                            // register or claim a nonzero device command succeeded.
                            if ((config[reg >> 2] & mask) == 0 && ((value << shift) & mask) == 0) return 0;
                            return -2;
                    }
                    break;
            }
            config[reg >> 2] = data;
            return 0;
        }
    }
}
