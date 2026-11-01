using PX86;
using System;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal unsafe struct SPU2VoiceRegs
    {
        public ushort VOLL;   // +0x00
        public ushort VOLR;   // +0x02
        public ushort PITCH;  // +0x04
        public ushort ADSR1;  // +0x06
        public ushort ADSR2;  // +0x08
        public ushort ENVX;   // +0x0A
        public ushort VOLXL;  // +0x0C
        public ushort VOLXR;  // +0x0E
    }

    internal unsafe partial class SPU2Voice
    {
        private const uint SPU_RAM_MASK = 0x001FFFFF;

        // SPU2 gaussian interpolation table.
        internal static short[] GaussTable => Gauss;

        private static readonly short[] Gauss = new short[]
        {
            -1, -1, -1, -1, -1, -1, -1, -1,
            -1, -1, -1, -1, -1, -1, -1, -1,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0001,
            0x0001, 0x0001, 0x0001, 0x0002, 0x0002, 0x0002, 0x0003, 0x0003,
            0x0003, 0x0004, 0x0004, 0x0005, 0x0005, 0x0006, 0x0007, 0x0007,
            0x0008, 0x0009, 0x0009, 0x000A, 0x000B, 0x000C, 0x000D, 0x000E,
            0x000F, 0x0010, 0x0011, 0x0012, 0x0013, 0x0015, 0x0016, 0x0018,
            0x0019, 0x001B, 0x001C, 0x001E, 0x0020, 0x0021, 0x0023, 0x0025,
            0x0027, 0x0029, 0x002C, 0x002E, 0x0030, 0x0033, 0x0035, 0x0038,
            0x003A, 0x003D, 0x0040, 0x0043, 0x0046, 0x0049, 0x004D, 0x0050,
            0x0054, 0x0057, 0x005B, 0x005F, 0x0063, 0x0067, 0x006B, 0x006F,
            0x0074, 0x0078, 0x007D, 0x0082, 0x0087, 0x008C, 0x0091, 0x0096,
            0x009C, 0x00A1, 0x00A7, 0x00AD, 0x00B3, 0x00BA, 0x00C0, 0x00C7,
            0x00CD, 0x00D4, 0x00DB, 0x00E3, 0x00EA, 0x00F2, 0x00FA, 0x0101,
            0x010A, 0x0112, 0x011B, 0x0123, 0x012C, 0x0135, 0x013F, 0x0148,
            0x0152, 0x015C, 0x0166, 0x0171, 0x017B, 0x0186, 0x0191, 0x019C,
            0x01A8, 0x01B4, 0x01C0, 0x01CC, 0x01D9, 0x01E5, 0x01F2, 0x0200,
            0x020D, 0x021B, 0x0229, 0x0237, 0x0246, 0x0255, 0x0264, 0x0273,
            0x0283, 0x0293, 0x02A3, 0x02B4, 0x02C4, 0x02D6, 0x02E7, 0x02F9,
            0x030B, 0x031D, 0x0330, 0x0343, 0x0356, 0x036A, 0x037E, 0x0392,
            0x03A7, 0x03BC, 0x03D1, 0x03E7, 0x03FC, 0x0413, 0x042A, 0x0441,
            0x0458, 0x0470, 0x0488, 0x04A0, 0x04B9, 0x04D2, 0x04EC, 0x0506,
            0x0520, 0x053B, 0x0556, 0x0572, 0x058E, 0x05AA, 0x05C7, 0x05E4,
            0x0601, 0x061F, 0x063E, 0x065C, 0x067C, 0x069B, 0x06BB, 0x06DC,
            0x06FD, 0x071E, 0x0740, 0x0762, 0x0784, 0x07A7, 0x07CB, 0x07EF,
            0x0813, 0x0838, 0x085D, 0x0883, 0x08A9, 0x08D0, 0x08F7, 0x091E,
            0x0946, 0x096F, 0x0998, 0x09C1, 0x09EB, 0x0A16, 0x0A40, 0x0A6C,
            0x0A98, 0x0AC4, 0x0AF1, 0x0B1E, 0x0B4C, 0x0B7A, 0x0BA9, 0x0BD8,
            0x0C07, 0x0C38, 0x0C68, 0x0C99, 0x0CCB, 0x0CFD, 0x0D30, 0x0D63,
            0x0D97, 0x0DCB, 0x0E00, 0x0E35, 0x0E6B, 0x0EA1, 0x0ED7, 0x0F0F,
            0x0F46, 0x0F7F, 0x0FB7, 0x0FF1, 0x102A, 0x1065, 0x109F, 0x10DB,
            0x1116, 0x1153, 0x118F, 0x11CD, 0x120B, 0x1249, 0x1288, 0x12C7,
            0x1307, 0x1347, 0x1388, 0x13C9, 0x140B, 0x144D, 0x1490, 0x14D4,
            0x1517, 0x155C, 0x15A0, 0x15E6, 0x162C, 0x1672, 0x16B9, 0x1700,
            0x1747, 0x1790, 0x17D8, 0x1821, 0x186B, 0x18B5, 0x1900, 0x194B,
            0x1996, 0x19E2, 0x1A2E, 0x1A7B, 0x1AC8, 0x1B16, 0x1B64, 0x1BB3,
            0x1C02, 0x1C51, 0x1CA1, 0x1CF1, 0x1D42, 0x1D93, 0x1DE5, 0x1E37,
            0x1E89, 0x1EDC, 0x1F2F, 0x1F82, 0x1FD6, 0x202A, 0x207F, 0x20D4,
            0x2129, 0x217F, 0x21D5, 0x222C, 0x2282, 0x22DA, 0x2331, 0x2389,
            0x23E1, 0x2439, 0x2492, 0x24EB, 0x2545, 0x259E, 0x25F8, 0x2653,
            0x26AD, 0x2708, 0x2763, 0x27BE, 0x281A, 0x2876, 0x28D2, 0x292E,
            0x298B, 0x29E7, 0x2A44, 0x2AA1, 0x2AFF, 0x2B5C, 0x2BBA, 0x2C18,
            0x2C76, 0x2CD4, 0x2D33, 0x2D91, 0x2DF0, 0x2E4F, 0x2EAE, 0x2F0D,
            0x2F6C, 0x2FCC, 0x302B, 0x308B, 0x30EA, 0x314A, 0x31AA, 0x3209,
            0x3269, 0x32C9, 0x3329, 0x3389, 0x33E9, 0x3449, 0x34A9, 0x3509,
            0x3569, 0x35C9, 0x3629, 0x3689, 0x36E8, 0x3748, 0x37A8, 0x3807,
            0x3867, 0x38C6, 0x3926, 0x3985, 0x39E4, 0x3A43, 0x3AA2, 0x3B00,
            0x3B5F, 0x3BBD, 0x3C1B, 0x3C79, 0x3CD7, 0x3D35, 0x3D92, 0x3DEF,
            0x3E4C, 0x3EA9, 0x3F05, 0x3F62, 0x3FBD, 0x4019, 0x4074, 0x40D0,
            0x412A, 0x4185, 0x41DF, 0x4239, 0x4292, 0x42EB, 0x4344, 0x439C,
            0x43F4, 0x444C, 0x44A3, 0x44FA, 0x4550, 0x45A6, 0x45FC, 0x4651,
            0x46A6, 0x46FA, 0x474E, 0x47A1, 0x47F4, 0x4846, 0x4898, 0x48E9,
            0x493A, 0x498A, 0x49D9, 0x4A29, 0x4A77, 0x4AC5, 0x4B13, 0x4B5F,
            0x4BAC, 0x4BF7, 0x4C42, 0x4C8D, 0x4CD7, 0x4D20, 0x4D68, 0x4DB0,
            0x4DF7, 0x4E3E, 0x4E84, 0x4EC9, 0x4F0E, 0x4F52, 0x4F95, 0x4FD7,
            0x5019, 0x505A, 0x509A, 0x50DA, 0x5118, 0x5156, 0x5194, 0x51D0,
            0x520C, 0x5247, 0x5281, 0x52BA, 0x52F3, 0x532A, 0x5361, 0x5397,
            0x53CC, 0x5401, 0x5434, 0x5467, 0x5499, 0x54CA, 0x54FA, 0x5529,
            0x5558, 0x5585, 0x55B2, 0x55DE, 0x5609, 0x5632, 0x565B, 0x5684,
            0x56AB, 0x56D1, 0x56F6, 0x571B, 0x573E, 0x5761, 0x5782, 0x57A3,
            0x57C3, 0x57E2, 0x57FF, 0x581C, 0x5838, 0x5853, 0x586D, 0x5886,
            0x589E, 0x58B5, 0x58CB, 0x58E0, 0x58F4, 0x5907, 0x5919, 0x592A,
            0x593A, 0x5949, 0x5958, 0x5965, 0x5971, 0x597C, 0x5986, 0x598F,
            0x5997, 0x599E, 0x59A4, 0x59A9, 0x59AD, 0x59B0, 0x59B2, 0x59B3
        };

        private readonly SPU2 spu;
        private readonly SPU2Core core;

        internal SPU2VoiceRegs* Regs;
        internal ushort* AddrRegs;

        private int hist1 { get => state->Hist1; set => state->Hist1 = value; }
        private int hist2 { get => state->Hist2; set => state->Hist2 = value; }

        // Every runtime value this voice owns lives in its slot of SPU2's contiguous
        // voice block -- one copy, reachable by emitted code. The members below are that
        // storage, not a cache of it.
        internal Spu2VoiceState* state;

        private short* decodedBlock => state->DecodedBlock;
        private int* sampleHistory => state->SampleHistory;

        private uint counter { get => state->Counter; set => state->Counter = value; }
        private int previousSampleIndex { get => state->PreviousSampleIndex; set => state->PreviousSampleIndex = value; }

        private bool Flag(int bit) => (state->Flags & bit) != 0;
        private void SetFlag(int bit, bool on)
        {
            if (on) state->Flags |= bit; else state->Flags &= ~bit;
        }

        private bool loopStart { get => Flag(Spu2VoiceState.FlagLoopStart); set => SetFlag(Spu2VoiceState.FlagLoopStart, value); }
        private bool loop { get => Flag(Spu2VoiceState.FlagLoop); set => SetFlag(Spu2VoiceState.FlagLoop, value); }
        private bool loopEnd { get => Flag(Spu2VoiceState.FlagLoopEnd); set => SetFlag(Spu2VoiceState.FlagLoopEnd, value); }
        private bool loopMode { get => Flag(Spu2VoiceState.FlagLoopMode); set => SetFlag(Spu2VoiceState.FlagLoopMode, value); }

        // The sweeps are storage over this voice's slot of the state block, not copies
        // of it. They used to be plain struct fields, which left the block's VolL/VolR
        // slots permanently zero -- so the emitted voice routine read a sweep register
        // that was never written and published an output volume of zero.
        private VolumeSlide volumeLeft;
        private VolumeSlide volumeRight;

        public int Index { get; }

        public bool KeyOn { get => Flag(Spu2VoiceState.FlagKeyOn); set => SetFlag(Spu2VoiceState.FlagKeyOn, value); }
        public bool Noise { get => Flag(Spu2VoiceState.FlagNoise); set => SetFlag(Spu2VoiceState.FlagNoise, value); }
        public bool Modulated { get => Flag(Spu2VoiceState.FlagModulated); set => SetFlag(Spu2VoiceState.FlagModulated, value); }
        public bool HitIrqAddress { get => Flag(Spu2VoiceState.FlagHitIrqAddress); set => SetFlag(Spu2VoiceState.FlagHitIrqAddress, value); }
        public bool EndReached { get => Flag(Spu2VoiceState.FlagEndReached); set => SetFlag(Spu2VoiceState.FlagEndReached, value); }

        public short CurrentSample { get => (short)state->CurrentSample; set => state->CurrentSample = value; }
        public int OutX { get => state->OutX; set => state->OutX = value; }
        public int AdsrCounter { get => state->AdsrCounter; set => state->AdsrCounter = value; }

        public uint CurrentAddress { get => state->CurrentAddress; set => state->CurrentAddress = value; }

        public AdsrPhase Phase { get => (AdsrPhase)state->Phase; set => state->Phase = (int)value; }

        public enum AdsrPhase
        {
            Off,
            Attack,
            Decay,
            Sustain,
            Release,
            End
        }

        private int adsrCycles { get => state->AdsrCycles; set => state->AdsrCycles = value; }
        private int adsrCyclesReload { get => state->AdsrCyclesReload; set => state->AdsrCyclesReload = value; }
        private int adsrLevelStep { get => state->AdsrLevelStep; set => state->AdsrLevelStep = value; }
        private int adsrSustainLevel { get => state->AdsrSustainLevel; set => state->AdsrSustainLevel = value; }
        private int adsrTarget { get => state->AdsrTarget; set => state->AdsrTarget = value; }

        private int adsrShift { get => state->AdsrShift; set => state->AdsrShift = value; }
        private int adsrStep { get => state->AdsrStep; set => state->AdsrStep = value; }
        private bool adsrExponential { get => Flag(Spu2VoiceState.FlagAdsrExponential); set => SetFlag(Spu2VoiceState.FlagAdsrExponential, value); }
        private bool adsrDecrease { get => Flag(Spu2VoiceState.FlagAdsrDecrease); set => SetFlag(Spu2VoiceState.FlagAdsrDecrease, value); }

        public SPU2Voice(int index, SPU2Core parentCore, SPU2 parentSpu)
        {
            Index = index;
            core = parentCore;
            spu = parentSpu;
            state = parentSpu.VoiceStates + (parentCore.CoreId * SPU2Core.VoiceCount) + index;
            state->VoiceIndex = index;
            state->CoreId = parentCore.CoreId;

            Regs = (SPU2VoiceRegs*)((byte*)spu.REGS8 + core.GetVoiceBaseOffset(Index));
            AddrRegs = (ushort*)((byte*)spu.REGS8 + core.GetVoiceAddrOffset(Index));

            volumeLeft.Bind(&state->VolLReg, &state->VolLCounter, &state->VolLValue);
            volumeRight.Bind(&state->VolRReg, &state->VolRCounter, &state->VolRValue);
        }

        public void Reset()
        {
            Regs = (SPU2VoiceRegs*)((byte*)spu.REGS8 + core.GetVoiceBaseOffset(Index));
            AddrRegs = (ushort*)((byte*)spu.REGS8 + core.GetVoiceAddrOffset(Index));
            state->VoiceIndex = Index;
            state->CoreId = core.CoreId;

            KeyOn = false;
            Noise = false;
            Modulated = false;
            HitIrqAddress = false;
            EndReached = true;

            CurrentSample = 0;
            OutX = 0;
            CurrentAddress = 0;

            AdsrCounter = 0;
            Phase = AdsrPhase.Off;

            hist1 = 0;
            hist2 = 0;
            counter = 0;
            previousSampleIndex = 0;

            loopStart = false;
            loop = false;
            loopEnd = false;
            loopMode = false;

            System.Runtime.InteropServices.NativeMemory.Clear(decodedBlock, 28 * sizeof(short));
            System.Runtime.InteropServices.NativeMemory.Clear(sampleHistory, 4 * sizeof(int));
            System.Runtime.InteropServices.NativeMemory.Clear(state->PreviousBlockTail, 3 * sizeof(short));

            Regs->VOLL = 0;
            Regs->VOLR = 0;
            Regs->PITCH = 0x3FFF;
            Regs->ADSR1 = 0;
            Regs->ADSR2 = 0;
            Regs->ENVX = 0;
            Regs->VOLXL = 0;
            Regs->VOLXR = 0;

            AddrRegs[0] = 0x0000;
            AddrRegs[1] = 0x2800;
            AddrRegs[2] = 0x0000;
            AddrRegs[3] = 0x2800;
            AddrRegs[4] = 0x0000;
            AddrRegs[5] = 0x2801;

            volumeLeft.RegSet(0);
            volumeRight.RegSet(0);
        }

        internal void WriteVolumeLeft(ushort value)
        {
            Regs->VOLL = value;
            volumeLeft.RegSet(value);
        }

        internal void WriteVolumeRight(ushort value)
        {
            Regs->VOLR = value;
            volumeRight.RegSet(value);
        }

        public void KeyOnVoice()
        {
            KeyOn = true;
            EndReached = false;
            HitIrqAddress = false;

            hist1 = 0;
            hist2 = 0;
            counter = 0;
            previousSampleIndex = 0;
            CurrentSample = 0;
            OutX = 0;

            loopStart = false;
            loop = false;
            loopEnd = false;
            loopMode = false;

            System.Runtime.InteropServices.NativeMemory.Clear(decodedBlock, 28 * sizeof(short));
            System.Runtime.InteropServices.NativeMemory.Clear(sampleHistory, 4 * sizeof(int));

            uint startRaw = AlignAdpcmAddress(ReadAddr(0));
            CurrentAddress = SpuByteAddress(startRaw);
            WriteNax((startRaw | 1u) & 0x000FFFFF);

            adsrSustainLevel = ((Regs->ADSR1 & 0x0F) + 1) * 0x800;
            if (adsrSustainLevel > 0x7FFF)
                adsrSustainLevel = 0x7FFF;

            LoadAttack();
            DecodeCurrentBlock();
        }

        public void KeyOffVoice()
        {
            if (!KeyOn)
                return;

            LoadRelease();
        }

        public short GetSampleAndAdvance(short noiseSample, int previousVoiceOut)
        {
            HitIrqAddress = false;

            int sampleIndex = (int)(counter >> 12);

            while (sampleIndex > 27)
                AdvanceBlock(ref sampleIndex);

            bool adsrActive = UpdateAdsr();

            // Gaussian taps are adjacent source samples, even when pitch skips ahead.
            for (int tap = 0; tap < 4; tap++)
            {
                int source = sampleIndex - tap;
                sampleHistory[tap] = source >= 0
                    ? decodedBlock[source] : state->PreviousBlockTail[source + 3];
            }

            int envSample = 0;
            if (adsrActive)
            {
                int gaussIndex = (int)((counter >> 4) & 0xFF);

                int g0 = Gauss[0x0FF - gaussIndex];
                int g1 = Gauss[0x1FF - gaussIndex];
                int g2 = Gauss[0x100 + gaussIndex];
                int g3 = Gauss[0x000 + gaussIndex];

                int output = (g0 * sampleHistory[3]) >> 15;
                output += (g1 * sampleHistory[2]) >> 15;
                output += (g2 * sampleHistory[1]) >> 15;
                output += (g3 * sampleHistory[0]) >> 15;

                output = Clamp16(output);

                if (Noise)
                    output = noiseSample;

                CurrentSample = (short)output;

                if (KeyOn)
                    envSample = Clamp16((output * Regs->ENVX) >> 15);
            }

            volumeLeft.Update();
            volumeRight.Update();
            Regs->VOLXL = unchecked((ushort)(short)volumeLeft.Value);
            Regs->VOLXR = unchecked((ushort)(short)volumeRight.Value);

            OutX = envSample;

            int pitch = Regs->PITCH & 0x3FFF;
            if (Modulated && Index != 0)
                pitch = Math.Clamp((pitch * (32768 + previousVoiceOut)) >> 15, 0, 0x3FFF);

            counter += (uint)pitch;
            previousSampleIndex = sampleIndex;

            return (short)envSample;
        }

        private void AdvanceBlock(ref int sampleIndex)
        {
            sampleIndex -= 28;
            counter &= 0xFFF;
            counter |= (uint)(sampleIndex << 12);

            if (loopStart && !loopMode)
                WriteLoopAddress(ReadNax() & 0x000FFFF8u);

            uint nextBlockRaw = ((ReadNax() & 0x000FFFF8u) + 8u) & 0x000FFFFF;
            WriteNax(nextBlockRaw | 1u);
            CurrentAddress = SpuByteAddress(nextBlockRaw);

            if (spu.CheckVoiceIrq(CurrentAddress, 16))
                HitIrqAddress = true;

            if (loopEnd)
            {
                EndReached = true;

                uint loopRaw = ReadLoopAddress() & 0x000FFFFF;
                WriteNax(loopRaw | 1u);
                CurrentAddress = SpuByteAddress(loopRaw & 0x000FFFF8u);

                if (spu.CheckVoiceIrq(CurrentAddress, 16))
                    HitIrqAddress = true;

                if (!loop)
                {
                    Regs->ENVX = 0;
                    Phase = AdsrPhase.End;
                    KeyOn = false;
                    CurrentSample = 0;
                    OutX = 0;
                    Regs->VOLXL = 0;
                    Regs->VOLXR = 0;
                }
            }

            DecodeCurrentBlock();
        }

        private void DecodeCurrentBlock()
        {
            uint blockAddr = CurrentAddress & (SPU_RAM_MASK & ~0x0Fu);
            byte flags = spu.ReadSpuRam8(blockAddr + 1);

            loopEnd = (flags & 0x01) != 0;
            loop = (flags & 0x02) != 0;
            loopStart = (flags & 0x04) != 0;

            if (spu.CheckVoiceIrq(blockAddr, 16))
                HitIrqAddress = true;

            // Managed/reference path only. The emitted path never enters this method;
            // its block advance calls the emitted ADPCM decoder native-to-native.
            ADPCM.DecodeBlock(spu.SPU_RAM8, (int)blockAddr, state);
        }

        private uint ReadAddr(int pair)
        {
            return (((uint)AddrRegs[pair * 2] << 16) | AddrRegs[pair * 2 + 1]) & 0x000FFFFF;
        }

        private static uint AlignAdpcmAddress(uint address)
        {
            address &= 0x000FFFFF;
            if ((address & 7u) == 0)
                return address;

            return (address + 7u) & 0x000FFFF8u;
        }

        private static uint SpuByteAddress(uint halfwordAddress)
        {
            return (halfwordAddress << 1) & SPU_RAM_MASK;
        }

        private uint ReadLoopAddress()
        {
            return ReadAddr(1);
        }

        private uint ReadNax()
        {
            return ReadAddr(2);
        }

        private void WriteLoopAddress(uint value)
        {
            value &= 0x000FFFF8;
            AddrRegs[2] = (ushort)(value >> 16);
            AddrRegs[3] = (ushort)(value & 0xFFFF);
        }

        internal void SetLoopMode()
        {
            loopMode = true;
        }

        private void WriteNax(uint value)
        {
            value = (value & 0x000FFFFF) | 1u;
            AddrRegs[4] = (ushort)(value >> 16);
            AddrRegs[5] = (ushort)(value & 0xFFFF);
        }

        private static int Clamp16(int value)
        {
            if (value > short.MaxValue)
                return short.MaxValue;

            if (value < short.MinValue)
                return short.MinValue;

            return value;
        }

        internal partial struct VolumeSlide
        {
            // Bound once to this voice's slot in the blittable state block. The emitted
            // voice routine reads the same three words.
            private ushort* regPtr;
            private uint* counterPtr;
            private int* valuePtr;

            public void Bind(ushort* registerSlot, uint* counterSlot, int* valueSlot)
            {
                regPtr = registerSlot;
                counterPtr = counterSlot;
                valuePtr = valueSlot;
            }

            private ushort reg { get => *regPtr; set => *regPtr = value; }
            private uint counter { get => *counterPtr; set => *counterPtr = value; }

            public int Value { get => *valuePtr; set => *valuePtr = value; }

            public void RegSet(ushort src)
            {
                reg = src;
                counter = 0;

                if ((reg & 0x8000) == 0)
                    Value = unchecked((short)(src << 1));
            }

            public void Update()
            {
                if ((reg & 0x8000) == 0)
                    return;

                int step = reg & 0x0003;
                int shift = (reg >> 2) & 0x001F;
                bool phase = (reg & 0x1000) != 0;
                bool decr = (reg & 0x2000) != 0;
                bool exp = (reg & 0x4000) != 0;

                int stepSize = 7 - step;
                if (decr)
                    stepSize = ~stepSize;

                uint counterInc = shift > 11 ? 0x8000u >> (shift - 11) : 0x8000u;
                int levelInc = stepSize << Math.Max(0, 11 - shift);

                if (exp)
                {
                    if (!decr && Value > 0x6000)
                        counterInc >>= 2;

                    if (decr)
                        levelInc = unchecked((short)((levelInc * Value) >> 15));
                }

                if (step != 3 || shift != 0x1F)
                {
                    if (counterInc < 1)
                        counterInc = 1;
                }

                counter += counterInc;

                if (!(exp && decr))
                    levelInc = phase ? -levelInc : levelInc;

                if (counter < 0x8000u)
                    return;

                counter = 0;

                if (!decr)
                {
                    Value = Math.Clamp(Value + levelInc, short.MinValue, short.MaxValue);
                    return;
                }

                int low = phase ? short.MinValue : 0;
                int high = phase ? 0 : short.MaxValue;
                if (exp)
                {
                    low = 0;
                    high = short.MaxValue;
                }

                Value = Math.Clamp(Value + levelInc, low, high);
            }
        }

    }
}
