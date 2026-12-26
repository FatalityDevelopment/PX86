using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Runtime.CompilerServices;

namespace PX86.PS2Emulator.HWController
{
    internal sealed partial class Vif
    {
        // ============================================================================
        //  VU execution modes. SetVuMode(vu0Mode, vu1Mode) is the single authority.
        //
        //  0 -> interpreter
        //  1 -> CDI recompiler
        //  2 -> smartVU
        //  3 -> smartV2
        //
        //  The two arguments are the modes of VU0 and VU1 respectively. A selected
        //  backend is never substituted with another backend.
        // ============================================================================
        // Native so emitted VIF0 code can test it: SchedulerNative[6].
        private unsafe int vu0Mode { get => SchedulerNative[6]; set => SchedulerNative[6] = value; }
        private unsafe int vu1Mode { get => SchedulerNative[2]; set => SchedulerNative[2] = value; }

        public int Vu0Mode => vu0Mode;
        public int Vu1Mode => vu1Mode;

        /// <summary>
        /// vu0: 0 = interpreter, 1 = CDI, 2 = smartVU (runs on the CD chain), 3 = smartV2.
        /// vu1: 0 = interpreter, 1 = CDI, 2 = smartVU, 3 = smartV2.
        /// </summary>
        public unsafe void SetVuMode(int vu0, int vu1)
        {
            // The worker drives CDI or smartV2; any other VU1 backend runs as CDI.
            if (vu1ThreadMode && vu1 != 3)
                vu1 = 1;
            if ((uint)vu0 > 3u)
                throw new ArgumentOutOfRangeException(nameof(vu0));
            if ((uint)vu1 > 3u)
                throw new ArgumentOutOfRangeException(nameof(vu1));

            bool vu0Changed = vu0Mode != vu0;
            bool vu1Changed = vu1Mode != vu1;

            vu0Mode = vu0;
            vu1Mode = vu1;

            // A backend switch invalidates backend-owned cached entry state. Do not
            // carry a smart image pointer into CDI/interpreter or a CDI resident image
            // into another backend. The next program start resolves only the selected
            // backend's state.
            if (vu0Changed && linkedVu0 != null)
            {
                GetVu0MicroProgramCache(linkedVu0).SmartVuForgetCurrent();
                GetVu0MicroProgramCache(linkedVu0).SmartV2Vu0Withdraw();
                if (vu0Mode == 1)
                    GetVu0MicroProgramCache(linkedVu0).DiscardResidentVu0(linkedVu0);
            }

            if (vu1Changed && linkedVu1 != null)
            {
                // The worker may be inside the old backend's chain: hold it while the
                // backend-owned state changes hands.
                bool resumeWorker = linkedVu1.PauseVuThreadForState();
                GetVu1MicroProgramCache(linkedVu1).SmartVuForgetCurrent();
                GetVu1MicroProgramCache(linkedVu1).SmartV2Withdraw();
                if (vu1Mode == 1)
                    RebuildVu1Microcode(linkedVu1);
                if (resumeWorker)
                    linkedVu1.ResumeVuThreadAfterState();
            }

            // RunX86Chain and compiled EE macro blocks bake their VU entry targets.
            // RebuildChain also drops the EE block caches, so after this call mode 0
            // can only reach the interpreter, mode 1 only CDI, and mode 2 only smartVU.
            PX86.PS2Emulator.EE.JITx86.RebuildChain(vifNativeMode);
        }

        // "Fast VU Math" changes the code a VU program compiles to: everything smartV2 compiled
        // under the other setting goes, and what is in micro memory is compiled again when it
        // next runs. Between two slices only, as SetVuMode.
        public void SetVuFastMath(bool enabled)
        {
            if (VU.VU1.VU1_JITx86.VuFastMath == enabled && VU.VU0.VU0_V2.VuFastMath == enabled)
                return;
            bool resumeWorker = linkedVu1 != null && linkedVu1.PauseVuThreadForState();
            VU.VU1.VU1_JITx86.VuFastMath = enabled;
            VU.VU0.VU0_V2.VuFastMath = enabled;
            if (linkedVu0 != null)
                GetVu0MicroProgramCache(linkedVu0).SmartV2Vu0ResetCatalog();
            if (linkedVu1 != null)
                GetVu1MicroProgramCache(linkedVu1).SmartV2ResetCatalog();
            if (resumeWorker)
                linkedVu1.ResumeVuThreadAfterState();
        }

        public bool vu0InterpreterMode => vu0Mode == 0;
        public bool vu0CdMode => vu0Mode == 1;
        public bool vu0SmartVuMode => vu0Mode == 2;
        public bool vu0SmartV2Mode => vu0Mode == 3;
        public bool vu0RecompilerMode => vu0Mode != 0;
        // VU0's smartVU (2) still executes on the CD recompiler's chain, so both keep the
        // CD catalog and the CD chain's entrances; smartV2 (3) has its own of each.
        public bool vu0CdChainMode => vu0Mode == 1 || vu0Mode == 2;

