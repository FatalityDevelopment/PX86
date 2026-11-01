using PX86;
using System;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class SPU2Voice
    {
        private bool UpdateAdsr()
        {
            if (Phase == AdsrPhase.Off || Phase == AdsrPhase.End)
            {
                Regs->ENVX = 0;
                KeyOn = false;
                return false;
            }

            if (adsrCycles > 0)
            {
                adsrCycles--;
                return true;
            }

            CalculateAdsrValues();
            AdsrCounter += adsrCyclesReload;
            if (AdsrCounter < 0x8000)
                return true;

            AdsrCounter = 0;
            int level = Regs->ENVX + adsrLevelStep;

            if (level < 0)
                level = 0;
            else if (level > 0x7FFF)
                level = 0x7FFF;

            switch (Phase)
            {
                case AdsrPhase.Attack:
                    Regs->ENVX = (ushort)level;

                    if (level >= adsrTarget)
                        LoadDecay();
                    break;

                case AdsrPhase.Decay:
                    Regs->ENVX = (ushort)level;

                    if (level <= adsrTarget)
                        LoadSustain();
                    break;

                case AdsrPhase.Sustain:
                    Regs->ENVX = (ushort)level;
                    if (level == 0)
                    {
                        Phase = AdsrPhase.End;
                        KeyOn = false;
                        CurrentSample = 0;
                        OutX = 0;
                        return false;
                    }
                    break;

                case AdsrPhase.Release:
                    Regs->ENVX = (ushort)level;

                    if (level <= adsrTarget)
                    {
                        Phase = AdsrPhase.End;
                        adsrCycles = 0;
                        Regs->ENVX = 0;
                        KeyOn = false;
                        CurrentSample = 0;
                        OutX = 0;
                        Regs->VOLXL = 0;
                        Regs->VOLXR = 0;
                        return false;
                    }
                    break;
            }

            adsrCycles = 0;

            return true;
        }

        private void LoadAttack()
        {
            ushort adsr1 = Regs->ADSR1;

            Phase = AdsrPhase.Attack;
            adsrExponential = (adsr1 & 0x8000) != 0;
            adsrDecrease = false;
            adsrShift = (adsr1 >> 10) & 0x1F;
            adsrStep = 7 - ((adsr1 >> 8) & 0x03);
            adsrTarget = 0x7FFF;

            Regs->ENVX = 0;
            AdsrCounter = 0;

            CalculateAdsrValues();
            adsrCycles = 0;
        }

        private void LoadDecay()
        {
            ushort adsr1 = Regs->ADSR1;

            Phase = AdsrPhase.Decay;
            adsrExponential = true;
            adsrDecrease = true;
            adsrShift = (adsr1 >> 4) & 0x0F;
            adsrStep = -8;
            adsrTarget = adsrSustainLevel;
            AdsrCounter = 0;

            CalculateAdsrValues();
            adsrCycles = 0;
        }

        private void LoadSustain()
        {
            ushort adsr2 = Regs->ADSR2;

            Phase = AdsrPhase.Sustain;
            adsrExponential = (adsr2 & 0x8000) != 0;
            adsrDecrease = (adsr2 & 0x4000) != 0;
            adsrShift = (adsr2 >> 8) & 0x1F;

            int sstep = (adsr2 >> 6) & 0x03;
            adsrStep = adsrDecrease ? (-8 + sstep) : (7 - sstep);
            adsrTarget = 0;
            AdsrCounter = 0;

            CalculateAdsrValues();
            adsrCycles = 0;
        }

        private void LoadRelease()
        {
            ushort adsr2 = Regs->ADSR2;

            Phase = AdsrPhase.Release;
            adsrExponential = (adsr2 & 0x20) != 0;
            adsrDecrease = true;
            adsrShift = adsr2 & 0x1F;
            adsrStep = -8;
            adsrTarget = 0;
            AdsrCounter = 0;

            CalculateAdsrValues();
            adsrCycles = 0;
        }

        private void CalculateAdsrValues()
        {
            int counterInc = 0x8000 >> Math.Max(0, adsrShift - 11);
            int levelStep = adsrStep << Math.Max(0, 11 - adsrShift);

            if (adsrExponential && Regs->ENVX > 0x6000 && !adsrDecrease)
                counterInc >>= 2;

            if (adsrExponential && adsrDecrease)
                levelStep = unchecked((short)((levelStep * Regs->ENVX) >> 15));

            if (counterInc < 1)
                counterInc = 1;

            adsrCyclesReload = counterInc;
            adsrLevelStep = levelStep;
        }

    }
}
