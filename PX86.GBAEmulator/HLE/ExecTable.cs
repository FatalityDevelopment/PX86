namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        private sealed unsafe partial class NoBios
        {
            private static readonly string[] ServiceNames =
            [
                "SoftReset", "RegisterRamReset", "Halt", "Stop",
                "IntrWait", "VBlankIntrWait", "Div", "DivArm",
                "Sqrt", "ArcTan", "ArcTan2", "CpuSet",
                "CpuFastSet", "GetBiosChecksum", "BgAffineSet", "ObjAffineSet",
                "BitUnPack", "LZ77UnCompWram", "LZ77UnCompVram", "HuffUnComp",
                "RLUnCompWram", "RLUnCompVram", "Diff8bitUnFilterWram", "Diff8bitUnFilterVram",
                "Diff16bitUnFilter", "SoundBias", "SoundDriverInit", "SoundDriverMode",
                "SoundDriverMain", "SoundDriverVSync", "SoundChannelClear", "MidiKey2Freq",
                "MusicPlayerOpen", "MusicPlayerStart", "MusicPlayerStop", "MusicPlayerContinue",
                "MusicPlayerFadeOut", "MultiBoot", "HardReset", "CustomHalt",
                "SoundDriverVSyncOff", "SoundDriverVSyncOn", "SoundGetJumpList",
            ];

            // Actual BIOS SWI jump-table targets at ROM offset 0x1C8.
            // Bit 0 selects THUMB. This is metadata, not embedded firmware code.
            private static readonly uint[] BiosEntry =
            [
                0x00B4, 0x09C3, 0x01A0, 0x01A8, 0x0330, 0x0328,
                0x03B4, 0x03A8, 0x0404, 0x0474, 0x04FD, 0x0B4D,
                0x0BC4, 0x0378, 0x0C2C, 0x0CE0, 0x0F60, 0x10FC,
                0x1194, 0x1014, 0x1279, 0x12C1, 0x1333, 0x135D,
                0x1399, 0x0801, 0x1665, 0x179D, 0x1DC5, 0x210D,
                0x1825, 0x18D9, 0x13C5, 0x1435, 0x14C1, 0x14FD,
                0x1515, 0x28CF, 0x008C, 0x01AC, 0x1879, 0x18C9,
                0x2693
            ];
            private static readonly uint[] SoundJumpEntries =
            [
                0x2665, 0x26CF, 0x26EF, 0x2709, 0x271D, 0x2665,
                0x2665, 0x2665, 0x2665, 0x274B, 0x2755, 0x2769,
                0x277B, 0x27A9, 0x27BB, 0x27CF, 0x27E3, 0x27F5,
                0x2805, 0x280F, 0x281F, 0x2665, 0x2665, 0x2837,
                0x2665, 0x2665, 0x2665, 0x284B, 0x2665, 0x2629,
                0x170B, 0x23E7, 0x1535, 0x159D, 0x23C7, 0x23B1
            ];

            private static readonly byte[] MusicLengths =
            [
                0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
                16, 17, 18, 19, 20, 21, 22, 23, 24, 28, 30, 32, 36, 40,
                42, 44, 48, 52, 54, 56, 60, 64, 66, 68, 72, 76, 78, 80,
                84, 88, 90, 92, 96
            ];

            private readonly Func<int>?[] directRedirect = new Func<int>?[0x2000];

            // The 43-slot GBA SWI service table (0x00–0x2A).
            // Bind delegates once during CPU initialization, never per instruction or SWI.
            private void InitializeExecTable()
            {
                operations[0x00] = SoftReset;
                operations[0x01] = RegisterRamReset;
                operations[0x02] = Halt;
                operations[0x03] = Stop;
                operations[0x04] = IntrWait;
                operations[0x05] = VBlankIntrWait;
                operations[0x06] = Div;
                operations[0x07] = DivArm;
                operations[0x08] = Sqrt;
                operations[0x09] = ArcTan;
                operations[0x0A] = ArcTan2;
                operations[0x10] = BitUnPack;
                operations[0x13] = HuffUnComp;
                operations[0x16] = Diff8bitUnFilterWram;
                operations[0x17] = Diff8bitUnFilterVram;
                operations[0x18] = Diff16bitUnFilter;
                operations[0x19] = SoundBias;
                operations[0x0B] = CpuSet;
                operations[0x0C] = CpuFastSet;
                operations[0x0D] = GetBiosChecksum;
                operations[0x0E] = BgAffineSet;
                operations[0x0F] = ObjAffineSet;
                operations[0x11] = LZ77UnCompWram;
                operations[0x12] = LZ77UnCompVram;
                operations[0x14] = RLUnCompWram;
                operations[0x15] = RLUnCompVram;
                operations[0x1A] = SoundDriverInit;
                operations[0x1B] = SoundDriverMode;
                operations[0x1C] = SoundDriverMain;
                operations[0x1D] = SoundDriverVSync;
                operations[0x1E] = SoundChannelClear;
                operations[0x1F] = MidiKey2Freq;
                operations[0x20] = MusicPlayerOpen;
                operations[0x21] = MusicPlayerStart;
                operations[0x22] = MusicPlayerStop;
                operations[0x23] = MusicPlayerContinue;
                operations[0x24] = MusicPlayerFadeOut;
                operations[0x25] = MultiBoot;
                operations[0x26] = HardReset;
                operations[0x27] = CustomHalt;
                operations[0x28] = SoundDriverVSyncOff;
                operations[0x29] = SoundDriverVSyncOn;
                operations[0x2A] = SoundGetJumpList;
                // Bind the firmware's public and sound-driver entry points directly.
                for (int service = 0; service < BiosEntry.Length; service++)
                    directRedirect[(BiosEntry[service] & ~1u) >> 1] = operations[service];
                // Exception and dispatcher addresses a cartridge can reach by branching.
                directRedirect[ResetVector >> 1] = HardReset;
                directRedirect[IRQReturn >> 1] = IRQReturnService;
                directRedirect[LegacyIRQReturn >> 1] = IRQReturnService;
                directRedirect[0x1708 >> 1] = SoundDriverDummy;
                directRedirect[0x170A >> 1] = SoundDriverFrequency;
                directRedirect[0x23B0 >> 1] = MusicPlayerClear;
                directRedirect[0x23C6 >> 1] = MusicPlayerUnlink;
                directRedirect[0x23E6 >> 1] = MusicPlayerTrackStop;
                directRedirect[0x1534 >> 1] = MusicPlayerFade;
                directRedirect[0x2664 >> 1] = MusicEnd;
                directRedirect[0x26CE >> 1] = MusicGoto;
                directRedirect[0x26EE >> 1] = MusicPattern;
                directRedirect[0x2708 >> 1] = MusicPatternEnd;
                directRedirect[0x271C >> 1] = MusicRepeat;
                directRedirect[0x2754 >> 1] = MusicTempo;
                directRedirect[0x277A >> 1] = MusicVoice;
                directRedirect[0x281E >> 1] = MusicModType;
                directRedirect[0x284A >> 1] = MusicPort;
                directRedirect[0x2628 >> 1] = MusicEndTie;
                directRedirect[0x159C >> 1] = MusicPlayerTrackVolume;
                directRedirect[0x2424 >> 1] = MusicNote;
                directRedirect[0x2148 >> 1] = MusicPlayerMain;
                directRedirect[0x274A >> 1] = MusicPriority;
                directRedirect[0x2768 >> 1] = MusicKeyShift;
                directRedirect[0x27A8 >> 1] = MusicVolume;
                directRedirect[0x27BA >> 1] = MusicPan;
                directRedirect[0x27CE >> 1] = MusicBend;
                directRedirect[0x27E2 >> 1] = MusicBendRange;
                directRedirect[0x27F4 >> 1] = MusicLfoSpeed;
                directRedirect[0x2804 >> 1] = MusicLfoDelay;
                directRedirect[0x280E >> 1] = MusicModDepth;
                directRedirect[0x2836 >> 1] = MusicTune;
            }
        }
    }
}
