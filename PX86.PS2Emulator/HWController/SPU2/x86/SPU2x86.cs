using PX86;
namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class SPU2
    {
        // Complete emitted mixer frame. This is deliberately the ONLY native entry
        // published to managed SPU2 code. DecodeBlock/AdvanceBlock/SampleVoice/MixVoices
        // are private labels inside the single emitted slab and can only be reached by
        // native CALL rel32. There is therefore no managed surface from which the hot
        // voice/decode helpers can accidentally be invoked as individual CLR transitions.
        //
        // This entry owns KON/KOFF, all 48 voices, block advance, loop/end handling, IRQ
        // probes, ADPCM decode, ADSR, volume sweeps, Gaussian interpolation, pitch
        // modulation, both core mixers, routing, noise, RAM taps and final clamp.
        //
        // Complete emitted mixer frame. This is the only native entry the managed audio
        // scheduler needs per generated sample: KON/KOFF, 48 voices, both core mixers,
        // noise, routing, RAM taps/IRQ probes, volume and final clamp all stay in x64.
        internal delegate* unmanaged[SuppressGCTransition]<void> MixFrameX86;
        internal delegate* unmanaged[SuppressGCTransition]<int, uint> AdvanceNativeX86;

        // One emitted module owns every helper above. These are raw setup-time addresses,
        // not properties/getters and not managed callbacks. x86MixFrame can be cached by
        // any other native/JIT caller that wants to jump directly into the SPU2 mixer.
        internal nint X86CodeBase;
        internal int X86CodeSize;
        internal nint x86MixFrame;
        internal nint x86Advance;

        // Which public Advance entry the host uses. The managed implementation remains
        // the reference path; AdvanceX86 selects the emitted voice batch for that update.
        public bool x86Mode = true;

        // Per-update path selector only. It is never read by emitted code and never used
        // as a callback/fallback gate inside native execution.
        internal bool runningNative;
    }
}
