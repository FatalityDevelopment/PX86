using System;

namespace PX86.SNESEmulator.GSU
{
    public sealed unsafe partial class GSUProcessor
    {
        private static int _ASM_ADC(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            int operand = (cpu.status & FlagALT2) != 0 ? index : cpu.GPr[index].u16;
            int sum = source + operand + (cpu.GetFlag(FlagC) ? 1 : 0);
            cpu.SetFlag(FlagV, ((~(source ^ operand) & (source ^ sum)) & 0x8000) != 0);
            cpu.SetFlag(FlagC, sum > 0xFFFF);
            cpu.WriteR(cpu.dst, sum);
            cpu.SetNZ(sum);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_ADD(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            int operand = (cpu.status & FlagALT2) != 0 ? index : cpu.GPr[index].u16;
            int sum = source + operand;
            cpu.SetFlag(FlagV, ((~(source ^ operand) & (source ^ sum)) & 0x8000) != 0);
            cpu.SetFlag(FlagC, sum > 0xFFFF);
            cpu.WriteR(cpu.dst, sum);
            cpu.SetNZ(sum);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_ALT1(GSUProcessor cpu, byte opcode)
        {
            cpu.status |= FlagALT1;
            cpu.status &= unchecked((ushort)~FlagB);
            return 0;
        }

        private static int _ASM_ALT2(GSUProcessor cpu, byte opcode)
        {
            cpu.status |= FlagALT2;
            cpu.status &= unchecked((ushort)~FlagB);
            return 0;
        }

        private static int _ASM_ALT3(GSUProcessor cpu, byte opcode)
        {
            cpu.status |= FlagALT1 | FlagALT2;
            cpu.status &= unchecked((ushort)~FlagB);
            return 0;
        }

        private static int _ASM_AND(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int operand = (cpu.status & FlagALT2) != 0 ? index : cpu.GPr[index].u16;
            int result = cpu.GPr[cpu.src].u16 & operand;
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_ASR(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            cpu.SetFlag(FlagC, (source & 1) != 0);
            int result = ((short)source >> 1);
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_BCC(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (!cpu.GetFlag(FlagC))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BCS(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (cpu.GetFlag(FlagC))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BEQ(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (cpu.GetFlag(FlagZ))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BGE(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (cpu.GetFlag(FlagS) == cpu.GetFlag(FlagV))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BIC(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int operand = (cpu.status & FlagALT2) != 0 ? index : cpu.GPr[index].u16;
            int result = cpu.GPr[cpu.src].u16 & ~operand;
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_BLT(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (cpu.GetFlag(FlagS) != cpu.GetFlag(FlagV))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BMI(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (cpu.GetFlag(FlagS))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BNE(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (!cpu.GetFlag(FlagZ))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BPL(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (!cpu.GetFlag(FlagS))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BRA(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BVC(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (!cpu.GetFlag(FlagV))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_BVS(GSUProcessor cpu, byte opcode)
        {
            int displacement = (sbyte)cpu.Pipe();
            if (cpu.GetFlag(FlagV))
                cpu.WriteR(15, cpu.GPr[15].u16 + displacement);

            // Branches preserve ALT and register prefixes for the delay slot.
            return 0;
        }

        private static int _ASM_CACHE(GSUProcessor cpu, byte opcode)
        {
            ushort newBase = (ushort)(cpu.GPr[15].u16 & 0xFFF0);
            if (cpu.cacheBase != newBase)
            {
                cpu.cacheBase = newBase;
                Array.Clear(cpu.cacheValid);
            }

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_CMODE(GSUProcessor cpu, byte opcode)
        {
            cpu.FlushPixelCache();
            cpu.plotOptions = (byte)cpu.GPr[cpu.src].u16;

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_CMP(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            int operand = cpu.GPr[index].u16;
            int difference = source - operand;
            cpu.SetFlag(FlagV, (((source ^ operand) & (source ^ difference)) & 0x8000) != 0);
            cpu.SetFlag(FlagC, difference >= 0);
            cpu.SetNZ(difference);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_COLOR(GSUProcessor cpu, byte opcode)
        {
            cpu.color = cpu.ResolveColor((byte)cpu.GPr[cpu.src].u16);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_DEC(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.WriteR(index, cpu.GPr[index].u16 - 1);
            cpu.SetNZ(cpu.GPr[index].u16);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_DIV2(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            cpu.SetFlag(FlagC, (source & 1) != 0);
            int result = ((short)source >> 1) + (source == 0xFFFF ? 1 : 0);
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_FMULT(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            int product = (short)source * (short)cpu.GPr[6].u16;
            cpu.WriteR(cpu.dst, product >> 16);
            cpu.SetFlag(FlagC, (product & 0x8000) != 0);
            cpu.SetNZ(product >> 16);

            cpu.Step((cpu.config & 0x20) != 0 ? (cpu.clockSelect != 0 ? 3 : 6) : (cpu.clockSelect != 0 ? 7 : 14));

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_FROM(GSUProcessor cpu, byte opcode)
        {
            cpu.src = opcode & 15;
            return 0;
        }

        private static int _ASM_GETB(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            cpu.SyncROM();
            int result = cpu.romBuffer;
            cpu.WriteR(cpu.dst, result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_GETBH(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            cpu.SyncROM();
            int result = (cpu.romBuffer << 8) | (source & 0xFF);
            cpu.WriteR(cpu.dst, result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_GETBL(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            cpu.SyncROM();
            int result = (source & 0xFF00) | cpu.romBuffer;
            cpu.WriteR(cpu.dst, result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_GETBS(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            cpu.SyncROM();
            int result = (sbyte)cpu.romBuffer;
            cpu.WriteR(cpu.dst, result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_GETC(GSUProcessor cpu, byte opcode)
        {
            cpu.SyncROM();
            cpu.color = cpu.ResolveColor(cpu.romBuffer);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_HIB(GSUProcessor cpu, byte opcode)
        {
            int result = cpu.GPr[cpu.src].u16 >> 8;
            cpu.WriteR(cpu.dst, result);
            cpu.SetFlag(FlagS, (result & 0x80) != 0);
            cpu.SetFlag(FlagZ, result == 0);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_IBT(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.WriteR(index, (sbyte)cpu.Pipe());

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_INC(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.WriteR(index, cpu.GPr[index].u16 + 1);
            cpu.SetNZ(cpu.GPr[index].u16);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_IWT(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int address = cpu.Pipe();
            address |= cpu.Pipe() << 8;
            cpu.WriteR(index, address);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_JMP(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.WriteR(15, cpu.GPr[index].u16);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LDB(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.lastRAMAddress = cpu.GPr[index].u16;
            cpu.SyncRAM();
            cpu.bus.Read_GSU(cpu, 0x700000u | ((uint)cpu.ramBank << 16) | cpu.lastRAMAddress, TMP, 8);
            int result = cpu.GPr[TMP].u16;
            cpu.WriteR(cpu.dst, result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LDW(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.lastRAMAddress = cpu.GPr[index].u16;
            cpu.SyncRAM();
            cpu.bus.Read_GSU(cpu, 0x700000u | ((uint)cpu.ramBank << 16) | cpu.lastRAMAddress, TMP, 16);
            int result = cpu.GPr[TMP].u16;
            cpu.WriteR(cpu.dst, result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LINK(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.WriteR(11, cpu.GPr[15].u16 + index);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LJMP(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            cpu.programBank = (byte)(cpu.GPr[index].u16 & 0x7F);
            cpu.cacheBase = (ushort)(source & 0xFFF0);
            Array.Clear(cpu.cacheValid);
            cpu.WriteR(15, source);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LM(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int address = cpu.Pipe();
            address |= cpu.Pipe() << 8;
            cpu.lastRAMAddress = (ushort)address;
            cpu.SyncRAM();
            cpu.bus.Read_GSU(cpu, 0x700000u | ((uint)cpu.ramBank << 16) | cpu.lastRAMAddress, TMP, 16);
            cpu.WriteR(index, cpu.GPr[TMP].u16);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LMS(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.lastRAMAddress = (ushort)(cpu.Pipe() << 1);
            cpu.SyncRAM();
            cpu.bus.Read_GSU(cpu, 0x700000u | ((uint)cpu.ramBank << 16) | cpu.lastRAMAddress, TMP, 16);
            cpu.WriteR(index, cpu.GPr[TMP].u16);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LMULT(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            int product = (short)source * (short)cpu.GPr[6].u16;
            // LMULT writes the low word to R4 before writing the high word
            // to the selected destination, which may itself be R4.
            cpu.WriteR(4, product);
            cpu.WriteR(cpu.dst, product >> 16);
            cpu.SetFlag(FlagC, (product & 0x8000) != 0);
            cpu.SetNZ(product >> 16);
            cpu.Step((cpu.config & 0x20) != 0 ? (cpu.clockSelect != 0 ? 3 : 6) : (cpu.clockSelect != 0 ? 7 : 14));

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LOB(GSUProcessor cpu, byte opcode)
        {
            int result = cpu.GPr[cpu.src].u16 & 0xFF;
            cpu.WriteR(cpu.dst, result);
            cpu.SetFlag(FlagS, (result & 0x80) != 0);
            cpu.SetFlag(FlagZ, result == 0);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LOOP(GSUProcessor cpu, byte opcode)
        {
            cpu.WriteR(12, cpu.GPr[12].u16 - 1);
            cpu.SetNZ(cpu.GPr[12].u16);
            if (cpu.GPr[12].u16 != 0)
                cpu.WriteR(15, cpu.GPr[13].u16);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_LSR(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            cpu.SetFlag(FlagC, (source & 1) != 0);
            int result = source >> 1;
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_MERGE(GSUProcessor cpu, byte opcode)
        {
            int result = (cpu.GPr[7].u16 & 0xFF00) | (cpu.GPr[8].u16 >> 8);
            cpu.WriteR(cpu.dst, result);
            cpu.SetFlag(FlagV, (result & 0xC0C0) != 0);
            cpu.SetFlag(FlagS, (result & 0x8080) != 0);
            cpu.SetFlag(FlagC, (result & 0xE0E0) != 0);
            cpu.SetFlag(FlagZ, (result & 0xF0F0) != 0);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_MOVE(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.WriteR(index, cpu.GPr[cpu.src].u16);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_MOVES(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int result = cpu.GPr[index].u16;
            cpu.SetFlag(FlagV, (result & 0x80) != 0);
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_MULT(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            int operand = (cpu.status & FlagALT2) != 0 ? index : cpu.GPr[index].u16;
            int result = (sbyte)source * (sbyte)operand;
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);
            if ((cpu.config & 0x20) == 0)
                cpu.Step(cpu.clockSelect != 0 ? 1 : 2);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_NOP(GSUProcessor cpu, byte opcode)
        {


            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_NOT(GSUProcessor cpu, byte opcode)
        {
            int result = ~cpu.GPr[cpu.src].u16;
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_OR(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int operand = (cpu.status & FlagALT2) != 0 ? index : cpu.GPr[index].u16;
            int result = cpu.GPr[cpu.src].u16 | operand;
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_PLOT(GSUProcessor cpu, byte opcode)
        {
            cpu.PlotPixel();
            cpu.GPr[1].u16++;

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_RAMB(GSUProcessor cpu, byte opcode)
        {
            // Complete pending writes against their original RAM bank before switching.
            cpu.SyncRAM();
            cpu.ramBank = (byte)(cpu.GPr[cpu.src].u16 & 1);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_ROL(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            int result = (source << 1) | (cpu.GetFlag(FlagC) ? 1 : 0);
            cpu.SetFlag(FlagC, (source & 0x8000) != 0);
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_ROMB(GSUProcessor cpu, byte opcode)
        {
            cpu.SyncROM();
            cpu.romBank = (byte)(cpu.GPr[cpu.src].u16 & 0x7F);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_ROR(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            int result = (source >> 1) | (cpu.GetFlag(FlagC) ? 0x8000 : 0);
            cpu.SetFlag(FlagC, (source & 1) != 0);
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_RPIX(GSUProcessor cpu, byte opcode)
        {
            int result = cpu.ReadPixel();
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_SBC(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            int operand = cpu.GPr[index].u16;
            int difference = source - operand - (cpu.GetFlag(FlagC) ? 0 : 1);
            cpu.SetFlag(FlagV, (((source ^ operand) & (source ^ difference)) & 0x8000) != 0);
            cpu.SetFlag(FlagC, difference >= 0);
            cpu.SetNZ(difference);

            cpu.WriteR(cpu.dst, difference);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_SBK(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            cpu.QueueRAM(cpu.lastRAMAddress, (byte)source);
            cpu.QueueRAM((ushort)(cpu.lastRAMAddress ^ 1), (byte)(source >> 8));

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_SEX(GSUProcessor cpu, byte opcode)
        {
            int result = (sbyte)cpu.GPr[cpu.src].u16;
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_SM(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int address = cpu.Pipe();
            address |= cpu.Pipe() << 8;
            cpu.lastRAMAddress = (ushort)address;
            cpu.QueueRAM(cpu.lastRAMAddress, (byte)cpu.GPr[index].u16);
            cpu.QueueRAM((ushort)(cpu.lastRAMAddress ^ 1), (byte)(cpu.GPr[index].u16 >> 8));

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_SMS(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.lastRAMAddress = (ushort)(cpu.Pipe() << 1);
            cpu.QueueRAM(cpu.lastRAMAddress, (byte)cpu.GPr[index].u16);
            cpu.QueueRAM((ushort)(cpu.lastRAMAddress ^ 1), (byte)(cpu.GPr[index].u16 >> 8));

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_STB(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            cpu.lastRAMAddress = cpu.GPr[index].u16;
            cpu.QueueRAM(cpu.lastRAMAddress, (byte)source);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_STOP(GSUProcessor cpu, byte opcode)
        {
            cpu.FlushPixelCache();
            cpu.SyncRAM();
            if ((cpu.config & 0x80) == 0)
                cpu.SetFlag(FlagIRQ, true);
            cpu.SetFlag(FlagG, false);
            cpu.pipeline = 1;

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_STW(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            cpu.lastRAMAddress = cpu.GPr[index].u16;
            cpu.QueueRAM(cpu.lastRAMAddress, (byte)source);
            cpu.QueueRAM((ushort)(cpu.lastRAMAddress ^ 1), (byte)(source >> 8));

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_SUB(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            int operand = (cpu.status & FlagALT2) != 0 ? index : cpu.GPr[index].u16;
            int difference = source - operand;
            cpu.SetFlag(FlagV, (((source ^ operand) & (source ^ difference)) & 0x8000) != 0);
            cpu.SetFlag(FlagC, difference >= 0);
            cpu.SetNZ(difference);

            cpu.WriteR(cpu.dst, difference);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_SWAP(GSUProcessor cpu, byte opcode)
        {
            int source = cpu.GPr[cpu.src].u16;
            int result = ((source & 0xFF) << 8) | ((source >> 8) & 0xFF);
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_TO(GSUProcessor cpu, byte opcode)
        {
            cpu.dst = opcode & 15;
            return 0;
        }

        private static int _ASM_UMULT(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int source = cpu.GPr[cpu.src].u16;
            int operand = (cpu.status & FlagALT2) != 0 ? index : cpu.GPr[index].u16;
            int result = (source & 255) * (operand & 255);
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);
            if ((cpu.config & 0x20) == 0)
                cpu.Step(cpu.clockSelect != 0 ? 1 : 2);

            cpu.ResetPrefixes();
            return 0;
        }

        private static int _ASM_WITH(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            cpu.src = index;
            cpu.dst = index;
            cpu.SetFlag(FlagB, true);
            return 0;
        }

        private static int _ASM_XOR(GSUProcessor cpu, byte opcode)
        {
            int index = opcode & 15;
            int operand = (cpu.status & FlagALT2) != 0 ? index : cpu.GPr[index].u16;
            int result = cpu.GPr[cpu.src].u16 ^ operand;
            cpu.WriteR(cpu.dst, result);
            cpu.SetNZ(result);

            cpu.ResetPrefixes();
            return 0;
        }

    }
}
