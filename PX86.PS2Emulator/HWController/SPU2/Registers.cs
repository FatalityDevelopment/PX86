using PX86;
using System;
using System.IO;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class SPU2
    {
        // The register interface runs as native code (SPU2x86RegRead.cs).
        public static ushort ReadStatic(uint rmem)
        {
            return (ushort)RegReadX86(rmem);
        }

        public static void WriteStatic(uint rmem, ushort value)
        {
            RegWriteX86(rmem, value);
        }

        public ushort Read(uint memAddr)
        {
            uint mem = memAddr & 0x7FF;

            int coreId = (mem & 0x400) != 0 ? 1 : 0;

            switch (mem)
            {
                case CORE0_TRANSFER_FIFO:
                case CORE1_TRANSFER_FIFO:
                    return ReadTransferFifo(coreId);

                case SPU2_IRQINFO:
                    return (ushort)spdifIrq;

                case CORE0_STATUS:
                case CORE1_STATUS:
                    return REGS16[mem >> 1];

                case CORE0_ENDX:
                case CORE0_ENDX + 2:
                case CORE1_ENDX:
                case CORE1_ENDX + 2:
                    return REGS16[mem >> 1];

                case CORE0_KEY_ON:
                    return (ushort)keyOn0;
                case CORE0_KEY_ON + 2:
                    return (ushort)(keyOn0 >> 16);
                case CORE1_KEY_ON:
                    return (ushort)keyOn1;
                case CORE1_KEY_ON + 2:
                    return (ushort)(keyOn1 >> 16);
                case CORE0_KEY_OFF:
                    return (ushort)keyOff0;
                case CORE0_KEY_OFF + 2:
                    return (ushort)(keyOff0 >> 16);
                case CORE1_KEY_OFF:
                    return (ushort)keyOff1;
                case CORE1_KEY_OFF + 2:
                    return (ushort)(keyOff1 >> 16);

                case REG_P_MVOLXL:
                    return unchecked((ushort)Core0.MasterVolL);
                case REG_P_MVOLXR:
                    return unchecked((ushort)Core0.MasterVolR);
                case REG_P_MVOLXL + CORE_EXT_STRIDE:
                    return unchecked((ushort)Core1.MasterVolL);
                case REG_P_MVOLXR + CORE_EXT_STRIDE:
                    return unchecked((ushort)Core1.MasterVolR);

                case CORE0_ATTR:
                case CORE1_ATTR:
                    return REGS16[mem >> 1];

                case CORE0_AUTODMA_STAT:
                case CORE1_AUTODMA_STAT:
                    return REGS16[mem >> 1];

                default:
                    return REGS16[mem >> 1];
            }
        }

        public void Write(uint memAddr, ushort value)
        {
            uint mem = memAddr & 0x7FF;

            int coreId = (mem & 0x400) != 0 ? 1 : 0;

            if (TryWriteCoreExtendedRegister(mem, value))
                return;

            switch (mem)
            {
                case CORE0_STATUS:
                case CORE1_STATUS:
                    REGS16[mem >> 1] = value;
                    return;

                case CORE0_ENDX:
                    Core0.WriteEndx(Core0.ReadEndx() & 0x00FF0000u);
                    return;

                case CORE0_ENDX + 2:
                    Core0.WriteEndx(Core0.ReadEndx() & 0x0000FFFFu);
                    return;

                case CORE1_ENDX:
                    Core1.WriteEndx(Core1.ReadEndx() & 0x00FF0000u);
                    return;

                case CORE1_ENDX + 2:
                    Core1.WriteEndx(Core1.ReadEndx() & 0x0000FFFFu);
                    return;

                case CORE0_TRANSFER_FIFO:
                case CORE1_TRANSFER_FIFO:
                    WriteTransferFifo(coreId, value);
                    return;

                case CORE0_ATTR:
                    {
                        ushort old = REGS16[CORE0_ATTR >> 1];
                        ushort next = value;
                        Core0.FxEnable = (next & 0x0080) != 0;
                        Core0.NoiseClock = (next >> 8) & 0x3F;

                        bool irqWasEnabled = (old & 0x0040) != 0;
                        bool irqNowEnabled = (next & 0x0040) != 0;
                        if (irqWasEnabled && !irqNowEnabled)
                        {
                            spdifIrq &= ~0x0004u;
                            Core0.IrqPending = false;
                            ClearPendingDmaIrq(0);

                            REGS16[SPU2_IRQINFO >> 1] = (ushort)spdifIrq;
                        }

                        REGS16[CORE0_ATTR >> 1] = next;
                        UpdateStatxOnAttrWrite(0, old, next);
                        return;
                    }

                case CORE1_ATTR:
                    {
                        ushort old = REGS16[CORE1_ATTR >> 1];
                        ushort next = value;
                        Core1.FxEnable = (next & 0x0080) != 0;
                        Core1.NoiseClock = (next >> 8) & 0x3F;

                        bool irqWasEnabled = (old & 0x0040) != 0;
                        bool irqNowEnabled = (next & 0x0040) != 0;

                        if (irqWasEnabled && !irqNowEnabled)
                        {
                            spdifIrq &= ~0x0008u;
                            Core1.IrqPending = false;
                            ClearPendingDmaIrq(1);

                            REGS16[SPU2_IRQINFO >> 1] = (ushort)spdifIrq;
                        }

                        REGS16[CORE1_ATTR >> 1] = next;
                        UpdateStatxOnAttrWrite(1, old, next);
                        return;
                    }

                case CORE0_PMON:
                case CORE0_PMON + 2:
                    WritePmon(Core0, CORE0_PMON, mem == CORE0_PMON + 2, value);
                    return;

                case CORE1_PMON:
                case CORE1_PMON + 2:
                    WritePmon(Core1, CORE1_PMON, mem == CORE1_PMON + 2, value);
                    return;

                case CORE0_NON:
                case CORE0_NON + 2:
                    WriteNoiseMask(Core0, CORE0_NON, mem == CORE0_NON + 2, value);
                    return;

                case CORE1_NON:
                case CORE1_NON + 2:
                    WriteNoiseMask(Core1, CORE1_NON, mem == CORE1_NON + 2, value);
                    return;

                case CORE0_VMIXL:
                case CORE0_VMIXL + 2:
                    WriteVoiceGate(Core0, CORE0_VMIXL, mem == CORE0_VMIXL + 2, value, VoiceGateKind.DryL);
                    return;

                case CORE1_VMIXL:
                case CORE1_VMIXL + 2:
                    WriteVoiceGate(Core1, CORE1_VMIXL, mem == CORE1_VMIXL + 2, value, VoiceGateKind.DryL);
                    return;

                case CORE0_VMIXR:
                case CORE0_VMIXR + 2:
                    WriteVoiceGate(Core0, CORE0_VMIXR, mem == CORE0_VMIXR + 2, value, VoiceGateKind.DryR);
                    return;

                case CORE1_VMIXR:
                case CORE1_VMIXR + 2:
                    WriteVoiceGate(Core1, CORE1_VMIXR, mem == CORE1_VMIXR + 2, value, VoiceGateKind.DryR);
                    return;

                case CORE0_VMIXEL:
                case CORE0_VMIXEL + 2:
                    WriteVoiceGate(Core0, CORE0_VMIXEL, mem == CORE0_VMIXEL + 2, value, VoiceGateKind.WetL);
                    return;

                case CORE1_VMIXEL:
                case CORE1_VMIXEL + 2:
                    WriteVoiceGate(Core1, CORE1_VMIXEL, mem == CORE1_VMIXEL + 2, value, VoiceGateKind.WetL);
                    return;

                case CORE0_VMIXER:
                case CORE0_VMIXER + 2:
                    WriteVoiceGate(Core0, CORE0_VMIXER, mem == CORE0_VMIXER + 2, value, VoiceGateKind.WetR);
                    return;

                case CORE1_VMIXER:
                case CORE1_VMIXER + 2:
                    WriteVoiceGate(Core1, CORE1_VMIXER, mem == CORE1_VMIXER + 2, value, VoiceGateKind.WetR);
                    return;

                case CORE0_MMIX:
                    WriteMmix(Core0, CORE0_MMIX, value);
                    return;

                case CORE1_MMIX:
                    WriteMmix(Core1, CORE1_MMIX, value);
                    return;

                case CORE0_KEY_ON:
                    keyOn0 = (keyOn0 & 0xFFFF0000u) | value;
                    return;
                case CORE0_KEY_ON + 2:
                    keyOn0 = (keyOn0 & 0x0000FFFFu) | ((uint)(value & 0x00FF) << 16);
                    return;
                case CORE1_KEY_ON:
                    keyOn1 = (keyOn1 & 0xFFFF0000u) | value;
                    return;
                case CORE1_KEY_ON + 2:
                    keyOn1 = (keyOn1 & 0x0000FFFFu) | ((uint)(value & 0x00FF) << 16);
                    return;

                case CORE0_KEY_OFF:
                    keyOff0 = (keyOff0 & 0xFFFF0000u) | value;
                    return;
                case CORE0_KEY_OFF + 2:
                    keyOff0 = (keyOff0 & 0x0000FFFFu) | ((uint)(value & 0x00FF) << 16);
                    return;
                case CORE1_KEY_OFF:
                    keyOff1 = (keyOff1 & 0xFFFF0000u) | value;
                    return;
                case CORE1_KEY_OFF + 2:
                    keyOff1 = (keyOff1 & 0x0000FFFFu) | ((uint)(value & 0x00FF) << 16);
                    return;

                case CORE0_AUTODMA_STAT:
                    {
                        if (value == 0x7FFF)
                        {
                            ApplyPsxAdmasMode();
                            return;
                        }

                        REGS16[mem >> 1] = value;

                        if ((value & 0x0003) == 0 && admaInProgress0)
                            KillAdma(0);

                        return;
                    }

                case CORE1_AUTODMA_STAT:
                    {
                        if (value == 0x7FFF)
                        {
                            ApplyPsxAdmasMode();
                            return;
                        }

                        REGS16[mem >> 1] = value;

                        if ((value & 0x0003) == 0 && admaInProgress1)
                            KillAdma(1);

                        return;
                    }

                case SPU2_IRQINFO:
                    spdifIrq = value;
                    REGS16[SPU2_IRQINFO >> 1] = (ushort)spdifIrq;
                    UpdateSpdifMode();
                    return;

                case SPDIF_OUT:
                    spdifOut = value;
                    REGS16[mem >> 1] = value;
                    UpdateSpdifMode();
                    return;

                case SPDIF_MODE:
                    spdifMode = value;
                    REGS16[mem >> 1] = value;
                    UpdateSpdifMode();
                    return;

                case SPDIF_MEDIA:
                    spdifMedia = value;
                    REGS16[mem >> 1] = value;
                    UpdateSpdifMode();
                    return;

                case SPDIF_PROTECT:
                    spdifProtect = value;
                    REGS16[mem >> 1] = value;
                    UpdateSpdifMode();
                    return;

                case REG_P_MVOLXL:
                case REG_P_MVOLXR:
                    return;

                case REG_P_MVOLL:
                case REG_P_MVOLR:
                case REG_P_EVOLL:
                case REG_P_EVOLR:
                case REG_P_AVOLL:
                case REG_P_AVOLR:
                case REG_P_BVOLL:
                case REG_P_BVOLR:
                    REGS16[mem >> 1] = value;
                    return;

                default:
                    if (TryWriteVoiceVolumeRegister(mem, value))
                        return;

                    if ((mem >= CORE0_ADDR_BASE && mem < CORE0_ADDR_BASE + 24 * 0x0C) || (mem >= CORE1_ADDR_BASE && mem < CORE1_ADDR_BASE + 24 * 0x0C))
                    {
                        WriteVoiceAddressRegister(mem, value);
                        return;
                    }

                    REGS16[mem >> 1] = value;
                    return;
            }
        }

        private bool TryWriteVoiceVolumeRegister(uint mem, ushort value)
        {
            SPU2Core core;
            uint offset;

            if (mem < CORE0_PMON)
            {
                core = Core0;
                offset = mem;
            }
            else if (mem >= 0x0400u && mem < 0x0400u + 24u * 0x10u)
            {
                core = Core1;
                offset = mem - 0x0400u;
            }
            else
            {
                return false;
            }

            uint voiceIndex = offset >> 4;
            uint param = offset & 0x0Fu;
            if (voiceIndex >= SPU2Core.VoiceCount || (param != 0x00u && param != 0x02u))
                return false;

            SPU2Voice voice = core.Voices[voiceIndex];
            if (param == 0)
                voice.WriteVolumeLeft(value);
            else
                voice.WriteVolumeRight(value);

            return true;
        }

        private enum VoiceGateKind
        {
            DryL,
            DryR,
            WetL,
            WetR
        }

        private bool TryWriteCoreExtendedRegister(uint mem, ushort value)
        {
            SPU2Core core;
            uint offset;

            if (mem >= REG_P_MVOLL && mem < REG_P_MVOLL + CORE_EXT_STRIDE)
            {
                core = Core0;
                offset = mem - REG_P_MVOLL;
            }
            else if (mem >= REG_P_MVOLL + CORE_EXT_STRIDE && mem < REG_P_MVOLL + CORE_EXT_STRIDE * 2)
            {
                core = Core1;
                offset = mem - (REG_P_MVOLL + CORE_EXT_STRIDE);
            }
            else
            {
                return false;
            }

            switch (offset)
            {
                case 0x00:
                    core.state->MasterLReg = value;
                    if ((value & 0x8000) == 0)
                        core.state->MasterLValue = core.MasterVolL = unchecked((short)(value << 1));
                    REGS16[mem >> 1] = value;
                    return true;

                case 0x02:
                    core.state->MasterRReg = value;
                    if ((value & 0x8000) == 0)
                        core.state->MasterRValue = core.MasterVolR = unchecked((short)(value << 1));
                    REGS16[mem >> 1] = value;
                    return true;

                case 0x04:
                    core.EffectVolL = unchecked((short)value);
                    REGS16[mem >> 1] = value;
                    return true;

                case 0x06:
                    core.EffectVolR = unchecked((short)value);
                    REGS16[mem >> 1] = value;
                    return true;

                case 0x08:
                    core.ExternalVolL = unchecked((short)value);
                    REGS16[mem >> 1] = value;
                    return true;

                case 0x0A:
                    core.ExternalVolR = unchecked((short)value);
                    REGS16[mem >> 1] = value;
                    return true;

                case 0x0C:
                    core.InputVolL = unchecked((short)value);
                    REGS16[mem >> 1] = value;
                    return true;

                case 0x0E:
                    core.InputVolR = unchecked((short)value);
                    REGS16[mem >> 1] = value;
                    return true;

                case 0x10:
                case 0x12:
                    return true;

                default:
                    REGS16[mem >> 1] = value;
                    return true;
            }
        }

        private void WritePmon(SPU2Core core, int baseOffset, bool high, ushort value)
        {
            StoreCore24Register(baseOffset, high, value);

            int start = high ? 16 : 0;
            int end = high ? SPU2Core.VoiceCount : 16;

            for (int voice = start; voice < end; voice++)
            {
                if (voice == 0)
                {
                    core.Voices[voice].Modulated = false;
                    continue;
                }

                core.Voices[voice].Modulated = (value & (1u << (voice - start))) != 0;
            }
        }

        private void WriteNoiseMask(SPU2Core core, int baseOffset, bool high, ushort value)
        {
            StoreCore24Register(baseOffset, high, value);

            int start = high ? 16 : 0;
            int end = high ? SPU2Core.VoiceCount : 16;

            for (int voice = start; voice < end; voice++)
                core.Voices[voice].Noise = (value & (1u << (voice - start))) != 0;
        }

        private void WriteVoiceGate(SPU2Core core, int baseOffset, bool high, ushort value, VoiceGateKind gate)
        {
            StoreCore24Register(baseOffset, high, value);

            int start = high ? 16 : 0;
            int end = high ? SPU2Core.VoiceCount : 16;

            for (int voice = start; voice < end; voice++)
            {
                bool enabled = (value & (1u << (voice - start))) != 0;
                switch (gate)
                {
                    case VoiceGateKind.DryL:
                        core.VoiceDryL[voice] = enabled;
                        break;

                    case VoiceGateKind.DryR:
                        core.VoiceDryR[voice] = enabled;
                        break;

                    case VoiceGateKind.WetL:
                        core.VoiceWetL[voice] = enabled;
                        break;

                    case VoiceGateKind.WetR:
                        core.VoiceWetR[voice] = enabled;
                        break;
                }
            }
        }

        private void WriteMmix(SPU2Core core, int offset, ushort value)
        {
            int mask = value & (core.CoreId == 0 ? 0x0FF0 : 0x0FFF);

            core.WetGateExternalR = (mask & 0x0001) != 0;
            core.WetGateExternalL = (mask & 0x0002) != 0;
            core.DryGateExternalR = (mask & 0x0004) != 0;
            core.DryGateExternalL = (mask & 0x0008) != 0;
            core.WetGateInputR = (mask & 0x0010) != 0;
            core.WetGateInputL = (mask & 0x0020) != 0;
            core.DryGateInputR = (mask & 0x0040) != 0;
            core.DryGateInputL = (mask & 0x0080) != 0;
            core.WetGateSoundR = (mask & 0x0100) != 0;
            core.WetGateSoundL = (mask & 0x0200) != 0;
            core.DryGateSoundR = (mask & 0x0400) != 0;
            core.DryGateSoundL = (mask & 0x0800) != 0;

            REGS16[offset >> 1] = value;
        }

        private void UpdateSpdifMode()
        {
            if ((spdifOut & 0x0004) != 0)
            {
                playMode = 8;
                return;
            }

            if ((spdifOut & SPDIF_OUT_BYPASS) != 0)
            {
                playMode = (spdifMode & SPDIF_MODE_BYPASS_BITSTREAM) != 0 ? 2 : 4;
                return;
            }

            playMode = (spdifOut & SPDIF_OUT_PCM) != 0 ? 1 : 0;
        }

        private void StoreCore24Register(int baseOffset, bool high, ushort value)
        {
            REGS16[(baseOffset + (high ? 2 : 0)) >> 1] = value;
        }

        private void WriteVoiceAddressRegister(uint mem, ushort value)
        {
            SPU2Core core = mem >= CORE1_ADDR_BASE ? Core1 : Core0;
            uint baseOffset = core.CoreId == 1 ? (uint)CORE1_ADDR_BASE : (uint)CORE0_ADDR_BASE;
            uint voiceOffset = mem - baseOffset;
            uint voiceIndex = voiceOffset / 0x0Cu;
            uint field = voiceOffset % 0x0Cu;

            if (field == 0x00u || field == 0x04u || field == 0x08u)
                value = (ushort)(value & 0x000Fu);
            else if (field == 0x02u || field == 0x06u || field == 0x0Au)
                value = (ushort)(value & 0xFFF8u);

            if (field == 0x0Au)
                value = (ushort)(value | 0x0001u);

            if ((field == 0x04u || field == 0x06u) && voiceIndex < SPU2Core.VoiceCount)
                core.Voices[voiceIndex].SetLoopMode();

            REGS16[mem >> 1] = value;
        }

        private void ApplyPsxAdmasMode()
        {
            Core1.FxEnable = false;
            REGS16[CORE1_ESA >> 1] = 0x0007;
            REGS16[(CORE1_ESA + 2) >> 1] = 0xFFF8;

            for (int i = 0; i < SPU2Core.VoiceCount; i++)
            {
                SPU2Voice voice = Core1.Voices[i];
                voice.Regs->VOLL = 0;
                voice.Regs->VOLR = 0;
                voice.Regs->PITCH = 0;
                voice.Regs->ENVX = 0;
                voice.Regs->VOLXL = 0;
                voice.Regs->VOLXR = 0;
                voice.Modulated = false;
                voice.WriteVolumeLeft(0);
                voice.WriteVolumeRight(0);
                voice.AddrRegs[0] = 0x0006;
                voice.AddrRegs[1] = 0xFFF8;
                voice.AddrRegs[2] = 0x0006;
                voice.AddrRegs[3] = 0xFFF8;
                voice.AddrRegs[4] = 0x0006;
                voice.AddrRegs[5] = 0xFFFF;
            }
        }

    }
}