        public bool vu1InterpreterMode => vu1Mode == 0;
        public bool vu1CdMode => vu1Mode == 1;
        public bool vu1SmartVuMode => vu1Mode == 2;
        public bool vu1SmartV2Mode => vu1Mode == 3;
        public bool vu1RecompilerMode => vu1Mode != 0;
        // VU1 executes on the worker: thread mode with a backend the worker drives.
        public bool vu1Threaded => vu1ThreadEnabled && (vu1Mode == 1 || vu1Mode == 3);

        //  VU1 on its own thread. OFF by default: with it down, every VU1 path is the
        //  one it is today. With it up, a program launch hands VU1 a copy of the EE's
        //  COUNT and a worker crunches cycles the EE has already retired, so VU1 can
        //  never run ahead in guest time. The worker drives CDI or smartV2 (each through
        //  its own worker entrance); smartVU is never routed through it.
        private unsafe bool vu1ThreadEnabled { get => SchedulerNative[3] != 0; set => SchedulerNative[3] = value ? 1 : 0; }
        public bool vu1ThreadMode
        {
            get => vu1ThreadEnabled;
            set
            {
                if (vu1ThreadEnabled == value)
                    return;
                linkedVu1?.StopVuThread();
                vu1ThreadEnabled = value;
                SetVuMode(vu0Mode, value ? (vu1Mode == 3 ? 3 : 1) : vu1Mode);
                if (value && linkedVu1?.Running == true)
                    linkedVu1.VuThreadLaunch();
                if (!value)
                    linkedVu1?.VuThreadPublishStop();
            }
        }

        //  VIF parser resumption. True means the EE chain's tail asks the emitted gate
        //  whether either unit needs servicing and only then calls into managed VIF;
        //  false leaves it to the managed pass in SystemAdvance. Passed to
        //  RebuildChain, which bakes the decision into the image.
        public bool vifNativeMode = true;

        public static Vif instance;

        // Hands a unit's emitted routines to the unit. Read32/Write32/Commit and the
        // UNPACK payload drain all run through these; the managed switches behind them
        // are the fallback for the cases a routine declines.
        internal unsafe void PublishNativeParser(int unit,
            delegate* unmanaged<uint*, int, int, int, byte*, int> parser,
            delegate* unmanaged<uint*, int, int, int, byte*, int> openUnpack)
        {
            if (unit == 0)
                vif0.PublishNativeParser(parser, openUnpack);
            else
                vif1.PublishNativeParser(parser, openUnpack);
        }

        internal unsafe void PublishNativeRegisterRoutines(
            int unit,
            delegate* unmanaged[SuppressGCTransition]<uint, uint*, int> read,
            delegate* unmanaged[SuppressGCTransition]<uint, uint, int> write,
            delegate* unmanaged[SuppressGCTransition]<int> commit,
            delegate* unmanaged[SuppressGCTransition]<int, int> drainUnpackPayload,
            delegate* unmanaged[SuppressGCTransition]<int, int> drainDirectWords)
        {
            if (unit == 0)
            {
                vif0.PublishNativeRegisterRoutines(read, write, commit, drainUnpackPayload, drainDirectWords);
                return;
            }

            vif1.PublishNativeRegisterRoutines(read, write, commit, drainUnpackPayload, drainDirectWords);
        }

        //  The one place the rest of the emulator asks for VU1 to be level. Inline mode
        //  enters the chain for whatever VU1 owes; thread mode waits for the worker,
        //  which is a load and a compare when it has already caught up.
        // VU0 brought level with the EE, for what reaches VU0 data memory from outside.
        internal static unsafe void SyncVu0ToEe()
        {
            Vif instance = Vif.instance;
            PX86.PS2Emulator.VU.VU0.VU0 vu0 = linkedVu0;
            if (instance == null || vu0 == null || !vu0.Running ||
                (int)(instance.hw.ee.CPr[9] - vu0.runState->Count) <= 0)
                return;
            if (instance.vu0SmartV2Mode)
                vu0.SmartV2SyncX86();
            else if (instance.vu0RecompilerMode)
                vu0.SyncX86();
            else
                PX86.PS2Emulator.VU.VU0.VU0.SyncToEe();
        }

        internal static unsafe void SyncVu1ToEe()
        {
            Vif instance = Vif.instance;
            if (instance == null || linkedVu1 == null)
                return;

            if (instance.vu1Threaded)
            {
                linkedVu1.VuThreadSync();
                return;
            }

            if (!linkedVu1.Running ||
                unchecked(instance.hw.ee.CPr[9] - linkedVu1.runState->Count) == 0u)
                return;

            if (instance.vu1CdMode)
                linkedVu1.SyncX86();
            else if (instance.vu1SmartVuMode)
                linkedVu1.SmartSyncX86();
            else if (instance.vu1SmartV2Mode)
                linkedVu1.SmartV2SyncX86();
            else
                PX86.PS2Emulator.VU.VU1.VU1.SyncToEe();
        }

