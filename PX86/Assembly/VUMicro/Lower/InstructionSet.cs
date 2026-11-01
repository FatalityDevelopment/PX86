namespace PX86
{
    public static partial class MicroLowerAsm
    {
        // Fixed instruction indices; opcode lookup tables depend on this order.
        // No instruction registration or sorting takes place at runtime.
        private static readonly AssemblyStruct[] MasterInstructionsTemplate =
        [
            // Instruction 0
            new() { Instruction = "B", Name = "Unconditional Branch", Syntax = "B Imm11", Processor = "COP2", BinValue = "01000000000000000000000000000000", BinMask = "11111111111111111111100000000000", u32Value = 0x40000000u, u32Mask = 0xFFFFF800u, s32Value = 1073741824, s32Mask = -2048, Fields = ["B", "-", "-", "-", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 1
            new() { Instruction = "BAL", Name = "Unconditional Branch with Saving Address", Syntax = "BAL VI[it], Imm11", Processor = "COP2", BinValue = "01000010000000000000000000000000", BinMask = "11111111111000001111100000000000", u32Value = 0x42000000u, u32Mask = 0xFFE0F800u, s32Value = 1107296256, s32Mask = -2033664, Fields = ["BAL", "-", "it", "-", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 2
            new() { Instruction = "DIV", Name = "Divide", Syntax = "DIV Q, VF[fs]fsf, VF[ft]ftf", Processor = "COP2", BinValue = "10000000000000000000001110111100", BinMask = "11111110000000000000011111111111", u32Value = 0x800003BCu, u32Mask = 0xFE0007FFu, s32Value = -2147482692, s32Mask = -33552385, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "DIV"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 3
            new() { Instruction = "EATAN", Name = "Arctangent", Syntax = "EATAN P, VF[fs]fsf", Processor = "COP2", BinValue = "10000000000000000000011111111101", BinMask = "11111111100111110000011111111111", u32Value = 0x800007FDu, u32Mask = 0xFF9F07FFu, s32Value = -2147481603, s32Mask = -6354945, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "EATAN"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 4
            new() { Instruction = "EATANxy", Name = "Arctangent", Syntax = "EATANxy P, VF[fs]", Processor = "COP2", BinValue = "10000001100000000000011101111100", BinMask = "11111111111111110000011111111111", u32Value = 0x8180077Cu, u32Mask = 0xFFFF07FFu, s32Value = -2122315908, s32Mask = -63489, Fields = ["LowerOP", "dest", "ft", "fs", "EATANxy"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 5
            new() { Instruction = "EATANxz", Name = "Arctangent", Syntax = "EATANxz P, VF[fs]", Processor = "COP2", BinValue = "10000001010000000000011101111101", BinMask = "11111111111111110000011111111111", u32Value = 0x8140077Du, u32Mask = 0xFFFF07FFu, s32Value = -2126510211, s32Mask = -63489, Fields = ["LowerOP", "dest", "ft", "fs", "EATANxz"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 6
            new() { Instruction = "EEXP", Name = "Exponent", Syntax = "EEXP P, VF[fs]fsf", Processor = "COP2", BinValue = "10000000000000000000011111111110", BinMask = "11111111100111110000011111111111", u32Value = 0x800007FEu, u32Mask = 0xFF9F07FFu, s32Value = -2147481602, s32Mask = -6354945, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "EEXP"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 7
            new() { Instruction = "ELENG", Name = "Length", Syntax = "ELENG P, VF[fs]", Processor = "COP2", BinValue = "10000001110000000000011100111110", BinMask = "11111111111111110000011111111111", u32Value = 0x81C0073Eu, u32Mask = 0xFFFF07FFu, s32Value = -2118121666, s32Mask = -63489, Fields = ["LowerOP", "dest", "ft", "fs", "ELENG"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 8
            new() { Instruction = "ERCPR", Name = "Reciprocal Number", Syntax = "ERCPR P, VF[fs]fsf", Processor = "COP2", BinValue = "10000000000000000000011110111110", BinMask = "11111111100111110000011111111111", u32Value = 0x800007BEu, u32Mask = 0xFF9F07FFu, s32Value = -2147481666, s32Mask = -6354945, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "ERCPR"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 9
            new() { Instruction = "ERLENG", Name = "Reciprocal Number of Length", Syntax = "ERLENG P, VF[fs]", Processor = "COP2", BinValue = "10000001110000000000011100111111", BinMask = "11111111111111110000011111111111", u32Value = 0x81C0073Fu, u32Mask = 0xFFFF07FFu, s32Value = -2118121665, s32Mask = -63489, Fields = ["LowerOP", "dest", "ft", "fs", "ERLENG"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 10
            new() { Instruction = "ERSADD", Name = "Reciprocal Number", Syntax = "ERSADD P, VF[fs]", Processor = "COP2", BinValue = "10000001110000000000011100111101", BinMask = "11111111111111110000011111111111", u32Value = 0x81C0073Du, u32Mask = 0xFFFF07FFu, s32Value = -2118121667, s32Mask = -63489, Fields = ["LowerOP", "dest", "ft", "fs", "ERSADD"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 11
            new() { Instruction = "ERSQRT", Name = "Reciprocal Number of Square Root", Syntax = "ERSQRT P, VF[fs]fsf", Processor = "COP2", BinValue = "10000000000000000000011110111101", BinMask = "11111111100111110000011111111111", u32Value = 0x800007BDu, u32Mask = 0xFF9F07FFu, s32Value = -2147481667, s32Mask = -6354945, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "ERSQRT"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 12
            new() { Instruction = "ESADD", Name = "Sum of Square Numbers", Syntax = "ESADD P, VF[fs]", Processor = "COP2", BinValue = "10000001110000000000011100111100", BinMask = "11111111111111110000011111111111", u32Value = 0x81C0073Cu, u32Mask = 0xFFFF07FFu, s32Value = -2118121668, s32Mask = -63489, Fields = ["LowerOP", "dest", "ft", "fs", "ESADD"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 13
            new() { Instruction = "ESIN", Name = "Sine", Syntax = "ESIN P, VF[fs]fsf", Processor = "COP2", BinValue = "10000000000000000000011111111100", BinMask = "11111111100111110000011111111111", u32Value = 0x800007FCu, u32Mask = 0xFF9F07FFu, s32Value = -2147481604, s32Mask = -6354945, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "ESIN"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 14
            new() { Instruction = "ESQRT", Name = "Square Root", Syntax = "ESQRT P, VF[fs]fsf", Processor = "COP2", BinValue = "10000000000000000000011110111100", BinMask = "11111111100111110000011111111111", u32Value = 0x800007BCu, u32Mask = 0xFF9F07FFu, s32Value = -2147481668, s32Mask = -6354945, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "ESQRT"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 15
            new() { Instruction = "ESUM", Name = "Sum of Each Field", Syntax = "ESUM P, VF[fs]", Processor = "COP2", BinValue = "10000001111000000000011101111110", BinMask = "11111111111111110000011111111111", u32Value = 0x81E0077Eu, u32Mask = 0xFFFF07FFu, s32Value = -2116024450, s32Mask = -63489, Fields = ["LowerOP", "dest", "ft", "fs", "ESUM"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 16
            new() { Instruction = "FCAND", Name = "Test Clipping Flag", Syntax = "FCAND VI01, Imm24", Processor = "COP2", BinValue = "00100100000000000000000000000000", BinMask = "11111111000000000000000000000000", u32Value = 0x24000000u, u32Mask = 0xFF000000u, s32Value = 603979776, s32Mask = -16777216, Fields = ["FCAND", "Imm24"], FieldSize = [8, 24] },
            // Instruction 17
            new() { Instruction = "FCEQ", Name = "Test Clipping Flag", Syntax = "FCEQ VI01, Imm24", Processor = "COP2", BinValue = "00100000000000000000000000000000", BinMask = "11111111000000000000000000000000", u32Value = 0x20000000u, u32Mask = 0xFF000000u, s32Value = 536870912, s32Mask = -16777216, Fields = ["FCEQ", "Imm24"], FieldSize = [8, 24] },
            // Instruction 18
            new() { Instruction = "FCGET", Name = "Get Clipping Flag", Syntax = "FCGET VI[it]", Processor = "COP2", BinValue = "00111000000000000000000000000000", BinMask = "11111111111000001111111111111111", u32Value = 0x38000000u, u32Mask = 0xFFE0FFFFu, s32Value = 939524096, s32Mask = -2031617, Fields = ["FCGET", "-", "it", "-", "FCGET"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 19
            new() { Instruction = "FCOR", Name = "Test Clipping Flag", Syntax = "FCOR VI01, Imm24", Processor = "COP2", BinValue = "00100110000000000000000000000000", BinMask = "11111111000000000000000000000000", u32Value = 0x26000000u, u32Mask = 0xFF000000u, s32Value = 637534208, s32Mask = -16777216, Fields = ["FCOR", "Imm24"], FieldSize = [8, 24] },
            // Instruction 20
            new() { Instruction = "FCSET", Name = "Setting Clipping Flag", Syntax = "FCSET Imm24", Processor = "COP2", BinValue = "00100010000000000000000000000000", BinMask = "11111111000000000000000000000000", u32Value = 0x22000000u, u32Mask = 0xFF000000u, s32Value = 570425344, s32Mask = -16777216, Fields = ["FCSET", "Imm24"], FieldSize = [8, 24] },
            // Instruction 21
            new() { Instruction = "FMAND", Name = "Test MAC Flag Check", Syntax = "FMAND VI[it], VI[is]", Processor = "COP2", BinValue = "00110100000000000000000000000000", BinMask = "11111111111000000000011111111111", u32Value = 0x34000000u, u32Mask = 0xFFE007FFu, s32Value = 872415232, s32Mask = -2095105, Fields = ["FMAND", "-", "it", "is", "FMAND"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 22
            new() { Instruction = "FMEQ", Name = "Test MAC Flag Check", Syntax = "FMEQ VI[it], VI[is]", Processor = "COP2", BinValue = "00110000000000000000000000000000", BinMask = "11111111111000000000011111111111", u32Value = 0x30000000u, u32Mask = 0xFFE007FFu, s32Value = 805306368, s32Mask = -2095105, Fields = ["FMEQ", "-", "it", "is", "FMEQ"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 23
            new() { Instruction = "FMOR", Name = "Test MAC Flag Check", Syntax = "FMOR VI[it], VI[is]", Processor = "COP2", BinValue = "00110110000000000000000000000000", BinMask = "11111111111000000000011111111111", u32Value = 0x36000000u, u32Mask = 0xFFE007FFu, s32Value = 905969664, s32Mask = -2095105, Fields = ["FMOR", "-", "it", "is", "FMOR"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 24
            new() { Instruction = "FSAND", Name = "Test Status Flag Check", Syntax = "FSAND VI[it], Imm12", Processor = "COP2", BinValue = "00101100000000000000000000000000", BinMask = "11111111110000001111100000000000", u32Value = 0x2C000000u, u32Mask = 0xFFC0F800u, s32Value = 738197504, s32Mask = -4130816, Fields = ["FSAND", "-", "Imm12_HI", "it", "-", "Imm12_LO"], FieldSize = [7, 3, 1, 5, 5, 11] },
            // Instruction 25
            new() { Instruction = "FSEQ", Name = "Test Status Flag Check", Syntax = "FSEQ VI[it], Imm12", Processor = "COP2", BinValue = "00101000000000000000000000000000", BinMask = "11111111110000001111100000000000", u32Value = 0x28000000u, u32Mask = 0xFFC0F800u, s32Value = 671088640, s32Mask = -4130816, Fields = ["FSEQ", "-", "Imm12_HI", "it", "-", "Imm12_LO"], FieldSize = [7, 3, 1, 5, 5, 11] },
            // Instruction 26
            new() { Instruction = "FSOR", Name = "Test Status Flag", Syntax = "FSOR VI[it], Imm12", Processor = "COP2", BinValue = "00101110000000000000000000000000", BinMask = "11111111110000001111100000000000", u32Value = 0x2E000000u, u32Mask = 0xFFC0F800u, s32Value = 771751936, s32Mask = -4130816, Fields = ["FSOR", "-", "Imm12_HI", "it", "-", "Imm12_LO"], FieldSize = [7, 3, 1, 5, 5, 11] },
            // Instruction 27
            new() { Instruction = "FSSET", Name = "Set Sticky Flags", Syntax = "FSSET Imm12", Processor = "COP2", BinValue = "00101010000000000000000000000000", BinMask = "11111111110111111111100000111111", u32Value = 0x2A000000u, u32Mask = 0xFFDFF83Fu, s32Value = 704643072, s32Mask = -2099137, Fields = ["FSSET", "Imm6_HI", "-", "Imm6_LO", "FSSET"], FieldSize = [10, 1, 10, 5, 6] },
            // Instruction 28
            new() { Instruction = "IADD", Name = "ADD Integer", Syntax = "IADD VI[id], VI[is], VI[it]", Processor = "COP2", BinValue = "10000000000000000000000000110000", BinMask = "11111111111000000000000000111111", u32Value = 0x80000030u, u32Mask = 0xFFE0003Fu, s32Value = -2147483600, s32Mask = -2097089, Fields = ["LowerOP", "dest", "it", "is", "id", "IADD"], FieldSize = [7, 4, 5, 5, 5, 6] },
            // Instruction 29
            new() { Instruction = "IADDI", Name = "Add Immediate Value Integer", Syntax = "IADDI VI[it], VI[is], Imm5", Processor = "COP2", BinValue = "10000000000000000000000000110010", BinMask = "11111111111000000000000000111111", u32Value = 0x80000032u, u32Mask = 0xFFE0003Fu, s32Value = -2147483598, s32Mask = -2097089, Fields = ["LowerOP", "dest", "it", "is", "Imm5", "IADDI"], FieldSize = [7, 4, 5, 5, 5, 6] },
            // Instruction 30
            new() { Instruction = "IADDIU", Name = "Add Immediate Integer", Syntax = "IADDIU VI[it], VI[is], Imm15", Processor = "COP2", BinValue = "00010000000000000000000000000000", BinMask = "11111110000000000000000000000000", u32Value = 0x10000000u, u32Mask = 0xFE000000u, s32Value = 268435456, s32Mask = -33554432, Fields = ["IADDIU", "Imm15_HI", "it", "is", "Imm15_LO"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 31
            new() { Instruction = "IAND", Name = "Logical Product", Syntax = "IAND VI[id], VI[is], VI[it]", Processor = "COP2", BinValue = "10000000000000000000000000110100", BinMask = "11111111111000000000000000111111", u32Value = 0x80000034u, u32Mask = 0xFFE0003Fu, s32Value = -2147483596, s32Mask = -2097089, Fields = ["LowerOP", "dest", "it", "is", "id", "IAND"], FieldSize = [7, 4, 5, 5, 5, 6] },
            // Instruction 32
            new() { Instruction = "IBEQ", Name = "Conditional Branch", Syntax = "IBEQ VI[it], VI[is], Imm11", Processor = "COP2", BinValue = "01010000000000000000000000000000", BinMask = "11111111111000000000000000000000", u32Value = 0x50000000u, u32Mask = 0xFFE00000u, s32Value = 1342177280, s32Mask = -2097152, Fields = ["IBEQ", "-", "it", "is", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 33
            new() { Instruction = "IBGEZ", Name = "Conditional Branch", Syntax = "IBGEZ VI[is], Imm11", Processor = "COP2", BinValue = "01011110000000000000000000000000", BinMask = "11111111111111110000000000000000", u32Value = 0x5E000000u, u32Mask = 0xFFFF0000u, s32Value = 1577058304, s32Mask = -65536, Fields = ["IBGEZ", "-", "-", "is", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 34
            new() { Instruction = "IBGTZ", Name = "Conditional Branch", Syntax = "IBGTZ VI[is], Imm11", Processor = "COP2", BinValue = "01011010000000000000000000000000", BinMask = "11111111111111110000000000000000", u32Value = 0x5A000000u, u32Mask = 0xFFFF0000u, s32Value = 1509949440, s32Mask = -65536, Fields = ["IBGTZ", "-", "-", "is", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 35
            new() { Instruction = "IBLEZ", Name = "Conditional Branch", Syntax = "IBLEZ VI[is], Imm11", Processor = "COP2", BinValue = "01011100000000000000000000000000", BinMask = "11111111111111110000000000000000", u32Value = 0x5C000000u, u32Mask = 0xFFFF0000u, s32Value = 1543503872, s32Mask = -65536, Fields = ["IBLEZ", "-", "-", "is", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 36
            new() { Instruction = "IBLTZ", Name = "Conditional Branch", Syntax = "IBLTZ VI[is], Imm11", Processor = "COP2", BinValue = "01011000000000000000000000000000", BinMask = "11111111111111110000000000000000", u32Value = 0x58000000u, u32Mask = 0xFFFF0000u, s32Value = 1476395008, s32Mask = -65536, Fields = ["IBLTZ", "-", "-", "is", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 37
            new() { Instruction = "IBNE", Name = "Conditional Branch", Syntax = "IBNE VI[it], VI[is], Imm11", Processor = "COP2", BinValue = "01010010000000000000000000000000", BinMask = "11111111111000000000000000000000", u32Value = 0x52000000u, u32Mask = 0xFFE00000u, s32Value = 1375731712, s32Mask = -2097152, Fields = ["IBNE", "-", "it", "is", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 38
            new() { Instruction = "ILW", Name = "Integer Load with Offset Specification", Syntax = "ILW.dest VI[it], Imm11(VI[is])dest", Processor = "COP2", BinValue = "00001000000000000000000000000000", BinMask = "11111110000000000000000000000000", u32Value = 0x08000000u, u32Mask = 0xFE000000u, s32Value = 134217728, s32Mask = -33554432, Fields = ["ILW", "dest", "it", "is", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 39
            new() { Instruction = "ILWR", Name = "Integer Load", Syntax = "ILWR.dest VI[it], (VI[is])dest", Processor = "COP2", BinValue = "10000000000000000000001111111110", BinMask = "11111110000000000000011111111111", u32Value = 0x800003FEu, u32Mask = 0xFE0007FFu, s32Value = -2147482626, s32Mask = -33552385, Fields = ["LowerOP", "dest", "it", "is", "ILWR"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 40
            new() { Instruction = "IOR", Name = "Logical Sum", Syntax = "IOR VI[id], VI[is], VI[it]", Processor = "COP2", BinValue = "10000000000000000000000000110101", BinMask = "11111111111000000000000000111111", u32Value = 0x80000035u, u32Mask = 0xFFE0003Fu, s32Value = -2147483595, s32Mask = -2097089, Fields = ["LowerOP", "dest", "it", "is", "id", "IOR"], FieldSize = [7, 4, 5, 5, 5, 6] },
            // Instruction 41
            new() { Instruction = "ISUB", Name = "Integer Subtract", Syntax = "ISUB VI[id], VI[is], VI[it]", Processor = "COP2", BinValue = "10000000000000000000000000110001", BinMask = "11111111111000000000000000111111", u32Value = 0x80000031u, u32Mask = 0xFFE0003Fu, s32Value = -2147483599, s32Mask = -2097089, Fields = ["LowerOP", "dest", "it", "is", "id", "ISUB"], FieldSize = [7, 4, 5, 5, 5, 6] },
            // Instruction 42
            new() { Instruction = "ISUBIU", Name = "Immediate Value Integer Subtract", Syntax = "ISUBIU VI[it], VI[is], Imm15", Processor = "COP2", BinValue = "00010010000000000000000000000000", BinMask = "11111110000000000000000000000000", u32Value = 0x12000000u, u32Mask = 0xFE000000u, s32Value = 301989888, s32Mask = -33554432, Fields = ["ISUBIU", "Imm15_HI", "it", "is", "Imm15_LO"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 43
            new() { Instruction = "ISW", Name = "Integer Store with Offset", Syntax = "ISW.dest VI[it], Imm11(VI[is])dest", Processor = "COP2", BinValue = "00001010000000000000000000000000", BinMask = "11111110000000000000000000000000", u32Value = 0x0A000000u, u32Mask = 0xFE000000u, s32Value = 167772160, s32Mask = -33554432, Fields = ["ISW", "dest", "it", "is", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 44
            new() { Instruction = "ISWR", Name = "Integer Store", Syntax = "ISWR.dest VI[it], (VI[is])dest", Processor = "COP2", BinValue = "10000000000000000000001111111111", BinMask = "11111110000000000000011111111111", u32Value = 0x800003FFu, u32Mask = 0xFE0007FFu, s32Value = -2147482625, s32Mask = -33552385, Fields = ["LowerOP", "dest", "it", "is", "ISWR"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 45
            new() { Instruction = "JALR", Name = "Unconditional Jump with Address Saving", Syntax = "JALR VI[it], VI[is]", Processor = "COP2", BinValue = "01001010000000000000000000000000", BinMask = "11111111111000000000011111111111", u32Value = 0x4A000000u, u32Mask = 0xFFE007FFu, s32Value = 1241513984, s32Mask = -2095105, Fields = ["JALR", "-", "it", "is", "JALR"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 46
            new() { Instruction = "JR", Name = "Unconditional Jump", Syntax = "JR VI[is]", Processor = "COP2", BinValue = "01001000000000000000000000000000", BinMask = "11111111111111110000011111111111", u32Value = 0x48000000u, u32Mask = 0xFFFF07FFu, s32Value = 1207959552, s32Mask = -63489, Fields = ["JR", "-", "-", "is", "JR"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 47
            new() { Instruction = "LQ", Name = "Load Qword", Syntax = "LQ.dest VF[ft]dest, Imm11(VI[is])", Processor = "COP2", BinValue = "00000000000000000000000000000000", BinMask = "11111110000000000000000000000000", u32Value = 0x00000000u, u32Mask = 0xFE000000u, s32Value = 0, s32Mask = -33554432, Fields = ["LQ", "dest", "ft", "is", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 48
            new() { Instruction = "LQD", Name = "Load Qword with Pre-Decrement", Syntax = "LQD.dest VF[ft]dest, (--VI[is])", Processor = "COP2", BinValue = "10000000000000000000001101111110", BinMask = "11111110000000000000011111111111", u32Value = 0x8000037Eu, u32Mask = 0xFE0007FFu, s32Value = -2147482754, s32Mask = -33552385, Fields = ["LowerOP", "dest", "ft", "is", "LQD"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 49
            new() { Instruction = "LQI", Name = "Load with Post-Increment", Syntax = "LQI.dest VF[ft]dest, (VI[is]\u002B\u002B)", Processor = "COP2", BinValue = "10000000000000000000001101111100", BinMask = "11111110000000000000011111111111", u32Value = 0x8000037Cu, u32Mask = 0xFE0007FFu, s32Value = -2147482756, s32Mask = -33552385, Fields = ["LowerOP", "dest", "ft", "is", "LQI"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 50
            new() { Instruction = "MFIR", Name = "Move from Integer Register to Floating-Point Register", Syntax = "MFIR.dest VF[ft]dest, VI[is]", Processor = "COP2", BinValue = "10000000000000000000001111111101", BinMask = "11111110000000000000011111111111", u32Value = 0x800003FDu, u32Mask = 0xFE0007FFu, s32Value = -2147482627, s32Mask = -33552385, Fields = ["LowerOP", "dest", "ft", "is", "MFIR"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 51
            new() { Instruction = "MFP", Name = "Move from P Register to Floating-Point Register", Syntax = "MFP.dest VF[ft]dest, P", Processor = "COP2", BinValue = "10000000000000000000011001111100", BinMask = "11111110000000001111111111111111", u32Value = 0x8000067Cu, u32Mask = 0xFE00FFFFu, s32Value = -2147481988, s32Mask = -33488897, Fields = ["LowerOP", "dest", "ft", "fs", "MFP"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 52
            new() { Instruction = "MOVE", Name = "Transfer between Floating-Point Registers", Syntax = "MOVE.dest VF[ft]dest, VF[fs]dest", Processor = "COP2", BinValue = "10000000000000000000001100111100", BinMask = "11111110000000000000011111111111", u32Value = 0x8000033Cu, u32Mask = 0xFE0007FFu, s32Value = -2147482820, s32Mask = -33552385, Fields = ["LowerOP", "dest", "ft", "fs", "MOVE"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 53
            new() { Instruction = "MR32", Name = "Move with Rotate", Syntax = "MR32.dest VF[ft]dest, VF[fs]dest", Processor = "COP2", BinValue = "10000000000000000000001100111101", BinMask = "11111110000000000000011111111111", u32Value = 0x8000033Du, u32Mask = 0xFE0007FFu, s32Value = -2147482819, s32Mask = -33552385, Fields = ["LowerOP", "dest", "ft", "fs", "MR32"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 54
            new() { Instruction = "MTIR", Name = "Move from Floating-Point Register to Integer Register", Syntax = "MTIR VI[it], VF[fs]fsf", Processor = "COP2", BinValue = "10000000000000000000001111111100", BinMask = "11111111100000000000011111111111", u32Value = 0x800003FCu, u32Mask = 0xFF8007FFu, s32Value = -2147482628, s32Mask = -8386561, Fields = ["LowerOP", "ftf", "fsf", "it", "fs", "MTIR"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 55
            new() { Instruction = "RGET", Name = "Get Random Number", Syntax = "RGET.dest VF[ft]dest, R", Processor = "COP2", BinValue = "10000000000000000000010000111101", BinMask = "11111110000000001111111111111111", u32Value = 0x8000043Du, u32Mask = 0xFE00FFFFu, s32Value = -2147482563, s32Mask = -33488897, Fields = ["LowerOP", "dest", "ft", "fs", "RGET"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 56
            new() { Instruction = "RINIT", Name = "Random Number Intialize", Syntax = "RINIT R, VF[fs]fsf", Processor = "COP2", BinValue = "10000000000000000000010000111110", BinMask = "11111111100111110000011111111111", u32Value = 0x8000043Eu, u32Mask = 0xFF9F07FFu, s32Value = -2147482562, s32Mask = -6354945, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "RINIT"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 57
            new() { Instruction = "RNEXT", Name = "Next Random Number", Syntax = "RNEXT.dest VF[ft]dest, R", Processor = "COP2", BinValue = "10000000000000000000010000111100", BinMask = "11111110000000001111111111111111", u32Value = 0x8000043Cu, u32Mask = 0xFE00FFFFu, s32Value = -2147482564, s32Mask = -33488897, Fields = ["LowerOP", "dest", "ft", "fs", "RNEXT"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 58
            new() { Instruction = "RSQRT", Name = "Square Root Division", Syntax = "RSQRT Q, VF[fs]fsf, VF[ft]ftf", Processor = "COP2", BinValue = "10000000000000000000001110111110", BinMask = "11111110000000000000011111111111", u32Value = 0x800003BEu, u32Mask = 0xFE0007FFu, s32Value = -2147482690, s32Mask = -33552385, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "RSQRT"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 59
            new() { Instruction = "RXOR", Name = "Random Number Set", Syntax = "RXOR R, VF[fs]fsf", Processor = "COP2", BinValue = "10000000000000000000010000111111", BinMask = "11111111100111110000011111111111", u32Value = 0x8000043Fu, u32Mask = 0xFF9F07FFu, s32Value = -2147482561, s32Mask = -6354945, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "RXOR"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 60
            new() { Instruction = "SQ", Name = "Store Qword with Offset", Syntax = "SQ.dest VF[fs]dest, Imm11(VI[it])", Processor = "COP2", BinValue = "00000010000000000000000000000000", BinMask = "11111110000000000000000000000000", u32Value = 0x02000000u, u32Mask = 0xFE000000u, s32Value = 33554432, s32Mask = -33554432, Fields = ["SQ", "dest", "it", "fs", "Imm11"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 61
            new() { Instruction = "SQD", Name = "Store Q word with Pre-Decrement", Syntax = "SQD.dest VF[fs]dest, (--VI[it])", Processor = "COP2", BinValue = "10000000000000000000001101111111", BinMask = "11111110000000000000011111111111", u32Value = 0x8000037Fu, u32Mask = 0xFE0007FFu, s32Value = -2147482753, s32Mask = -33552385, Fields = ["LowerOP", "dest", "it", "fs", "SQD"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 62
            new() { Instruction = "SQI", Name = "Store with Post-Increment", Syntax = "SQI.dest VF[fs]dest, (VI[it]\u002B\u002B)", Processor = "COP2", BinValue = "10000000000000000000001101111101", BinMask = "11111110000000000000011111111111", u32Value = 0x8000037Du, u32Mask = 0xFE0007FFu, s32Value = -2147482755, s32Mask = -33552385, Fields = ["LowerOP", "dest", "it", "fs", "SQI"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 63
            new() { Instruction = "SQRT", Name = "Square Root", Syntax = "SQRT Q, VF[ft]ftf", Processor = "COP2", BinValue = "10000000000000000000001110111101", BinMask = "11111110011000001111111111111111", u32Value = 0x800003BDu, u32Mask = 0xFE60FFFFu, s32Value = -2147482691, s32Mask = -27197441, Fields = ["LowerOP", "ftf", "fsf", "ft", "fs", "SQRT"], FieldSize = [7, 2, 2, 5, 5, 11] },
            // Instruction 64
            new() { Instruction = "WAITP", Name = "P Register Syncronize", Syntax = "WAITP", Processor = "COP2", BinValue = "10000000000000000000011110111111", BinMask = "11111111111111111111111111111111", u32Value = 0x800007BFu, u32Mask = 0xFFFFFFFFu, s32Value = -2147481665, s32Mask = -1, Fields = ["LowerOP", "dest", "ft", "fs", "WAITP"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 65
            new() { Instruction = "WAITQ", Name = "Q Register Syncronize", Syntax = "WAITQ", Processor = "COP2", BinValue = "10000000000000000000001110111111", BinMask = "11111111111111111111111111111111", u32Value = 0x800003BFu, u32Mask = 0xFFFFFFFFu, s32Value = -2147482689, s32Mask = -1, Fields = ["LowerOP", "dest", "ft", "fs", "WAITQ"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 66
            new() { Instruction = "XGKICK", Name = "GIF Control", Syntax = "XGKICK VI[is]", Processor = "COP2", BinValue = "10000000000000000000011011111100", BinMask = "11111111111111110000011111111111", u32Value = 0x800006FCu, u32Mask = 0xFFFF07FFu, s32Value = -2147481860, s32Mask = -63489, Fields = ["LowerOP", "dest", "ft", "is", "XGKICK"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 67
            new() { Instruction = "XITOP", Name = "VIF Control", Syntax = "XITOP VI[it]", Processor = "COP2", BinValue = "10000000000000000000011010111101", BinMask = "11111111111000001111111111111111", u32Value = 0x800006BDu, u32Mask = 0xFFE0FFFFu, s32Value = -2147481923, s32Mask = -2031617, Fields = ["LowerOP", "dest", "it", "is", "XITOP"], FieldSize = [7, 4, 5, 5, 11] },
            // Instruction 68
            new() { Instruction = "XTOP", Name = "VIF Control", Syntax = "XTOP VI[it]", Processor = "COP2", BinValue = "10000000000000000000011010111100", BinMask = "11111111111000001111111111111111", u32Value = 0x800006BCu, u32Mask = 0xFFE0FFFFu, s32Value = -2147481924, s32Mask = -2031617, Fields = ["LowerOP", "dest", "it", "is", "XTOP"], FieldSize = [7, 4, 5, 5, 11] },
        ];

        public static readonly AssemblyStruct[] Instructions = MasterInstructionsTemplate;
    }
}
