using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  Builds SPU2's native routines once, when SPU2 is constructed.
    //
    //  SPU2 advances 48 voices at 48 kHz forever -- ~2.3M voice updates a second of pure
    //  arithmetic over a fixed set of counters -- and decodes an ADPCM block every 28
    //  samples per voice, another ~2.3M nibble operations a second. With the state
    //  blittable (Spu2VoiceState, all 48 voices in one contiguous block) both emit
    //  directly.
    //
    //  Both are written for the inner loop: table bases are hoisted out of the taps, the
    //  clamps are branchless (audio data does not predict), and the decoder keeps
    //  everything in registers instead of touching the stack per nibble.
    //
    //  The per-sample routine is complete: block advance/loop/end/IRQ handling and ADPCM
    //  decode stay native as well. The managed voice implementation is reference-only.
    // ======================================================================================
    internal static unsafe partial class SPU2x86
    {
        private static class VoiceOffset
        {
            internal static readonly int Counter = Off(nameof(Spu2VoiceState.Counter));
            internal static readonly int PreviousSampleIndex = Off(nameof(Spu2VoiceState.PreviousSampleIndex));
            internal static readonly int SampleHistory = Off(nameof(Spu2VoiceState.SampleHistory));
            internal static readonly int CurrentAddress = Off(nameof(Spu2VoiceState.CurrentAddress));
            internal static readonly int CurrentSample = Off(nameof(Spu2VoiceState.CurrentSample));
            internal static readonly int OutX = Off(nameof(Spu2VoiceState.OutX));
            internal static readonly int Phase = Off(nameof(Spu2VoiceState.Phase));
            internal static readonly int AdsrCycles = Off(nameof(Spu2VoiceState.AdsrCycles));
            internal static readonly int Flags = Off(nameof(Spu2VoiceState.Flags));
            internal static readonly int VolLReg = Off(nameof(Spu2VoiceState.VolLReg));
            internal static readonly int VolLValue = Off(nameof(Spu2VoiceState.VolLValue));
            internal static readonly int VolRReg = Off(nameof(Spu2VoiceState.VolRReg));
            internal static readonly int VolRValue = Off(nameof(Spu2VoiceState.VolRValue));
            internal static readonly int DecodedBlock = Off(nameof(Spu2VoiceState.DecodedBlock));
            internal static readonly int Hist1 = Off(nameof(Spu2VoiceState.Hist1));
            internal static readonly int Hist2 = Off(nameof(Spu2VoiceState.Hist2));
            internal static readonly int AdsrCounter = Off(nameof(Spu2VoiceState.AdsrCounter));
            internal static readonly int AdsrCyclesReload = Off(nameof(Spu2VoiceState.AdsrCyclesReload));
            internal static readonly int AdsrLevelStep = Off(nameof(Spu2VoiceState.AdsrLevelStep));
            internal static readonly int AdsrSustainLevel = Off(nameof(Spu2VoiceState.AdsrSustainLevel));
            internal static readonly int AdsrTarget = Off(nameof(Spu2VoiceState.AdsrTarget));
            internal static readonly int AdsrShift = Off(nameof(Spu2VoiceState.AdsrShift));
            internal static readonly int AdsrStep = Off(nameof(Spu2VoiceState.AdsrStep));
            internal static readonly int VolLCounter = Off(nameof(Spu2VoiceState.VolLCounter));
            internal static readonly int VolRCounter = Off(nameof(Spu2VoiceState.VolRCounter));
            internal static readonly int VoiceIndex = Off(nameof(Spu2VoiceState.VoiceIndex));
            internal static readonly int CoreId = Off(nameof(Spu2VoiceState.CoreId));
            internal static readonly int PreviousBlockTail = Off(nameof(Spu2VoiceState.PreviousBlockTail));

            private static int Off(string field) =>
                (int)System.Runtime.InteropServices.Marshal.OffsetOf<Spu2VoiceState>(field);
        }

        // SPU2VoiceRegs
        private const int RegPitch = 0x04;
        private const int RegEnvx = 0x0A;
        private const int RegVolxl = 0x0C;
        private const int RegVolxr = 0x0E;

        // SPU2Voice.AdsrPhase
        private const int PhaseOff = 0;
        private const int PhaseEnd = 5;

        private static bool _nativeTablesReady;
        // One row per interpolation step: the four taps' coefficients, oldest sample first.
        private static short* _gaussNative;
        // The reverb filter's 39 coefficients and a zero, then the same doubled (upsampling).
        private static short* _reverbFirNative;
        private static int* _f0Native;
        private static int* _f1Native;
        private static int* _counterIncNative;
        private static int* _levelShiftNative;

        // Source values only. InitializeNativeTables copies them once into process-lifetime
        // unmanaged memory. Emitted x64 never dereferences a GC object or GCHandle.
        private static readonly int[] F0 = { 0, 60, 115, 98, 122 };
        private static readonly int[] F1 = { 0, 0, -52, -55, -60 };

        internal static void Initialize(SPU2 spu, short[] gauss)
        {
            if (spu == null || gauss == null)
                return;

            ValidateNativeLayout();

            // Copy immutable lookup data out of the GC heap once. The generated module
            // subsequently touches only unmanaged tables and blittable SPU2 state.
            InitializeNativeTables(gauss);

            // One native module, ordered leaf -> caller. Every internal target is therefore
            // already known and can be reached with a compact CALL rel32. No movabs target,
            // no CLR thunk, no separately allocated helper islands.
            X64Emitter module = new X64Emitter();

            int decodeBlockOffset = module.Position;
            EmitDecodeBlock(module, (long)_f0Native, (long)_f1Native);

            int decodeCurrentOffset = module.Position;
            EmitDecodeCurrentBlock(module, spu, decodeBlockOffset);

            int keyOnOffset = module.Position;
            EmitKeyOnVoice(module, spu, decodeCurrentOffset);

            int keyOffOffset = module.Position;
            EmitKeyOffVoice(module);

            int advanceBlockOffset = module.Position;
            EmitAdvanceBlock(module, spu, decodeBlockOffset);

            int sampleVoiceOffset = module.Position;
            EmitSampleVoice(module, advanceBlockOffset);

            int mixVoicesOffset = module.Position;
            EmitMixAllVoices(module, spu, (long)_gaussNative, sampleVoiceOffset, keyOnOffset, keyOffOffset);

            int reverb0Offset = module.Position;
            EmitReverb(module, spu, 0);
            int reverb1Offset = module.Position;
            EmitReverb(module, spu, 1);
            int mixFrameOffset = module.Position;
            EmitMixFrame(module, spu, mixVoicesOffset, reverb0Offset, reverb1Offset);

            // Full native AdvanceX86 scheduler, emitted after the DSP slab so its only CALL
            // into the hot mixer is another rel32 within this same allocation.
            int copyAdma512Offset = module.Position;
            EmitCopyAdmaBlock512(module, spu);

            int continueAdma0Offset = module.Position;
            EmitContinueAdmaNative(module, spu, 0, copyAdma512Offset);
            int continueAdma1Offset = module.Position;
            EmitContinueAdmaNative(module, spu, 1, copyAdma512Offset);

            int advanceAdma0Offset = module.Position;
            EmitAdvanceAdmaInputNative(module, spu, 0, continueAdma0Offset);
            int advanceAdma1Offset = module.Position;
            EmitAdvanceAdmaInputNative(module, spu, 1, continueAdma1Offset);

            int acquireFrameOffset = module.Position;
            EmitAcquireAdmaFrameNative(module, spu, advanceAdma0Offset, advanceAdma1Offset);

            int pcmPushOffset = module.Position;
            EmitNativePcmPush(module, spu);

            int plainDma0Offset = module.Position;
            EmitAdvancePlainDmaNative(module, spu, 0);
            int plainDma1Offset = module.Position;
            EmitAdvancePlainDmaNative(module, spu, 1);

            int advanceOffset = module.Position;
            EmitAdvanceNative(module, spu, acquireFrameOffset, mixFrameOffset, pcmPushOffset,
                plainDma0Offset, plainDma1Offset);

            nint nativeCode = (nint)JITx86ExecutableMemory.AllocateRaw(module.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(nativeCode, "SPU2 module",
                ["DecodeBlock", "DecodeCurrentBlock", "KeyOnVoice", "KeyOffVoice", "AdvanceBlock", "SampleVoice",
                 "MixAllVoices", "Reverb0", "Reverb1", "MixFrame", "CopyAdmaBlock512", "ContinueAdma0", "ContinueAdma1",
                 "AdvanceAdmaInput0", "AdvanceAdmaInput1", "AcquireAdmaFrame", "PcmPush", "PlainDma0", "PlainDma1", "Advance"],
                [decodeBlockOffset, decodeCurrentOffset, keyOnOffset, keyOffOffset, advanceBlockOffset, sampleVoiceOffset,
                 mixVoicesOffset, reverb0Offset, reverb1Offset, mixFrameOffset, copyAdma512Offset, continueAdma0Offset, continueAdma1Offset,
                 advanceAdma0Offset, advanceAdma1Offset, acquireFrameOffset, pcmPushOffset, plainDma0Offset, plainDma1Offset, advanceOffset]);
            byte* nativeBase = (byte*)nativeCode;
            spu.X86CodeBase = nativeCode;
            spu.X86CodeSize = module.Code.Count;
            spu.MixFrameX86 = (delegate* unmanaged[SuppressGCTransition]<void>)(nativeBase + mixFrameOffset);
            spu.AdvanceNativeX86 = (delegate* unmanaged[SuppressGCTransition]<int, uint>)(nativeBase + advanceOffset);
            spu.x86MixFrame = (nint)(nativeBase + mixFrameOffset);
            spu.x86Advance = (nint)(nativeBase + advanceOffset);
        }


        // Construction-time only. Emitted x64 uses fixed displacements for these blittable
        // blocks; fail immediately if a later C# layout change would make native code read
        // a different word. This has zero cost once the SPU2 module has been built.
        private static void ValidateNativeLayout()
        {
            static void Off<T>(string field, int expected) where T : unmanaged
            {
                int actual = (int)System.Runtime.InteropServices.Marshal.OffsetOf<T>(field);
                if (actual != expected)
                    throw new System.InvalidOperationException(
                        $"SPU2 x86 ABI mismatch: {typeof(T).Name}.{field} = 0x{actual:X}, expected 0x{expected:X}.");
            }

            if (sizeof(Spu2VoiceState) != 0xC0)
                throw new System.InvalidOperationException($"SPU2 x86 ABI mismatch: Spu2VoiceState size = 0x{sizeof(Spu2VoiceState):X}, expected 0xC0.");
            if (sizeof(Spu2CoreState) != 0x500)
                throw new System.InvalidOperationException($"SPU2 x86 ABI mismatch: Spu2CoreState size = 0x{sizeof(Spu2CoreState):X}, expected 0x500.");
            if (sizeof(Spu2RuntimeState) != 0xF0)
                throw new System.InvalidOperationException($"SPU2 x86 ABI mismatch: Spu2RuntimeState size = 0x{sizeof(Spu2RuntimeState):X}, expected 0xF0.");
            if (sizeof(SPU2VoiceRegs) != 0x10)
                throw new System.InvalidOperationException($"SPU2 x86 ABI mismatch: SPU2VoiceRegs size = 0x{sizeof(SPU2VoiceRegs):X}, expected 0x10.");

            // Voice fields with offsets consumed directly by the emitter.
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.Counter), 0x00);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.PreviousSampleIndex), 0x04);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.SampleHistory), 0x08);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.CurrentAddress), 0x18);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.CurrentSample), 0x1C);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.OutX), 0x20);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.Phase), 0x24);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.AdsrCounter), 0x28);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.AdsrCycles), 0x2C);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.AdsrCyclesReload), 0x30);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.AdsrLevelStep), 0x34);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.AdsrSustainLevel), 0x38);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.AdsrTarget), 0x3C);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.AdsrShift), 0x40);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.AdsrStep), 0x44);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.Flags), 0x48);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.VolLReg), 0x4C);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.VolLCounter), 0x50);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.VolLValue), 0x54);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.VolRReg), 0x58);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.VolRCounter), 0x5C);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.VolRValue), 0x60);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.DecodedBlock), 0x64);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.Hist1), 0xA0);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.Hist2), 0xA4);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.VoiceIndex), 0xA8);
            Off<Spu2VoiceState>(nameof(Spu2VoiceState.CoreId), 0xAC);

            Off<Spu2CoreState>(nameof(Spu2CoreState.VoiceDryL), 0x00);
            Off<Spu2CoreState>(nameof(Spu2CoreState.VoiceDryR), 0x04);
            Off<Spu2CoreState>(nameof(Spu2CoreState.VoiceWetL), 0x08);
            Off<Spu2CoreState>(nameof(Spu2CoreState.VoiceWetR), 0x0C);
            Off<Spu2CoreState>(nameof(Spu2CoreState.CoreId), 0x10);
            Off<Spu2CoreState>(nameof(Spu2CoreState.IrqPending), 0x14);
            Off<Spu2CoreState>(nameof(Spu2CoreState.FxEnable), 0x18);
            Off<Spu2CoreState>(nameof(Spu2CoreState.MasterVolL), 0x1C);
            Off<Spu2CoreState>(nameof(Spu2CoreState.MasterVolR), 0x1E);
            Off<Spu2CoreState>(nameof(Spu2CoreState.EffectVolL), 0x20);
            Off<Spu2CoreState>(nameof(Spu2CoreState.EffectVolR), 0x22);
            Off<Spu2CoreState>(nameof(Spu2CoreState.ExternalVolL), 0x24);
            Off<Spu2CoreState>(nameof(Spu2CoreState.ExternalVolR), 0x26);
            Off<Spu2CoreState>(nameof(Spu2CoreState.InputVolL), 0x28);
            Off<Spu2CoreState>(nameof(Spu2CoreState.InputVolR), 0x2A);
            Off<Spu2CoreState>(nameof(Spu2CoreState.MixGates), 0x2C);
            Off<Spu2CoreState>(nameof(Spu2CoreState.NoiseClock), 0x30);
            Off<Spu2CoreState>(nameof(Spu2CoreState.NoiseCount), 0x34);
            Off<Spu2CoreState>(nameof(Spu2CoreState.NoiseOut), 0x38);

            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.EventFlags), 0x00);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.OutPos), 0x04);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Noise0), 0x08);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Noise1), 0x0C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Core0DryL), 0x10);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Core0DryR), 0x14);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Core0WetL), 0x18);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Core0WetR), 0x1C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Core1DryL), 0x20);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Core1DryR), 0x24);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Core1WetL), 0x28);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Core1WetR), 0x2C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.KeyOn0), 0x30);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.KeyOn1), 0x34);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.KeyOff0), 0x38);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.KeyOff1), 0x3C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Adma0L), 0x40);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Adma0R), 0x44);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Adma1L), 0x48);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Adma1R), 0x4C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.PlayMode), 0x50);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.CddaL), 0x54);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.CddaR), 0x58);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Left), 0x5C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Right), 0x60);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.LastCore1InputL), 0x64);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.LastCore1InputR), 0x68);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.LastCore1VoiceDryL), 0x6C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.LastCore1VoiceDryR), 0x70);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.LastCore1VoiceWetL), 0x74);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.LastCore1VoiceWetR), 0x78);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.LastCore1PreMasterL), 0x7C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.LastCore1PreMasterR), 0x80);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Scratch0), 0x84);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Scratch1), 0x88);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Scratch2), 0x8C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Scratch3), 0x90);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Scratch4), 0x94);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Scratch5), 0x98);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.Scratch6), 0x9C);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.SpuClock), 0xA0);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.SpuLastClock), 0xA4);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.PlainDmaCounter0), 0xA8);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.PlainDmaCounter1), 0xAC);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.AdmaPendingMadr0), 0xB0);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.AdmaPendingMadr1), 0xB4);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.AdmaPendingBytes0), 0xB8);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.AdmaPendingBytes1), 0xBC);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.AdmaInputPosWrite0), 0xC0);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.AdmaInputPosWrite1), 0xC4);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.AdmaDataTransferred0), 0xC8);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.AdmaDataTransferred1), 0xCC);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.AdmaFlags), 0xD0);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.DcLastInL), 0xD4);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.DcLastInR), 0xD8);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.DcLastOutL), 0xDC);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.DcLastOutR), 0xE0);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.SpdifIrq), 0xE4);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.SpdifOut), 0xE8);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.SpdifMode), 0xEA);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.SpdifMedia), 0xEC);
            Off<Spu2RuntimeState>(nameof(Spu2RuntimeState.SpdifProtect), 0xEE);

            Off<SPU2VoiceRegs>(nameof(SPU2VoiceRegs.VOLL), 0x00);
            Off<SPU2VoiceRegs>(nameof(SPU2VoiceRegs.VOLR), 0x02);
            Off<SPU2VoiceRegs>(nameof(SPU2VoiceRegs.PITCH), 0x04);
            Off<SPU2VoiceRegs>(nameof(SPU2VoiceRegs.ADSR1), 0x06);
            Off<SPU2VoiceRegs>(nameof(SPU2VoiceRegs.ADSR2), 0x08);
            Off<SPU2VoiceRegs>(nameof(SPU2VoiceRegs.ENVX), 0x0A);
            Off<SPU2VoiceRegs>(nameof(SPU2VoiceRegs.VOLXL), 0x0C);
            Off<SPU2VoiceRegs>(nameof(SPU2VoiceRegs.VOLXR), 0x0E);
        }

        // Offline tools only: the block decoder alone, called as the module calls it
        // (RCX ram, EDX address, R8 the voice state).
        internal static nint BuildStandaloneDecodeBlock(short[] gauss)
        {
            InitializeNativeTables(gauss);
            X64Emitter x = new X64Emitter();
            EmitDecodeBlock(x, (long)_f0Native, (long)_f1Native);
            return (nint)JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
        }

        private static void InitializeNativeTables(short[] gauss)
        {
            if (_nativeTablesReady)
                return;

            nuint gaussBytes = 256 * 4 * sizeof(short);
            _gaussNative = (short*)System.Runtime.InteropServices.NativeMemory.Alloc(gaussBytes);
            _f0Native = (int*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(F0.Length * sizeof(int)));
            _f1Native = (int*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(F1.Length * sizeof(int)));
            _counterIncNative = (int*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(CounterIncTable.Length * sizeof(int)));
            _levelShiftNative = (int*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(LevelShiftTable.Length * sizeof(int)));

            for (int i = 0; i < 256; i++)
            {
                _gaussNative[i * 4 + 0] = gauss[0x0FF - i];
                _gaussNative[i * 4 + 1] = gauss[0x1FF - i];
                _gaussNative[i * 4 + 2] = gauss[0x100 + i];
                _gaussNative[i * 4 + 3] = gauss[i];
            }
            _reverbFirNative = (short*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(80 * sizeof(short));
            for (int i = 0; i < 39; i++)
            {
                _reverbFirNative[i] = (short)SPU2Core.ReverbCoefficients[i];
                _reverbFirNative[40 + i] = (short)System.Math.Min(32767, SPU2Core.ReverbCoefficients[i] * 2);
            }
            for (int i = 0; i < F0.Length; i++)
                _f0Native[i] = F0[i];
            for (int i = 0; i < F1.Length; i++)
                _f1Native[i] = F1[i];
            for (int i = 0; i < CounterIncTable.Length; i++)
                _counterIncNative[i] = CounterIncTable[i];
            for (int i = 0; i < LevelShiftTable.Length; i++)
                _levelShiftNative[i] = LevelShiftTable[i];

            counterIncBase = (long)_counterIncNative;
            levelShiftBase = (long)_levelShiftNative;
            _nativeTablesReady = true;
        }

        // Private SPU2-native ABI call inside the single emitted slab. None of these helpers
        // calls an external Win64 function, so Win64's 32-byte shadow area is unnecessary.
        // A raw E8 rel32 is both the complete call sequence and the escape guard: targets
        // must already exist earlier in this same allocation.
        private static void EmitNativeCall(X64Emitter x, int targetOffset)
        {
            int callStart = x.Position;

            if (targetOffset < 0 || targetOffset >= callStart)
                throw new System.InvalidOperationException(
                    $"SPU2 x86 internal CALL escaped native slab ordering: target=0x{targetOffset:X}, call=0x{callStart:X}.");

            long rel64 = (long)targetOffset - (callStart + 5L);
            if (rel64 < int.MinValue || rel64 > int.MaxValue)
                throw new System.InvalidOperationException("SPU2 x86 internal CALL is outside rel32 range.");
            int rel = (int)rel64;

            x.Code.Add(0xE8);
            x.Code.Add((byte)rel);
            x.Code.Add((byte)(rel >> 8));
            x.Code.Add((byte)(rel >> 16));
            x.Code.Add((byte)(rel >> 24));
        }

        // ==================================================================================
        //  One voice, one sample.
        //
        //  RCX state, RDX regs, R9 envelope accumulator, R10 sampleIndex,
        //  R11 adsrActive then gaussIndex, RSI noise, RDI pitch modulation input. R15 is
        //  pinned by MixAllVoices to the Gaussian table for the complete 48-voice batch.
        //
        //  The common path preserves only RSI/RDI. ADPCM-boundary pointer preservation and
        //  ADSR's R12 scratch save are paid only on those rare paths.
        //
        //  The envelope, volume sweeps, pitch modulation AND ADPCM block crossings all run
        //  here. Block crossing calls only the emitted AdvanceBlockX86 helper.
        //
        //  The fourth argument is the previous voice's output for pitch modulation, or
        //  int.MinValue when modulation cannot apply -- voice 0 has no predecessor.
        // ==================================================================================
        private static void EmitSampleVoice(X64Emitter x, int advanceBlockOffset)
        {
            // Private mixer ABI: R15 permanently carries the Gaussian table base for the
            // complete 48-voice batch. Only noise and predecessor modulation must survive
            // the volatile arithmetic below, so preserve exactly two nonvolatile registers.
            x.Push(RSI);
            x.Push(RDI);
            x.MovReg32Reg32(RSI, R8);                        // noise
            x.MovReg32Reg32(RDI, R9);                        // pitch modulation input

            // The managed routine clears this on entry and only the savestate reads it;
            // no block is advanced here, so it can only be false.
            x.Mov32(RAX, RCX, VoiceOffset.Flags);
            x.And32Imm(RAX, ~Spu2VoiceState.FlagHitIrqAddress);
            x.MovMem32(RCX, VoiceOffset.Flags, RAX);

            // ---- sampleIndex = counter >> 12; cross blocks entirely in native x64 ----
            x.Mov32(R10, RCX, VoiceOffset.Counter);
            x.Shr32Imm(R10, 12);
            int blockCheck = x.Position;
            x.Cmp32Imm(R10, 27);
            int blocksDone = x.JleRel32Placeholder();
            {
                // Only the rare ADPCM-boundary path needs RCX/RDX across the helper.
                // Save them here instead of making every voice sample preserve R12/R13.
                x.Push(RCX);
                x.Push(RDX);
                x.MovReg32Reg32(R8, R10);
                EmitNativeCall(x, advanceBlockOffset);
                x.MovReg32Reg32(R10, RAX);
                x.Pop(RDX);
                x.Pop(RCX);
                int again = x.JmpRel32Placeholder();
                x.PatchRel32(again, blockCheck);
            }
            x.PatchRel32(blocksDone, x.Position);

            // ---- the envelope, in full -----------------------------------------------
            EmitUpdateAdsr(x);

            // ---- the envelope sample -------------------------------------------------
            x.Xor32RegReg(R9, R9);
            x.Cmp32Imm(R11, 0);
            int notVoiced = x.JzRel32Placeholder();
            // Read adjacent source samples, including the tail preceding this block. Only a
            // voiced sample reads them (the Gaussian below), and every sample gathers them
            // afresh from the decoded block -- here and in the managed Voice.Sample -- so a
            // voice with its envelope off has nothing to gather.
            // XMM0 = the four samples as words, oldest first.
            x.Cmp32Imm(R10, 3);
            int fromTail = x.JlRel32Placeholder();
            x.MovReg32Reg32(R8, R10);
            x.Shl64Imm(R8, 1);
            x.Add64RegReg(R8, RCX);
            x.MovqLoad(0, R8, VoiceOffset.DecodedBlock - 6);
            int gathered = x.Position;

            // SampleHistory, newest first.
            x.Pmovsxwd(1, 0);
            x.Pshufd(1, 1, 0x1B);
            x.MovdquStore(RCX, VoiceOffset.SampleHistory, 1);
            x.MovMem32(RCX, VoiceOffset.PreviousSampleIndex, R10);

            // The coefficient row of (counter >> 4) & 0xFF, eight bytes a row.
            x.Mov32(R11, RCX, VoiceOffset.Counter);
            x.Shr32Imm(R11, 1);
            x.And32Imm(R11, 0xFF << 3);
            x.Add64RegReg(R11, R15);
            x.MovqLoad(1, R11, 0);

            // Each product shifted on its own, then the sum.
            x.MovdquReg(2, 0);
            x.Pmullw(0, 1);
            x.Pmulhw(2, 1);
            x.Punpcklwd(0, 2);
            x.PsradImm(0, 15);
            x.Pshufd(1, 0, 0x4E);
            x.Paddd(0, 1);
            x.Pshufd(1, 0, 0xB1);
            x.Paddd(0, 1);
            x.MovdReg32FromXmm(R9, 0);

            EmitClamp16(x, R9, R8);

            // A noise voice substitutes the core's noise sample wholesale.
            x.Mov32(RAX, RCX, VoiceOffset.Flags);
            x.Test32Imm(RAX, Spu2VoiceState.FlagNoise);
            int notNoise = x.JzRel32Placeholder();
            x.MovReg32Reg32(R9, RSI);
            x.PatchRel32(notNoise, x.Position);

            x.MovMem32(RCX, VoiceOffset.CurrentSample, R9);

            // envSample = KeyOn ? clamp16((output * ENVX) >> 15) : 0
            x.Mov32(RAX, RCX, VoiceOffset.Flags);
            x.Test32Imm(RAX, Spu2VoiceState.FlagKeyOn);
            int noKey = x.JzRel32Placeholder();
            x.Movzx32FromMem16(RAX, RDX, RegEnvx);
            x.Imul32RegReg(R9, RAX);
            x.Sar32Imm(R9, 15);
            EmitClamp16(x, R9, R8);
            int haveEnv = x.JmpRel32Placeholder();
            x.PatchRel32(noKey, x.Position);
            x.Xor32RegReg(R9, R9);
            x.PatchRel32(haveEnv, x.Position);

            x.PatchRel32(notVoiced, x.Position);

            // The envelope sample is parked before the sweeps run, which frees the
            // accumulator for them; no sweep reads it, so the order is the managed one.
            x.MovMem32(RCX, VoiceOffset.OutX, R9);

            // ---- the volume sweeps step every sample regardless ----------------------
            EmitVolumeSlide(x, VoiceOffset.VolLReg, VoiceOffset.VolLCounter, VoiceOffset.VolLValue);
            EmitVolumeSlide(x, VoiceOffset.VolRReg, VoiceOffset.VolRCounter, VoiceOffset.VolRValue);

            x.Mov32(RAX, RCX, VoiceOffset.VolLValue);
            x.MovMem16FromReg16(RDX, RegVolxl, RAX);
            x.Mov32(RAX, RCX, VoiceOffset.VolRValue);
            x.MovMem16FromReg16(RDX, RegVolxr, RAX);

            // ---- counter += pitch, and remember where the cursor was -----------------
            x.Movzx32FromMem16(RAX, RDX, RegPitch);
            x.And32Imm(RAX, 0x3FFF);

            x.Mov32(R8, RCX, VoiceOffset.Flags);
            x.Test32Imm(R8, Spu2VoiceState.FlagModulated);
            int noModulation = x.JzRel32Placeholder();
            x.Cmp32Imm(RDI, int.MinValue);
            int noPredecessor = x.JzRel32Placeholder();
            {
                // The previous voice's output bends this one's pitch, clamped to the
                // register's own range.
                x.MovReg32Reg32(R8, RDI);
                x.Add32Imm(R8, 32768);
                x.Imul32RegReg(RAX, R8);
                x.Sar32Imm(RAX, 15);
                x.Xor32RegReg(R8, R8);
                x.Cmp32Imm(RAX, 0);
                x.Cmovl32RegReg(RAX, R8);
                x.MovReg32Imm32(R8, 0x3FFF);
                x.Cmp32RegReg(RAX, R8);
                x.Cmovg32RegReg(RAX, R8);
            }
            x.PatchRel32(noModulation, x.Position);
            x.PatchRel32(noPredecessor, x.Position);

            x.Mov32(R8, RCX, VoiceOffset.Counter);
            x.Add32RegReg(R8, RAX);
            x.MovMem32(RCX, VoiceOffset.Counter, R8);

            x.Mov32(RAX, RCX, VoiceOffset.OutX);
            EmitEpilogue(x);
            x.Ret();

            // The first three samples of a block: the tail of the one before, then this one's
            // start, moved down to the sample's own window.
            x.PatchRel32(fromTail, x.Position);
            x.MovqLoad(0, RCX, VoiceOffset.PreviousBlockTail);
            x.Pslldq(0, 2);
            x.MovqLoad(1, RCX, VoiceOffset.DecodedBlock);
            x.Punpcklqdq(0, 1);
            x.Psrldq(0, 2);
            x.Cmp32Imm(R10, 1);
            x.PatchRel32(x.JlRel32Placeholder(), gathered);
            x.Psrldq(0, 2);
            x.Cmp32Imm(R10, 1);
            x.PatchRel32(x.JeRel32Placeholder(), gathered);
            x.Psrldq(0, 2);
            x.PatchRel32(x.JmpRel32Placeholder(), gathered);
        }

        private static void EmitEpilogue(X64Emitter x)
        {
            x.Pop(RDI);
            x.Pop(RSI);
        }

        // ==================================================================================
        //  One ADPCM block.
        //
        //  RCX shift (CL), RDX payload end, RDI payload cursor, R8 state, R9 output cursor,
        //  R10 f0, R11 f1, RBX hist1, RSI hist2, R12/R13 nibble scratch, R14 current byte.
        //
        //  Nothing touches the stack inside the loop; the filter term is computed before the
        //  scaled nibble so neither has to be spilled, and the cursor walks the payload
        //  instead of recomputing base+index per byte.
        // ==================================================================================
        private static void EmitDecodeBlock(X64Emitter x, long f0Base, long f1Base)
        {
            x.Push(RBX);
            x.Push(RSI);
            x.Push(RDI);
            x.Push(R12);
            x.Push(R13);
            x.Push(R14);

            // RDI = block base = ram + address
            x.MovReg32Reg32(RAX, RDX);
            x.Add64RegReg(RAX, RCX);
            x.MovReg64Reg64(RDI, RAX);

            for (int i = 0; i < 3; i++)
            {
                x.Movsx32FromMem16(RAX, R8, VoiceOffset.DecodedBlock + (25 + i) * 2);
                x.MovMem16FromReg16(R8, VoiceOffset.PreviousBlockTail + i * 2, RAX);
            }

            // header: shift into CL (the nibble scale is a variable shift), filter clamped
            // to 4 because the tables only have five entries.
            x.Movzx32FromMem8(RAX, RDI, 0);
            x.MovReg32Reg32(RCX, RAX);
            x.And32Imm(RCX, 0x0F);
            x.Shr32Imm(RAX, 4);
            x.And32Imm(RAX, 0x07);
            x.MovReg32Imm32(R12, 4);
            x.Cmp32Imm(RAX, 4);
            x.Cmovg32RegReg(RAX, R12);

            // R10 = F0[filter], R11 = F1[filter]
            x.MovReg32Reg32(R13, RAX);
            x.Shl64Imm(R13, 2);
            x.MovReg64Imm64(R10, f0Base);
            x.Add64RegReg(R10, R13);
            x.Mov32(R10, R10, 0);
            x.MovReg64Imm64(R11, f1Base);
            x.Add64RegReg(R11, R13);
            x.Mov32(R11, R11, 0);

            // carry history, output cursor, payload window
            x.Mov32(RBX, R8, VoiceOffset.Hist1);
            x.Mov32(RSI, R8, VoiceOffset.Hist2);
            x.MovReg64Reg64(R9, R8);
            x.Add64Imm(R9, VoiceOffset.DecodedBlock);
            x.Add64Imm(RDI, 2);                              // first payload byte
            x.MovReg64Reg64(RDX, RDI);
            x.Add64Imm(RDX, 14);                             // one past the last

            var saturations = new System.Collections.Generic.List<(int Jump, int Back)>(2);
            int loopTop = x.Position;
            x.Movzx32FromMem8(R14, RDI, 0);

            x.MovReg32Reg32(RAX, R14);
            x.And32Imm(RAX, 0x0F);
            EmitDecodeNibble(x, saturations);

            x.MovReg32Reg32(RAX, R14);
            x.Shr32Imm(RAX, 4);
            EmitDecodeNibble(x, saturations);

            x.Add64Imm(RDI, 1);
            x.Cmp64RegReg(RDI, RDX);
            x.PatchRel32(x.JlRel32Placeholder(), loopTop);

            x.MovMem32(R8, VoiceOffset.Hist1, RBX);
            x.MovMem32(R8, VoiceOffset.Hist2, RSI);

            x.Pop(R14);
            x.Pop(R13);
            x.Pop(R12);
            x.Pop(RDI);
            x.Pop(RSI);
            x.Pop(RBX);
            x.Ret();

            // A sample past 16 bits: the clamp, then back into the loop. Out of the loop body
            // so the common sample's chain to the next one carries no clamp at all.
            foreach (var (jump, back) in saturations)
            {
                x.PatchRel32(jump, x.Position);
                EmitClamp16(x, R13, R12);
                x.PatchRel32(x.JmpRel32Placeholder(), back);
            }
        }

        // EAX = nibble in, one decoded sample out. Advances R9 by one short.
        //
        // sample = clamp16(s + ((hist1*f0 + hist2*f1) >> 6)) with s the scaled nibble. s is
        // whole, so s << 6 is a multiple of 64 and joins the sum before the shift without
        // changing the result: (hist1*f0 + (hist2*f1 + (s << 6))) >> 6. Everything but
        // hist1*f0 is known a sample early, so one sample hands the next only
        // imul -> add -> sar; the clamp is a test that does not feed the next sample unless
        // it saturates (taken out of line).
        private static void EmitDecodeNibble(X64Emitter x, System.Collections.Generic.List<(int Jump, int Back)> saturations)
        {
            // s = (short)((nibble << 12) & 0xF000) >> shift, then << 6
            x.Shl32Imm(RAX, 28);
            x.Sar32Imm(RAX, 16);                             // the nibble as a signed 16-bit high nibble
            x.Sar32Cl(RAX);
            x.Shl32Imm(RAX, 6);
            x.MovReg32Reg32(R12, RSI);
            x.Imul32RegReg(R12, R11);                        // hist2 * f1
            x.Add32RegReg(R12, RAX);

            x.MovReg32Reg32(R13, RBX);
            x.Imul32RegReg(R13, R10);                        // hist1 * f0
            x.Add32RegReg(R13, R12);
            x.Sar32Imm(R13, 6);

            x.Lea64(RAX, R13, 0x8000);
            x.Cmp32Imm(RAX, 0xFFFF);
            int saturated = x.JaRel32Placeholder();
            int back = x.Position;
            saturations.Add((saturated, back));

            // hist2 = hist1; hist1 = sample
            x.MovReg32Reg32(RSI, RBX);
            x.MovReg32Reg32(RBX, R13);

            x.MovMem16FromReg16(R9, 0, R13);
            x.Add64Imm(R9, 2);
        }

        // Branchless: audio samples do not predict, so a mispredict per clamp costs more
        // than the two cmovs.
        private static void EmitClamp16(X64Emitter x, X64Reg value, X64Reg scratch)
        {
            x.MovReg32Imm32(scratch, short.MaxValue);
            x.Cmp32RegReg(value, scratch);
            x.Cmovg32RegReg(value, scratch);
            x.MovReg32Imm32(scratch, short.MinValue);
            x.Cmp32RegReg(value, scratch);
            x.Cmovl32RegReg(value, scratch);
        }
    }
}