        //  For reading VU1's published status rather than needing its results: a CFC2 on
        //  VPU_STAT, and anything else that only observes. Thread mode does NOT wait here --
        //  the worker maintains the busy bit, so the read is already answerable, and blocking
        //  until the worker is cycle-level would serialise the two threads at the rate the
        //  EE polls. Inline mode has no worker to publish anything, so it still has to run
        //  VU1 to find out.
        internal static unsafe void ObserveVu1()
        {
            Vif instance = Vif.instance;
            if (instance == null || linkedVu1 == null)
                return;

            if (instance.vu1Threaded)
            {
                linkedVu1.VuThreadPublishStop();
                return;
            }

            if (!linkedVu1.Running ||
                unchecked(instance.hw.ee.CPr[9] - linkedVu1.runState->Count) == 0u)
                return;

            if (instance.vu1CdMode)
                linkedVu1.SyncX86();
            else if (instance.vu1SmartVuMode)
                linkedVu1.SmartSyncX86();
            else if (instance.vu1SmartV2Mode)
                linkedVu1.SmartV2SyncX86();
            else
                PX86.PS2Emulator.VU.VU1.VU1.SyncToEe();
        }

        private static PX86.PS2Emulator.VU.VU0.VU0 linkedVu0;
        private static PX86.PS2Emulator.VU.VU1.VU1 linkedVu1;
        internal static PX86.PS2Emulator.VU.VU0.VU0 LinkedVu0 => linkedVu0;
        internal static PX86.PS2Emulator.VU.VU1.VU1 LinkedVu1 => linkedVu1;
        // The EE's COUNT (CP0 9), which a VU launch levels VU1's clock with.
        internal static unsafe uint* EeCountAddress => instance?.hw?.ee != null ? instance.hw.ee.CPr + 9 : null;

        public static unsafe void LinkVU(PX86.PS2Emulator.VU.VU0.VU0 vu0, PX86.PS2Emulator.VU.VU1.VU1 vu1)
        {
            linkedVu0 = vu0;
            linkedVu1 = vu1;
            DmacNative.ResetVu1Sync();

            // Everything the emitted gate reads is known once both cores are linked:
            // each unit's state block and each core's Running flag. The VIF gate itself
            // is initialized here; the EE chain is rebuilt below against the selected
            // backend modes.
            Vif instance = Vif.instance;
            if (instance != null)
            {
                VIFx86.Initialize(instance, instance.vif0.runState, instance.vif1.runState,
                    vu0 != null ? vu0.runState : null, vu1 != null ? vu1.runState : null);
                // The EE's SPR DMA kick, natively (every device it writes exists by now).
                SprKickX86.Install(Dmac.instance, HWController.instance?.ee);

                // CDI publication remains owned by completed MPG/range uploads.
                // Do not manufacture native ownership for untouched micro-memory here:
                // doing so makes stale/zero pairs look like a valid resident CDI image.

                // Both VU native entry points are now available. Re-emit the EE chain
                // against the modes SetVuMode selected, regardless of initialization
                // order. This prevents an earlier chain image from retaining a Smart/CDI
                // target after the selected backend has changed.
                PX86.PS2Emulator.EE.JITx86.RebuildChain(instance.vifNativeMode);
            }
        }

        private bool IsVuMicroRunning(int unit)
        {
            return unit == 0
                ? linkedVu0 != null && linkedVu0.Running
                : linkedVu1 != null && (linkedVu1.Running ||
                    (vu1ThreadMode && (linkedVu1.VuThreadActive || linkedVu1.VuThreadStopPending)));
        }

        private bool IsVuMicroBlockedForVif(int unit)
        {
            return IsVuMicroRunning(unit);
        }

        private void WriteVuCodeWord(int unit, uint wordIndex, uint value)
        {
            if (unit == 0)
            {
                if (linkedVu0?.CodeMem != null && wordIndex < linkedVu0.CodeMem.Length)
                    WriteVu0CodeWord(linkedVu0, wordIndex, value);
                return;
            }

            if (linkedVu1?.CodeMem != null && wordIndex < linkedVu1.CodeMem.Length)
                WriteVu1CodeWord(linkedVu1, wordIndex, value);

        }

        // A run of MPG payload words, as WriteVuCodeWord one by one. VU1 outside smartVU
        // and the CD cache (neither folds a hash nor withdraws a pair) is the store and the
        // pair's decode invalidated, word by word in the same order; the rest go one at a
        // time. Returns the index after the run.
        private unsafe uint WriteVuCodeWords(int unit, uint index, uint* words, int count, uint wrap)
        {
            var vu = linkedVu1;
            if (unit != 0 && vu?.CodeMem != null && !vu1CdMode && !vu1SmartVuMode)
            {
                uint[] code = vu.CodeMem;
                var icache = vu.VU_ICache;
                if (code.Length == 0x1000 && wrap == 0xFFFu && icache.Length >= 0x800)
                {
                    // The same stores and invalidations as the loop below, run by run up to
                    // the wrap: a block copy, then every pair the run reached.
                    int done = 0;
                    while (done < count)
                    {
                        uint at = index & 0xFFFu;
                        int run = Math.Min(count - done, 0x1000 - (int)at);
                        fixed (uint* dst = &code[at])
                            Buffer.MemoryCopy(words + done, dst, run * 4L, run * 4L);
                        for (int p = (int)(at >> 1), last = (int)((at + (uint)run - 1u) >> 1); p <= last; p++)
                            icache[p].Valid = false;
                        done += run;
                        index = (at + (uint)run) & wrap;
                    }
                    return index;
                }
                for (int i = 0; i < count; i++)
                {
                    if (index < (uint)code.Length)
                    {
                        uint w = index & 0xFFFu;
                        code[w] = words[i];
                        icache[(int)(w >> 1)].Valid = false;
                    }
                    index = (index + 1u) & wrap;
                }
                return index;
            }
            for (int i = 0; i < count; i++)
            {
                WriteVuCodeWord(unit, index, words[i]);
                index = (index + 1u) & wrap;
            }
            return index;
        }

