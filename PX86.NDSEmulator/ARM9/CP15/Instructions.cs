namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
    {
        private static int _ASM_MCR(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            if (instruction.Rs != 15)
            {
                uint oldStatus = *arm9.CPSR;
                arm9.SetStatus((oldStatus & ~(31u | T)) | 0x1Bu | I);
                *arm9.SPSR = oldStatus;
                arm9.GPr[LR].u32 = arm9.runState->Address;
                arm9.runState->Address = arm9.VectorBase + 4;
                return 0;
            }
            if ((instruction.Raw32 & 0x00E00000) != 0) return -2;
            uint value = arm9.GPr[instruction.Rd].u32;
            int register = (instruction.Rn << 8) | (instruction.Rm << 4) | (int)((instruction.Raw32 >> 5) & 7);
            switch (register)
            {
                case 0x100:
                    if ((value & 0x80) != 0) return -2;
                    uint previous = arm9.CP15Control;
                    arm9.CP15Control = (value & 0x000FF085u) | 0x78u;
                    if (((previous ^ arm9.CP15Control) & 0xF0000) != 0)
                        arm9.tlb.MapTCM(arm9.CP15Control, arm9.CP15DTCM, arm9.CP15ITCM);
                    return 0;
                case 0x200: arm9.CP15DataCache = value & 0xFF; return 0;
                case 0x201: arm9.CP15InstructionCache = value & 0xFF; return 0;
                case 0x300: arm9.CP15WriteBuffer = value & 0xFF; return 0;
                case 0x502: arm9.CP15DataPermissions = value; return 0;
                case 0x503: arm9.CP15InstructionPermissions = value; return 0;
                case 0x600: case 0x610: case 0x620: case 0x630:
                case 0x640: case 0x650: case 0x660: case 0x670:
                    arm9.CP15Regions[instruction.Rm] = value;
                    return 0;
                case 0x704: case 0x782: arm9.Halted = true; return 0;
                // Guest caches are coherent in this interpreter. Maintenance does not alter memory contents.
                case 0x750: case 0x751: case 0x752: case 0x760: case 0x761: case 0x762:
                case 0x7A1: case 0x7A2: case 0x7A4: case 0x7E1: case 0x7E2: return 0;
                case 0x900: arm9.CP15DataLockdown = value; return 0;
                case 0x901: arm9.CP15InstructionLockdown = value; return 0;
                case 0x910:
                case 0x911:
                    uint exponent = (value >> 1) & 31;
                    if (exponent < 3 || exponent > 23) return -2;
                    if (register == 0x910)
                    {
                        value &= 0xFFFFF03E;
                        if (arm9.CP15DTCM == value) return 0;
                        arm9.CP15DTCM = value;
                        if ((arm9.CP15Control & 0x10000) == 0) return 0;
                    }
                    else
                    {
                        value &= 0x3E;
                        if (arm9.CP15ITCM == value) return 0;
                        arm9.CP15ITCM = value;
                        if ((arm9.CP15Control & 0x40000) == 0) return 0;
                    }
                    arm9.tlb.MapTCM(arm9.CP15Control, arm9.CP15DTCM, arm9.CP15ITCM);
                    return 0;
                default: return -2;
            }
        }

        private static int _ASM_MRC(ARM9 arm9, ref ARM946ES.ICacheEntry instruction)
        {
            if (instruction.Rs != 15)
            {
                uint oldStatus = *arm9.CPSR;
                arm9.SetStatus((oldStatus & ~(31u | T)) | 0x1Bu | I);
                *arm9.SPSR = oldStatus;
                arm9.GPr[LR].u32 = arm9.runState->Address;
                arm9.runState->Address = arm9.VectorBase + 4;
                return 0;
            }
            if ((instruction.Raw32 & 0x00E00000) != 0) return -2;
            int register = (instruction.Rn << 8) | (instruction.Rm << 4) | (int)((instruction.Raw32 >> 5) & 7);
            uint value;
            switch (register)
            {
                case 0x000: value = 0x41059461; break;
                case 0x001: value = 0x0F0D2112; break;
                case 0x002: value = 0x00140180; break;
                case 0x100: value = arm9.CP15Control; break;
                case 0x200: value = arm9.CP15DataCache; break;
                case 0x201: value = arm9.CP15InstructionCache; break;
                case 0x300: value = arm9.CP15WriteBuffer; break;
                case 0x502: value = arm9.CP15DataPermissions; break;
                case 0x503: value = arm9.CP15InstructionPermissions; break;
                case 0x600: case 0x610: case 0x620: case 0x630:
                case 0x640: case 0x650: case 0x660: case 0x670: value = arm9.CP15Regions[instruction.Rm]; break;
                case 0x900: value = arm9.CP15DataLockdown; break;
                case 0x901: value = arm9.CP15InstructionLockdown; break;
                case 0x910: value = arm9.CP15DTCM; break;
                case 0x911: value = arm9.CP15ITCM; break;
                default: return -2;
            }
            if (instruction.Rd == PC) *arm9.CPSR = (*arm9.CPSR & 0x0FFFFFFF) | (value & 0xF0000000);
            else arm9.GPr[instruction.Rd].u32 = value;
            return 0;
        }
    }
}
