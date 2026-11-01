using PX86;
namespace PX86.PS2Emulator.HWController
{
    // ==================================================================================
    //  SPU2 state, blittable.
    //
    //  SPU2 is a processing core: 48 voices advanced at 48 kHz, every sample, forever.
    //  That is ~2.3M voice updates a second and it is all arithmetic over a fixed set of
    //  counters -- exactly the shape that wants to be emitted rather than walked through
    //  managed objects. This block is the prerequisite: one copy of every value the voice
    //  loop touches, at a stable address, laid out so emitted code can reach it with a
    //  base register and a displacement.
    //
    //  The managed SPU2Voice / SPU2Core members become properties over this, never
    //  mirrors of it, so the interpreter, the savestate and the emitted path all read and
    //  write the same words.
    // ==================================================================================

    // Per-voice. 24 per core, two cores.
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Explicit, Size = 0xC0)]
    internal unsafe struct Spu2VoiceState
    {
        // ---- sample / interpolation cursor ----
        [System.Runtime.InteropServices.FieldOffset(0x00)] public uint Counter;
        [System.Runtime.InteropServices.FieldOffset(0x04)] public int PreviousSampleIndex;
        [System.Runtime.InteropServices.FieldOffset(0x08)] public fixed int SampleHistory[4];
        [System.Runtime.InteropServices.FieldOffset(0x18)] public uint CurrentAddress;
        [System.Runtime.InteropServices.FieldOffset(0x1C)] public int CurrentSample;

        // ---- outputs ----
        [System.Runtime.InteropServices.FieldOffset(0x20)] public int OutX;

        // ---- ADSR ----
        [System.Runtime.InteropServices.FieldOffset(0x24)] public int Phase;
        [System.Runtime.InteropServices.FieldOffset(0x28)] public int AdsrCounter;
        [System.Runtime.InteropServices.FieldOffset(0x2C)] public int AdsrCycles;
        [System.Runtime.InteropServices.FieldOffset(0x30)] public int AdsrCyclesReload;
        [System.Runtime.InteropServices.FieldOffset(0x34)] public int AdsrLevelStep;
        [System.Runtime.InteropServices.FieldOffset(0x38)] public int AdsrSustainLevel;
        [System.Runtime.InteropServices.FieldOffset(0x3C)] public int AdsrTarget;
        [System.Runtime.InteropServices.FieldOffset(0x40)] public int AdsrShift;
        [System.Runtime.InteropServices.FieldOffset(0x44)] public int AdsrStep;

        // ---- one word of booleans, so the emitted path tests bits instead of bytes ----
        [System.Runtime.InteropServices.FieldOffset(0x48)] public int Flags;

        // ---- volume slides: reg / counter / value, left then right ----
        [System.Runtime.InteropServices.FieldOffset(0x4C)] public ushort VolLReg;
        [System.Runtime.InteropServices.FieldOffset(0x50)] public uint VolLCounter;
        [System.Runtime.InteropServices.FieldOffset(0x54)] public int VolLValue;
        [System.Runtime.InteropServices.FieldOffset(0x58)] public ushort VolRReg;
        [System.Runtime.InteropServices.FieldOffset(0x5C)] public uint VolRCounter;
        [System.Runtime.InteropServices.FieldOffset(0x60)] public int VolRValue;

        // ---- the decoded ADPCM block this voice is playing out of ----
        [System.Runtime.InteropServices.FieldOffset(0x64)] public fixed short DecodedBlock[28];

        // ADPCM decode history, carried across blocks. Here so the emitted decoder reads
        // and writes it in place rather than through by-ref arguments.
        [System.Runtime.InteropServices.FieldOffset(0xA0)] public int Hist1;
        [System.Runtime.InteropServices.FieldOffset(0xA4)] public int Hist2;

        // Host-stable identity used by the emitted block-advance path. These occupy
        // the padding that was already present in the 0xC0 voice slot, so the stride
        // does not change. They are initialized once and never mirrored elsewhere.
        [System.Runtime.InteropServices.FieldOffset(0xA8)] public int VoiceIndex;
        [System.Runtime.InteropServices.FieldOffset(0xAC)] public int CoreId;
        [System.Runtime.InteropServices.FieldOffset(0xB0)] public fixed short PreviousBlockTail[3];

        internal const int FlagKeyOn = 1 << 0;
        internal const int FlagNoise = 1 << 1;
        internal const int FlagModulated = 1 << 2;
        internal const int FlagHitIrqAddress = 1 << 3;
        internal const int FlagEndReached = 1 << 4;
        internal const int FlagLoopStart = 1 << 5;
        internal const int FlagLoop = 1 << 6;
        internal const int FlagLoopEnd = 1 << 7;
        internal const int FlagLoopMode = 1 << 8;
        internal const int FlagAdsrExponential = 1 << 9;
        internal const int FlagAdsrDecrease = 1 << 10;
    }

    // Per-core. The voice gates were four bool[24]; as bitmasks the mixer's per-voice
    // test is one AND, and emitted code can consume them directly.
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Explicit, Size = 0x500)]
    internal unsafe struct Spu2CoreState
    {
        [System.Runtime.InteropServices.FieldOffset(0x00)] public uint VoiceDryL;
        [System.Runtime.InteropServices.FieldOffset(0x04)] public uint VoiceDryR;
        [System.Runtime.InteropServices.FieldOffset(0x08)] public uint VoiceWetL;
        [System.Runtime.InteropServices.FieldOffset(0x0C)] public uint VoiceWetR;

        [System.Runtime.InteropServices.FieldOffset(0x10)] public int CoreId;
        [System.Runtime.InteropServices.FieldOffset(0x14)] public int IrqPending;
        [System.Runtime.InteropServices.FieldOffset(0x18)] public int FxEnable;

        [System.Runtime.InteropServices.FieldOffset(0x1C)] public short MasterVolL;
        [System.Runtime.InteropServices.FieldOffset(0x1E)] public short MasterVolR;
        [System.Runtime.InteropServices.FieldOffset(0x20)] public short EffectVolL;
        [System.Runtime.InteropServices.FieldOffset(0x22)] public short EffectVolR;
        [System.Runtime.InteropServices.FieldOffset(0x24)] public short ExternalVolL;
        [System.Runtime.InteropServices.FieldOffset(0x26)] public short ExternalVolR;
        [System.Runtime.InteropServices.FieldOffset(0x28)] public short InputVolL;
        [System.Runtime.InteropServices.FieldOffset(0x2A)] public short InputVolR;

        // Twelve MMIX gates packed into one word. See SPU2Core.Gate().
        [System.Runtime.InteropServices.FieldOffset(0x2C)] public uint MixGates;
        [System.Runtime.InteropServices.FieldOffset(0x30)] public int NoiseClock;
        [System.Runtime.InteropServices.FieldOffset(0x34)] public uint NoiseCount;
        [System.Runtime.InteropServices.FieldOffset(0x38)] public uint NoiseOut;
        [System.Runtime.InteropServices.FieldOffset(0x40)] public ushort MasterLReg;
        [System.Runtime.InteropServices.FieldOffset(0x44)] public uint MasterLCounter;
        [System.Runtime.InteropServices.FieldOffset(0x48)] public int MasterLValue;
        [System.Runtime.InteropServices.FieldOffset(0x4C)] public ushort MasterRReg;
        [System.Runtime.InteropServices.FieldOffset(0x50)] public uint MasterRCounter;
        [System.Runtime.InteropServices.FieldOffset(0x54)] public int MasterRValue;
        [System.Runtime.InteropServices.FieldOffset(0x58)] public uint ReverbCycles;
        [System.Runtime.InteropServices.FieldOffset(0x5C)] public uint ReverbPosition;
        // Four duplicated 64-sample rings: down L/R, up L/R.
        [System.Runtime.InteropServices.FieldOffset(0x60)] public fixed short ReverbHistory[512];
        // Native-only scratch: fourteen addresses, fourteen source samples, four writes.
        [System.Runtime.InteropServices.FieldOffset(0x460)] public fixed int ReverbScratch[32];
    }

    // Authoritative SPU2-internal state shared by the managed reference path and emitted x64.
    // This is emulation state, not backend state: both execution engines read/write these exact
    // words directly. It contains no managed references and no callback/function pointers.
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Explicit, Size = 0xF0)]
    internal unsafe struct Spu2RuntimeState
    {
        internal const uint AdmaNoRefill = 0xFFFFu;

        [System.Runtime.InteropServices.FieldOffset(0x00)] public uint EventFlags;
        [System.Runtime.InteropServices.FieldOffset(0x04)] public uint OutPos;
        [System.Runtime.InteropServices.FieldOffset(0x08)] public int Noise0;
        [System.Runtime.InteropServices.FieldOffset(0x0C)] public int Noise1;

        [System.Runtime.InteropServices.FieldOffset(0x10)] public int Core0DryL;
        [System.Runtime.InteropServices.FieldOffset(0x14)] public int Core0DryR;
        [System.Runtime.InteropServices.FieldOffset(0x18)] public int Core0WetL;
        [System.Runtime.InteropServices.FieldOffset(0x1C)] public int Core0WetR;

        [System.Runtime.InteropServices.FieldOffset(0x20)] public int Core1DryL;
        [System.Runtime.InteropServices.FieldOffset(0x24)] public int Core1DryR;
        [System.Runtime.InteropServices.FieldOffset(0x28)] public int Core1WetL;
        [System.Runtime.InteropServices.FieldOffset(0x2C)] public int Core1WetR;

        [System.Runtime.InteropServices.FieldOffset(0x30)] public uint KeyOn0;
        [System.Runtime.InteropServices.FieldOffset(0x34)] public uint KeyOn1;
        [System.Runtime.InteropServices.FieldOffset(0x38)] public uint KeyOff0;
        [System.Runtime.InteropServices.FieldOffset(0x3C)] public uint KeyOff1;

        [System.Runtime.InteropServices.FieldOffset(0x40)] public int Adma0L;
        [System.Runtime.InteropServices.FieldOffset(0x44)] public int Adma0R;
        [System.Runtime.InteropServices.FieldOffset(0x48)] public int Adma1L;
        [System.Runtime.InteropServices.FieldOffset(0x4C)] public int Adma1R;
        [System.Runtime.InteropServices.FieldOffset(0x50)] public int PlayMode;
        [System.Runtime.InteropServices.FieldOffset(0x54)] public int CddaL;
        [System.Runtime.InteropServices.FieldOffset(0x58)] public int CddaR;

        [System.Runtime.InteropServices.FieldOffset(0x5C)] public int Left;
        [System.Runtime.InteropServices.FieldOffset(0x60)] public int Right;
        [System.Runtime.InteropServices.FieldOffset(0x64)] public int LastCore1InputL;
        [System.Runtime.InteropServices.FieldOffset(0x68)] public int LastCore1InputR;
        [System.Runtime.InteropServices.FieldOffset(0x6C)] public int LastCore1VoiceDryL;
        [System.Runtime.InteropServices.FieldOffset(0x70)] public int LastCore1VoiceDryR;
        [System.Runtime.InteropServices.FieldOffset(0x74)] public int LastCore1VoiceWetL;
        [System.Runtime.InteropServices.FieldOffset(0x78)] public int LastCore1VoiceWetR;
        [System.Runtime.InteropServices.FieldOffset(0x7C)] public int LastCore1PreMasterL;
        [System.Runtime.InteropServices.FieldOffset(0x80)] public int LastCore1PreMasterR;

        // Native frame-mixer scratch. Host-transient only; never serialized. Keeping these
        // in the same unmanaged handoff block avoids stack spills and managed temporaries.
        [System.Runtime.InteropServices.FieldOffset(0x84)] public int Scratch0;
        [System.Runtime.InteropServices.FieldOffset(0x88)] public int Scratch1;
        [System.Runtime.InteropServices.FieldOffset(0x8C)] public int Scratch2;
        [System.Runtime.InteropServices.FieldOffset(0x90)] public int Scratch3;
        [System.Runtime.InteropServices.FieldOffset(0x94)] public int Scratch4;
        [System.Runtime.InteropServices.FieldOffset(0x98)] public int Scratch5;
        [System.Runtime.InteropServices.FieldOffset(0x9C)] public int Scratch6;

        // Native AdvanceX86 scheduler / DMA state. These are authoritative for both the
        // managed reference implementation and the emitted backend, so entering x64 never
        // requires a managed state marshaling pass.
        [System.Runtime.InteropServices.FieldOffset(0xA0)] public uint SpuClock;
        [System.Runtime.InteropServices.FieldOffset(0xA4)] public uint SpuLastClock;
        [System.Runtime.InteropServices.FieldOffset(0xA8)] public int PlainDmaCounter0;
        [System.Runtime.InteropServices.FieldOffset(0xAC)] public int PlainDmaCounter1;
        [System.Runtime.InteropServices.FieldOffset(0xB0)] public uint AdmaPendingMadr0;
        [System.Runtime.InteropServices.FieldOffset(0xB4)] public uint AdmaPendingMadr1;
        [System.Runtime.InteropServices.FieldOffset(0xB8)] public uint AdmaPendingBytes0;
        [System.Runtime.InteropServices.FieldOffset(0xBC)] public uint AdmaPendingBytes1;
        [System.Runtime.InteropServices.FieldOffset(0xC0)] public uint AdmaInputPosWrite0;
        [System.Runtime.InteropServices.FieldOffset(0xC4)] public uint AdmaInputPosWrite1;
        [System.Runtime.InteropServices.FieldOffset(0xC8)] public uint AdmaDataTransferred0;
        [System.Runtime.InteropServices.FieldOffset(0xCC)] public uint AdmaDataTransferred1;
        [System.Runtime.InteropServices.FieldOffset(0xD0)] public uint AdmaFlags;

        // Persistent internal state which is not part of the public SPU2 register image.
        // Kept here so managed/native execution can be switched at any Advance boundary
        // without copying or reconstructing backend-owned shadow variables.
        [System.Runtime.InteropServices.FieldOffset(0xD4)] public float DcLastInL;
        [System.Runtime.InteropServices.FieldOffset(0xD8)] public float DcLastInR;
        [System.Runtime.InteropServices.FieldOffset(0xDC)] public float DcLastOutL;
        [System.Runtime.InteropServices.FieldOffset(0xE0)] public float DcLastOutR;
        [System.Runtime.InteropServices.FieldOffset(0xE4)] public uint SpdifIrq;
        [System.Runtime.InteropServices.FieldOffset(0xE8)] public ushort SpdifOut;
        [System.Runtime.InteropServices.FieldOffset(0xEA)] public ushort SpdifMode;
        [System.Runtime.InteropServices.FieldOffset(0xEC)] public ushort SpdifMedia;
        [System.Runtime.InteropServices.FieldOffset(0xEE)] public ushort SpdifProtect;

        internal const uint AdmaInProgress0 = 1u << 0;
        internal const uint AdmaInProgress1 = 1u << 1;
        internal const uint DmaIrqPending0 = 1u << 2;
        internal const uint DmaIrqPending1 = 1u << 3;
        internal const uint EventSpuIrq0 = 1u << 0;
        internal const uint EventSpuIrq1 = 1u << 1;
        internal const uint EventDma4Complete = 1u << 2;
        internal const uint EventDma7Complete = 1u << 3;
    }

}