        internal static void WriteVu0CodeWord(PX86.PS2Emulator.VU.VU0.VU0 vu, uint wordIndex, uint value)
        {
            wordIndex &= 0x3FFu;
            int pairIndex = (int)(wordIndex >> 1);

            // smartVU: fold the word being replaced out of the live image hash and the
            // new one in, so a state reached without an MPG can still be looked up
            // directly. An unchanged word changes nothing.
            if (instance.vu0SmartVuMode)
            {
                uint oldValue = vu.CodeMem[wordIndex];
                VifMicroProgramCache smart = GetVu0MicroProgramCache(vu);
                if (oldValue != value && smart.smartVuImageHashValid)
                {
                    ulong k = (((ulong)wordIndex << 32) | oldValue) + 0x9E3779B97F4A7C15UL;
                    k = (k ^ (k >> 30)) * 0xBF58476D1CE4E5B9UL;
                    k = (k ^ (k >> 27)) * 0x94D049BB133111EBUL;
                    ulong n = (((ulong)wordIndex << 32) | value) + 0x9E3779B97F4A7C15UL;
                    n = (n ^ (n >> 30)) * 0xBF58476D1CE4E5B9UL;
                    n = (n ^ (n >> 27)) * 0x94D049BB133111EBUL;
                    smart.smartVuImageHash ^= (k ^ (k >> 31)) ^ (n ^ (n >> 31));
                }
            }

            // MPG is pair-aligned but can pause between its two payload words.
            // Withdraw first; the catalog publishes all targets at MPG completion.
            if (instance.vu0CdChainMode && (wordIndex & 1) == 0)
                GetVu0MicroProgramCache(vu).WithdrawPairVu0(pairIndex);
            vu.CodeMem[wordIndex] = value;
            vu.VU_ICache[pairIndex].Valid = false;
        }

        // A microprogram is about to start on VU0 (MSCAL/MSCALF/MSCNT from VIF0, or
        // VCALLMS/VCALLMSR/CMSAR0 from the EE). Everything it reaches outside the
        // pairs its own upload published is re-resolved here, before the first pair.
        // F10 frame capture only: each VU0 code image seen at a program start, by hash.
        internal static unsafe void PrepareVu0Program(PX86.PS2Emulator.VU.VU0.VU0 vu)
        {
            CompleteEeMicroUpload();
            if (instance.vu0CdChainMode)
                GetVu0MicroProgramCache(vu).PrepareProgramStartVu0();

            // smartV2: the upload since the last start is the program this start runs --
            // published by pointer when it was compiled before, compiled once now when
            // not. A start enters by Position, never at a previous run's resume point.
            if (instance.vu0SmartV2Mode)
            {
                GetVu0MicroProgramCache(vu).SmartV2Vu0ProgramStart(vu.CodeMem, (int)(vu.v0registers->position >> 1));
                vu.runState->SmartResume = 0;
                vu.runState->SmartGateRow = 0;
            }

            // smartVU: the program runs in the current image state. Selecting it is
            // this one pointer store.
            if (instance.vu0SmartVuMode)
                vu.SmartVU_Cache = (PX86.PS2Emulator.VU.VU0.VU0.SmartVU_CacheEntry*)
                    GetVu0MicroProgramCache(vu).SmartVuProgramStart(vu.CodeMem);
        }

        internal static void RebuildVu0Microcode(PX86.PS2Emulator.VU.VU0.VU0 vu)
        {
            if (instance.vu0CdChainMode)
                GetVu0MicroProgramCache(vu).DiscardResidentVu0(vu);
        }

        // One cache per core, found by identity. This was a ConditionalWeakTable,
        // whose GetValue hashes on every call -- and WriteVu1CodeWord below calls the
        // VU1 one per uploaded code word, so an MPG paid a hash per word. The weak
        // reference bought nothing either: VIF holds linkedVu0/linkedVu1 strongly, so
        // the core outlives the cache regardless.
        private static VifMicroProgramCache vu0MicroPrograms;
        private static PX86.PS2Emulator.VU.VU0.VU0 vu0MicroProgramsOwner;

        internal static VifMicroProgramCache GetVu0MicroProgramCache(PX86.PS2Emulator.VU.VU0.VU0 vu)
        {
            if (!ReferenceEquals(vu, vu0MicroProgramsOwner))
            {
                vu0MicroPrograms = new VifMicroProgramCache(0, 1024, null, vu);
                vu0MicroProgramsOwner = vu;
            }
            return vu0MicroPrograms;
        }

        internal static void WriteVu1CodeWord(PX86.PS2Emulator.VU.VU1.VU1 vu, uint wordIndex, uint value)
        {
            wordIndex &= 0xFFFu;
            int pairIndex = (int)(wordIndex >> 1);

            // smartVU: fold the word being replaced out of the live image hash and the
            // new one in, so a state reached without an MPG can still be looked up
            // directly. An unchanged word changes nothing.
            if (instance.vu1SmartVuMode)
            {
                uint oldValue = vu.CodeMem[wordIndex];
                VifMicroProgramCache smart = GetVu1MicroProgramCache(vu);
                if (oldValue != value && smart.smartVuImageHashValid)
                {
                    ulong k = (((ulong)wordIndex << 32) | oldValue) + 0x9E3779B97F4A7C15UL;
                    k = (k ^ (k >> 30)) * 0xBF58476D1CE4E5B9UL;
                    k = (k ^ (k >> 27)) * 0x94D049BB133111EBUL;
                    ulong n = (((ulong)wordIndex << 32) | value) + 0x9E3779B97F4A7C15UL;
                    n = (n ^ (n >> 30)) * 0xBF58476D1CE4E5B9UL;
                    n = (n ^ (n >> 27)) * 0x94D049BB133111EBUL;
                    smart.smartVuImageHash ^= (k ^ (k >> 31)) ^ (n ^ (n >> 31));
                }
            }

            // MPG is pair-aligned but can pause between its two payload words.
            // Withdraw first; the catalog publishes all targets at MPG completion.
            if (instance.vu1CdMode && (wordIndex & 1) == 0)
                GetVu1MicroProgramCache(vu).WithdrawPair(pairIndex);
            vu.CodeMem[wordIndex] = value;
            vu.VU_ICache[pairIndex].Valid = false;
        }

        // The EE storing into VU micro memory (TLB RAM_TYPE_VU0_CODE / VU1_CODE) is an MPG
        // without the VIF: a copy loop's SQs are its payload words. Each word goes through
        // the MPG word writer, and the run of words completes as ONE upload -- the MPG
        // completion, CompleteUpload -- when a store leaves the run, a program is about to
        // start or be entered, or another upload (MPG, SPR) arrives.
        private static unsafe int eeUploadUnit { get => SchedulerNative[4]; set => SchedulerNative[4] = value; }
        private static uint eeUploadStart;
        private static uint eeUploadEnd;

        internal static void EeStoreVuCodeWord(bool vu1, uint wordIndex, uint value)
        {
            uint[] code = vu1 ? linkedVu1?.CodeMem : linkedVu0?.CodeMem;
            if (code == null)
            {
                (vu1 ? RAM.VU1_CODE : RAM.VU0_CODE)[wordIndex & (vu1 ? 0xFFFu : 0x3FFu)] = value;
                return;
            }
            wordIndex &= (uint)code.Length - 1u;
            int unit = vu1 ? 1 : 0;
            if (eeUploadUnit >= 0 && (eeUploadUnit != unit || wordIndex < eeUploadStart || wordIndex > eeUploadEnd))
                CompleteEeMicroUpload();

            bool changed = code[wordIndex] != value;
            if (vu1)
                WriteVu1CodeWord(linkedVu1, wordIndex, value);
            else
                WriteVu0CodeWord(linkedVu0, wordIndex, value);
            // Unlike an MPG, the EE can start VU0 (VCALLMS) before the copy loop ends:
            // what holds a word it changed is withdrawn now, so nothing runs it again.
            if (changed && !vu1 && instance.vu0SmartV2Mode)
                GetVu0MicroProgramCache(linkedVu0).SmartV2Vu0WithdrawChanged(wordIndex);

            if (eeUploadUnit < 0)
            {
                eeUploadUnit = unit;
                eeUploadStart = wordIndex;
                eeUploadEnd = wordIndex + 1;
            }
            else if (wordIndex + 1 > eeUploadEnd)
                eeUploadEnd = wordIndex + 1;
        }

        internal static unsafe void CompleteEeMicroUpload()
        {
            int unit = eeUploadUnit;
            if (unit < 0)
                return;
            eeUploadUnit = -1;
            uint count = eeUploadEnd - eeUploadStart;

            if (unit == 1)
            {
                if (linkedVu1?.CodeMem != null)
                    GetVu1MicroProgramCache(linkedVu1).CompleteUpload(linkedVu1.CodeMem, eeUploadStart, count);
            }
            else if (linkedVu0?.CodeMem != null)
                GetVu0MicroProgramCache(linkedVu0).CompleteUpload(linkedVu0.CodeMem, eeUploadStart, count);
        }

        internal static void RecompileVu0CodeRange(uint startWordIndex, uint wordCount)
        {
            CompleteEeMicroUpload();
            if (linkedVu0?.CodeMem == null || wordCount == 0)
                return;

            uint codeWordMask = (uint)linkedVu0.CodeMem.Length - 1u;
            uint first = startWordIndex & codeWordMask;
            for (uint i = 0; i < wordCount; i++)
                linkedVu0.VU_ICache[((first + i) & codeWordMask) >> 1].Valid = false;

            if (instance.vu0SmartVuMode)
                GetVu0MicroProgramCache(linkedVu0).SmartVuForgetCurrent();

            // smartV2: the write is an upload like any MPG -- the programs it lands on are
            // withdrawn and its pairs wait for the next program start.
            if (instance.vu0SmartV2Mode)
                GetVu0MicroProgramCache(linkedVu0).SmartV2Vu0CompleteUpload(first, wordCount);

            if (!instance.vu0CdChainMode)
                return;

            VifMicroProgramCache cache = GetVu0MicroProgramCache(linkedVu0);
            for (uint i = 0; i < wordCount; i += 2)
                cache.WithdrawPairVu0((int)(((first + i) & codeWordMask) >> 1));
            cache.CompleteUpload(linkedVu0.CodeMem, first, wordCount);
        }

        // Something other than an MPG wrote VU1 micro memory -- an SPR transfer into
        // the 0x11008000 window is the one that happens in practice. VIF owns
        // recompilation, so the writer hands it the range and VIF does exactly what
        // it does for an upload of its own: withdraw the pairs, then compile and
        // publish them as one program.
        internal static void RecompileVu1CodeRange(uint startWordIndex, uint wordCount)
        {
            CompleteEeMicroUpload();
            if (linkedVu1?.CodeMem == null || wordCount == 0)
                return;

            uint codeWordMask = (uint)linkedVu1.CodeMem.Length - 1u;
            uint first = startWordIndex & codeWordMask;

            // The interpreter's decoded pairs are stale either way; that invalidation
            // is not conditional on which core is executing.
            for (uint i = 0; i < wordCount; i++)
                linkedVu1.VU_ICache[((first + i) & codeWordMask) >> 1].Valid = false;

            // smartVU: these words were stored without their old values being folded
            // out of the live image hash, so the image is resolved from scratch at the
            // next program start.
            if (instance.vu1SmartVuMode)
                GetVu1MicroProgramCache(linkedVu1).SmartVuForgetCurrent();

            // smartV2: the write is an upload like any MPG -- the programs it lands on
            // are withdrawn and its pairs wait for the next program start.
            if (instance.vu1SmartV2Mode)
                GetVu1MicroProgramCache(linkedVu1).SmartV2CompleteUpload(first, wordCount);

            if (!instance.vu1CdMode)
                return;

            VifMicroProgramCache cache = GetVu1MicroProgramCache(linkedVu1);
            for (uint i = 0; i < wordCount; i += 2)
                cache.WithdrawPair((int)(((first + i) & codeWordMask) >> 1));
            cache.CompleteUpload(linkedVu1.CodeMem, first, wordCount);
        }

        // A microprogram is about to start. Everything it reaches outside the pairs
        // its own upload published is re-resolved here, before the first pair runs:
        // the chain reads a branch target live, but a straight-line link is a cached
        // block address and an upload landing on that pair leaves it pointing at code
        // that has been replaced.
        internal static unsafe void PrepareVu1Program(PX86.PS2Emulator.VU.VU1.VU1 vu)
        {
            CompleteEeMicroUpload();
            if (instance.vu1CdMode)
                GetVu1MicroProgramCache(vu).PrepareProgramStart();

            // smartVU: the program runs in the current image state. Selecting it is
            // this one pointer store. A start or a continue enters by Position, never
            // at wherever the last run happened to leave off.
            if (instance.vu1SmartVuMode)
            {
                vu.SmartVU_Cache = (PX86.PS2Emulator.VU.VU1.VU1.SmartVU_CacheEntry*)
                    GetVu1MicroProgramCache(vu).SmartVuProgramStart(vu.CodeMem);
                vu.runState->SmartResume = 0;
                vu.runState->SmartRequestedStallLeft = 0;
            }

            // smartV2: the upload since the last start is the program this start runs --
            // published by pointer when it was compiled before, compiled once now when
            // not. A start enters by Position, never at a previous run's resume point.
            if (instance.vu1SmartV2Mode)
            {
                GetVu1MicroProgramCache(vu).SmartV2ProgramStart(vu.CodeMem, (int)(vu.v1registers->position >> 1));
                vu.runState->SmartResume = 0;
            }
        }


        internal static void RebuildVu1Microcode(PX86.PS2Emulator.VU.VU1.VU1 vu)
        {
            // Other backends do not publish CDI pairs. Resolve the current image at
            // this cold boundary; the native CDI chain never compiles missing entries.
            if (instance.vu1CdMode)
            {
                VifMicroProgramCache cache = GetVu1MicroProgramCache(vu);
                cache.DiscardResident(vu);
                cache.CompleteUpload(vu.CodeMem, 0, (uint)vu.CodeMem.Length);
            }
        }

        private static VifMicroProgramCache vu1MicroPrograms;
        private static PX86.PS2Emulator.VU.VU1.VU1 vu1MicroProgramsOwner;

        internal static VifMicroProgramCache GetVu1MicroProgramCache(PX86.PS2Emulator.VU.VU1.VU1 vu)
        {
            if (!ReferenceEquals(vu, vu1MicroProgramsOwner))
            {
                vu1MicroPrograms = new VifMicroProgramCache(1, 4096, vu);
                vu1MicroProgramsOwner = vu;
            }
            return vu1MicroPrograms;
        }

        private void WriteVuDataWord(int unit, uint wordIndex, uint value)
        {
            if (unit == 0)
            {
                if (linkedVu0?.DataMem != null && wordIndex < linkedVu0.DataMem.Length)
                    linkedVu0.DataMem[wordIndex] = value;

                return;
            }

            if (linkedVu1?.DataMem != null && wordIndex < linkedVu1.DataMem.Length)
            {
                linkedVu1.DataMem[wordIndex] = value;
            }
        }

        private uint ReadVuDataWord(int unit, uint wordIndex)
        {
            if (unit == 0)
            {
                if (linkedVu0?.DataMem != null && wordIndex < linkedVu0.DataMem.Length)
                    return linkedVu0.DataMem[wordIndex];

                return 0u;
            }

            if (linkedVu1?.DataMem != null && wordIndex < linkedVu1.DataMem.Length)
                return linkedVu1.DataMem[wordIndex];

            return 0u;
        }

        // EE VIF register offsets from 0x10000000.
        public const uint VIF0_BASE = 0x3800;
        public const uint VIF1_BASE = 0x3C00;

        public const uint STAT = 0x00;
        public const uint FBRST = 0x10;
        public const uint ERR = 0x20;
        public const uint MARK = 0x30;
        public const uint CYCLE = 0x40;
        public const uint MODE = 0x50;
        public const uint NUM = 0x60;
        public const uint MASK = 0x70;
        public const uint CODE = 0x80;
        public const uint ITOPS = 0x90;

        // VIF1-only offset registers.
        public const uint BASE = 0xA0;
        public const uint OFST = 0xB0;
        public const uint TOPS = 0xC0;
        public const uint ITOP = 0xD0;
        public const uint TOP = 0xE0;

        // Row/Column registers.
        public const uint R0 = 0x100;
        public const uint R1 = 0x110;
        public const uint R2 = 0x120;
        public const uint R3 = 0x130;
        public const uint C0 = 0x140;
        public const uint C1 = 0x150;
        public const uint C2 = 0x160;
        public const uint C3 = 0x170;

        // FIFO write ports.  These are not normal register RAM.
        public const uint VIF0_FIFO = 0x4000;
        public const uint VIF1_FIFO = 0x5000;

        private const uint STAT_VPS_IDLE = 0u;
        private const uint STAT_VPS_WAIT = 1u;
        private const uint STAT_VPS_DECODE = 2u;
        private const uint STAT_VPS_TRANSFER = 3u;
        private const uint STAT_VEW = 1u << 2;
        private const uint STAT_VGW = 1u << 3;
        private const uint STAT_MRK = 1u << 6;
        private const uint STAT_DBF = 1u << 7;
        private const uint STAT_VSS = 1u << 8;
        private const uint STAT_VFS = 1u << 9;
        private const uint STAT_VIS = 1u << 10;
        private const uint STAT_INT = 1u << 11;
        private const uint STAT_ER0 = 1u << 12;
        private const uint STAT_ER1 = 1u << 13;
        private const uint STAT_FDR = 1u << 23;
        private const int STAT_FQC_SHIFT = 24;

        private readonly HWController hw;
        private readonly VifUnit vif0;
        private readonly VifUnit vif1;

        public Vif(HWController HW)
        {
            hw = HW;
            instance = this;
            vif0 = new VifUnit(this, 0, VIF0_BASE, VIF0_FIFO, maxFqc: 8);
            vif1 = new VifUnit(this, 1, VIF1_BASE, VIF1_FIFO, maxFqc: 16);
            // The GIF reads VIF1's GIF-wait cell natively; a GIF built first learns it here.
            if (Gif.instance != null)
                unsafe { Gif.instance.runState->Vif1GifWait = (ulong)Vif1GifWaitSlot; }
            Reset();
        }

        public void Reset()
        {
            // VIF owns the VUs' microprogram lifecycle. Reset the cores first so
            // neither a worker nor an old native pair can observe erased VIF state.
            linkedVu0?.Reset();
            linkedVu1?.Reset();
            vif0.Reset(clearMicroProgramCache: true);
            vif1.Reset(clearMicroProgramCache: true);
            // Both catalogs dropped every compiled VU program (CDI pairs, smartVU images):
            // once no slot leads into them, their memory goes back to the OS.
            PX86.PS2Emulator.VU.VU0.VU0_JITx86.InvalidateAllPairs();
            PX86.PS2Emulator.VU.VU1.VU1_JITx86.InvalidateAllPairs();
            PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.ReleaseGroup(
                PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.PoolGroupVu);
        }

        // VIF1 is parked on the GIF (a FLUSH/FLUSHA/MSCALF on busy paths, or a DIRECT with
        // no PATH2 room): the only state a GIF completion can release, so the only one in
        // which the GIF wakes the VIF1 DMA.
        internal unsafe int* Vif1GifWaitSlot => &vif1.runState->GifWait;
        internal static unsafe bool Vif1WaitsOnGif => instance != null && instance.vif1.runState->GifWait != 0;

        public void SynchronizeVuStartQueues()
        {
            vif0.SynchronizeVuStartQueue();
            vif1.SynchronizeVuStartQueue();
        }

        // Called by the central hardware scheduler after the main loop has given
        // VU0/VU1 their retired-instruction budget.  Each VIF unit owns its input
        // queue and parser position: it runs only while its VU is idle and yields
        // immediately after a successful MSCAL/MSCALF/MSCNT launch.

        public unsafe void CheckQueue(uint eeCycles = uint.MaxValue)
        {
            bool outerScheduler = InScheduler;
            if (eeCycles != uint.MaxValue)
            {
                SchedulerSliceStart = unchecked(instance.hw.ee.CPr[9] - eeCycles);
                InScheduler = true;
            }
            // Both passes are emitted (VIFx86CheckQueue); VIF1's declines only with VU1 on its thread.
            if (Vif0CheckQueueX86 == null || Vif0CheckQueueX86() == 0)
                vif0.CheckQueue(eeCycles);
            if (Vif1CheckQueueX86 == null || Vif1CheckQueueX86() == 0)
                vif1.CheckQueue(eeCycles);
            InScheduler = outerScheduler;
        }

        // The main loop's hardware pass (this CheckQueue, then SystemAdvance) is running,
        // and the EE slice it follows began at SchedulerSliceStart. Only there may VIF run
        // VU1 itself (ExecuteQueuedVu): the EE is not mid-instruction, COUNT is published,
        // and nothing VIF parses then came in later than the slice's start.
        // What the emitted VIF launch reads of the VIF object, in native memory: [0]
        // InScheduler, [1] SchedulerSliceStart, [2] vu1Mode, [3] vu1ThreadEnabled,
        // [4] eeUploadUnit (-1: no EE micro upload in progress), [5] set while the emitted
        // VIF1 MFIFO walk runs: the parser may run VU1's chain for a launch's catch-up,
        // [6] vu0Mode.
        internal static unsafe readonly int* SchedulerNative = NewSchedulerNative();

        private static unsafe int* NewSchedulerNative()
        {
            int* slots = (int*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(32);
            slots[4] = -1;
            return slots;
        }
        internal static unsafe bool InScheduler { get => SchedulerNative[0] != 0; set => SchedulerNative[0] = value ? 1 : 0; }
        internal static unsafe uint SchedulerSliceStart { get => (uint)SchedulerNative[1]; set => SchedulerNative[1] = (int)value; }

        // VU execution is owned by the main loop.  When a VU program retires, the
        // VU only notifies VIF that the Running gate has opened.  VIF may publish
        // the next already-decoded MSCAL/MSCALF/MSCNT start, but it must not
        // execute VU instructions or re-enter the FIFO/parser from this callback.
        public unsafe static void NotifyVuMicroStopped(int unit)
        {
            Vif instance = Vif.instance;
            if (instance == null)
                return;

            if (unit == 0)
            {
                instance.vif0.NotifyVuMicroStopped();
                if (linkedVu0 != null)
                    linkedVu0.runState->Count = instance.hw.ee.CPr[9];
            }
            else
            {
                instance.vif1.NotifyVuMicroStopped();
                if (linkedVu1 != null)
                    linkedVu1.runState->Count = instance.hw.ee.CPr[9];
            }
        }

        public bool IsDmaCompletionPending(int unit) =>
            unit == 0 ? vif0.DmaCompletionPending : vif1.DmaCompletionPending;

        public uint LastDmaAcceptedQwc(int unit) =>
            unit == 0 ? vif0.LastDmaAcceptedQwc : vif1.LastDmaAcceptedQwc;

        public bool ShouldPauseDmaSourceChain(int unit) =>
            unit == 0 ? vif0.ShouldPauseDmaSourceChain : vif1.ShouldPauseDmaSourceChain;

        public bool LastDmaTagWordsAccepted(int unit) =>
            unit == 0 ? vif0.LastDmaTagWordsAccepted : vif1.LastDmaTagWordsAccepted;

        public bool PromotePendingInterruptStallForSourceChain(int unit) =>
            unit == 0 ? vif0.PromotePendingInterruptStallForSourceChain() : vif1.PromotePendingInterruptStallForSourceChain();

        public ulong Vif1DirectQwordCount => vif1.DirectQwordCount;

        public ulong Vif1DirectCommandCount => vif1.DirectCommandCount;


        private unsafe void SetVifInterrupt(int unit)
        {
            Intc.SetInterrupt(unit == 0 ? Intc.IRQ.VIF0 : Intc.IRQ.VIF1);
        }

        private void SetPath3Masked(bool masked)
        {
            hw.gif.SetVifPath3Masked(masked);
        }

        private void SendPath2ToGif(uint w0, uint w1, uint w2, uint w3, bool directHl)
        {
            ulong lo = ((ulong)w1 << 32) | w0;
            ulong hi = ((ulong)w3 << 32) | w2;
            // DIRECT/DIRECTHL can stall in the middle of a command. Publish each
            // completed qword to PATH2 immediately so GIF arbitration/backpressure is
            // visible before VIF consumes later qwords.
            hw.gif.WritePath2Fifo128(lo, hi, directHl);
        }

        private void FinishPath2ToGif()
        {
            // Incremental DIRECT publishes/drains as data is accepted. Command end has
            // no extra packet semantics; just wake an optional worker configuration.
            hw.gif.SignalWorker();
        }
    }
}
