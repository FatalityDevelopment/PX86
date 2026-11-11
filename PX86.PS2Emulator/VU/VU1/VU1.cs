using PX86;
using MicroUpperAsm = global::PX86.MicroUpperAsm;
using MicroLowerAsm = global::PX86.MicroLowerAsm;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;

using System.Buffers;
using System.Collections.Generic;
using LowerOp = global::PX86.MicroLowerAsm.OpIndexes;
using UpperOp = global::PX86.MicroUpperAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU1
{
    public unsafe partial class VU1
    {
        public EE.EE Cpu;

        internal const int XgkickCyclesPerQword = 2;
        // A packet goes to the GIF at its end, at the data-memory wrap, or every this many
        // qwords, whichever comes first -- while nothing else is queued at the GIF (see
        // the drain's admission). With other paths queued the 16-qword FIFO holds as before.
        internal const int XgkickPublishBatchQwords = 128;

        // Batch ordinary transfer events. Native memory stores also drain elapsed
        // credit before overwriting DMEM, capturing eligible bytes into staging even
        // when the publication batch is not yet full.
        internal const int XgkickDrainCreditThreshold = 16 * XgkickCyclesPerQword;
        // Data must leave mutable DataMem the moment a qword becomes credit-eligible
        // (else the still-running microprogram can overwrite it before it's ever
        // published -- see TransferXgkick), but calling GIF's own publish/drain
        // pipeline that often (once per ~2-cycle credit tick instead of once per
        // batch) was tried directly and caused a full engine stall (confirmed live,
        // twice, at two different batch sizes -- see the memory note on this). This
        // staging buffer is the fix for both at once: copy out of DataMem into here
        // on every credit tick (cheap, no GIF admission/arbitration/stat-commit
        // work), and only hand the accumulated bytes to GIF at the exact same
        // cadence the already-reverted, confirmed-non-hanging code used. Sized well
        // above XgkickPublishBatchQwords so a boundary-triggered transfer (which can
        // exceed the batch size) never overflows it.
        // Held as qwords (lo, hi) so the GIF consumes a published batch in place with the
        // same run walkers it uses on its rings -- see Gif.XgkickPath1Staged.
        private readonly ulong[] xgkickStaging = new ulong[2048];
        private int xgkickStagingQwords
        {
            get => runState->XgkickStagingQwords;
            set => runState->XgkickStagingQwords = value;
        }
        public bool StopOnEndOfCodeMemory = false;

        // Active unit used by legacy static VIF synchronization entry points.
        public static VU1 instance;





        // Shared with the native chain. A transfer in flight does not stop the VU
        // issuing: the chain pays one credit per cycle exactly as the interpreter
        // does and leaves only when a whole qword is due.
        private bool xgkickEnabled
        {
            get => runState->XgkickEnabled != 0;
            set => runState->XgkickEnabled = value ? 1 : 0;
        }
        // The emitted drain loop in the VU1 chain walks the transfer itself, so the
        // whole cursor lives in the runtime state: there is one copy of it and the
        // interpreter and the chain read and write the same slots.
        private uint xgkickQwordAddress
        {
            get => runState->XgkickQwordAddress;
            set => runState->XgkickQwordAddress = value;
        }
        private int xgkickQwordsRemaining
        {
            get => runState->XgkickQwordsRemaining;
            set => runState->XgkickQwordsRemaining = value;
        }
        private bool xgkickEndPacket
        {
            get => runState->XgkickEndPacket != 0;
            set => runState->XgkickEndPacket = value ? 1 : 0;
        }
        private bool xgkickCountPending
        {
            get => runState->XgkickCountPending != 0;
            set => runState->XgkickCountPending = value ? 1 : 0;
        }
        // The chain's per-cycle routine pays into this, so it lives where both
        // cores can see it rather than in a managed field.
        private int xgkickCycleCredit
        {
            get => runState->XgkickCycleCredit;
            set => runState->XgkickCycleCredit = value;
        }
        public bool XgkickActive => xgkickEnabled;

        // Host-side reentrancy guard only. This is not emulated state and must not be
        // serialized: a detached XGKICK is represented entirely by the runState fields.
        private bool detachedXgkickPumpActive;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public void PrepareVifDataWrite(uint startQword, uint qwordCount)
        {
            // VIF/VU synchronization owns producer-buffer reuse. XGKICK publication is
            // handled at the normal delayed issue point or forced at VU completion.
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal void QueueXgkick(uint qwordAddress)
        {
            if (xgkickEnabled)
                TransferXgkick(true);


            xgkickEnabled = true;
            xgkickQwordAddress = qwordAddress & 0x3FFu;
            xgkickQwordsRemaining = 0;
            xgkickEndPacket = false;
            xgkickCountPending = true;
            xgkickCycleCredit = 0;
            runState->XgkickDrainDue = 0;
            VpuStat |= 0x1000u;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void AdvanceXgkickClock(long pairs = 1)
        {
            if (pairs > 0)
            {
                long next = (long)xgkickCycleCredit + pairs;
                xgkickCycleCredit = next > int.MaxValue ? int.MaxValue : (int)next;
            }
        }

        private bool LoadNextXgkickPacket()
        {
            uint wordIndex = (xgkickQwordAddress << 2) & 0x0FFFu;
            ulong lo = ((ulong)DataMem[(wordIndex + 1u) & 0x0FFFu] << 32) | DataMem[wordIndex];
            uint nloop = (uint)(lo & 0x7FFFu);
            bool eop = (lo & 0x8000u) != 0;
            uint flg = (uint)((lo >> 58) & 0x3u);
            uint nreg = (uint)((lo >> 60) & 0xFu);
            if (nreg == 0)
                nreg = 16;



            uint payloadQwords = flg switch
            {
                0u => nloop * nreg,
                1u => ((nloop * nreg) + 1u) >> 1,
                _ => nloop,
            };

            // GetGSPacketSize rejects PATH1 spans >= 0x4000 bytes before the
            // reference transfer masks its byte count. Match the native reader:
            // wrapping the address is valid, repeatedly streaming an oversized tag is not.
            uint packetQwords = 1u + payloadQwords;
            if (packetQwords >= 1024u)
            {
                xgkickEnabled = false;
                xgkickQwordsRemaining = 0;
                xgkickEndPacket = false;
                xgkickCountPending = false;
                xgkickStagingQwords = 0;
                runState->XgkickDrainDue = 0;
                VpuStat &= ~0x1000u;
                return false;
            }

            xgkickQwordsRemaining = (int)packetQwords;
            xgkickEndPacket = eop;
            return true;
        }

        private bool TransferXgkick(bool force, int maxQwords = int.MaxValue)
        {
            if (!xgkickEnabled)
                return true;

            Gif gif = Gif.instance;
            // A forced drain (VU1 stop, new XGKICK superseding an in-flight one, or an
            // external VIF-side flush) reads the remainder straight from DataMem below,
            // bypassing staging entirely -- safe because force only ever runs at a point
            // where the microprogram is not concurrently executing/writing. But if a
            // credit-paced (non-force) sequence already staged some of THIS packet's
            // qwords and hasn't published them yet, that prefix must go out before the
            // force-drained suffix or qword order breaks. Flush it first.
            if (force && xgkickStagingQwords > 0 && gif != null)
            {
                // A forced drain's PATH1 publications go through the emitted publish -- it
                // is NativeXgkickPublish, so XgkickPath1Staged and the count flag's clear --
                // told this is not the transfer's last batch (XgkickTransferable -1): this
                // loop retires the end itself. Not from VU1's worker thread.
                if (gif.PublishPath1X86 != null && !OnVuWorkerThread)
                {
                    int transferable = runState->XgkickTransferable;
                    runState->XgkickTransferable = -1;
                    Diagnostics.Emu.XgkickForcedPublishes++; // DIAG
                    Diagnostics.Emu.XgkickForcedQwords += xgkickStagingQwords; // DIAG
                    ((delegate* unmanaged[Cdecl]<int, ulong*, void>)gif.PublishPath1X86)(xgkickStagingQwords, (ulong*)runState->XgkickStagingBase);
                    runState->XgkickTransferable = transferable;
                }
                else
                    gif.XgkickPath1Staged((ulong*)runState->XgkickStagingBase, xgkickStagingQwords, xgkickCountPending);
                xgkickCountPending = false;
                xgkickStagingQwords = 0;
            }
            // Defensive termination bound for a chain of small tags without EOP.
            // Individual tag sizes are checked separately by LoadNextXgkickPacket.
            int streamedQwords = 0;
            while (xgkickEnabled && (force || xgkickCycleCredit >= XgkickCyclesPerQword))
            {
                if (streamedQwords >= maxQwords)
                    break;

                if (streamedQwords > 0xFFFF)
                {
                    xgkickEnabled = false;
                    xgkickQwordsRemaining = 0;
                    xgkickEndPacket = false;
                    VpuStat &= ~0x1000u;
                    break;
                }

                if (xgkickQwordsRemaining == 0 && !LoadNextXgkickPacket())
                {
                    gif?.EndPath1XgkickTransfer();
                    break;
                }

                if (xgkickQwordsRemaining == 0)
                    break;

                int admissionQwords = int.MaxValue;
                if (gif != null && !force)
                {
                    admissionQwords = gif.CanAcceptPath1X86 != null
                        ? gif.CanAcceptPath1X86()
                        : gif.Path1AdmissionQwc;
                    admissionQwords -= xgkickStagingQwords;
                    if (admissionQwords <= 0)
                        return false;
                }

                int creditedQwords = force ? xgkickQwordsRemaining : xgkickCycleCredit / XgkickCyclesPerQword;
                int transferable = System.Math.Min(xgkickQwordsRemaining, creditedQwords);
                if (transferable > admissionQwords)
                    transferable = admissionQwords;
                int budgetQwords = maxQwords - streamedQwords;
                if (transferable > budgetQwords)
                    transferable = budgetQwords;
                int wrapQwords = 1024 - (int)xgkickQwordAddress;
                if (transferable > wrapQwords)
                    transferable = wrapQwords;

                if (transferable <= 0)
                    break;

                bool reachesPacketBoundary = transferable == xgkickQwordsRemaining;
                bool reachesWrapBoundary = transferable == wrapQwords;

                if (force)
                {
                    if (gif != null)
                    {
                        // The program is not running, so the GIF can read the range where
                        // it lies in the pinned data memory -- the same in-place publish the
                        // emitted drain uses -- instead of copying it into the PATH1 ring
                        // and walking the whole arbitrated drain back out of it. The run
                        // never wraps (transferable stops at the wrap boundary above).
                        nint dataBase = PX86.PS2Emulator.VU.VU1.VU1_JITx86.DataBase;
                        if (dataBase != 0 && ReferenceEquals(DataMem, RAM.VU1_DATA) && gif.PublishPath1X86 != null && !OnVuWorkerThread)
                        {
                            // Through the emitted publish, as the staged flush above.
                            int chunk = runState->XgkickTransferable;
                            runState->XgkickTransferable = -1;
                            Diagnostics.Emu.XgkickForcedPublishes++; // DIAG
                            Diagnostics.Emu.XgkickForcedQwords += transferable; // DIAG
                            ((delegate* unmanaged[Cdecl]<int, ulong*, void>)gif.PublishPath1X86)(transferable, (ulong*)(dataBase + ((nint)xgkickQwordAddress << 4)));
                            runState->XgkickTransferable = chunk;
                        }
                        else if (dataBase != 0 && ReferenceEquals(DataMem, RAM.VU1_DATA))
                            gif.XgkickPath1Staged((ulong*)(dataBase + ((nint)xgkickQwordAddress << 4)), transferable, xgkickCountPending);
                        else
                            gif.XgkickPath1QwordsFromVuMemory(DataMem, xgkickQwordAddress, transferable, xgkickCountPending);
                        xgkickCountPending = false;
                    }
                }
                else
                {
                    // Copy out of mutable DataMem the moment this qword range is
                    // credit-eligible, regardless of whether it's about to be published
                    // to GIF yet -- see the field comment on xgkickStaging. The buffer
                    // is sized to the full 1024-qword DataMem wrap, so this can never
                    // overflow even in the pathological worst case.
                    System.Buffer.BlockCopy(DataMem, (int)(xgkickQwordAddress << 4), xgkickStaging, xgkickStagingQwords << 4, transferable << 4);
                    xgkickStagingQwords += transferable;

                    if (!reachesPacketBoundary && !reachesWrapBoundary && xgkickStagingQwords < XgkickPublishBatchQwords)
                    {
                        xgkickQwordAddress = (xgkickQwordAddress + (uint)transferable) & 0x3FFu;
                        xgkickQwordsRemaining -= transferable;
                        streamedQwords += transferable;
                        xgkickCycleCredit -= transferable * XgkickCyclesPerQword;
                        continue;
                    }

                    if (gif != null)
                    {
                        gif.XgkickPath1Staged((ulong*)runState->XgkickStagingBase, xgkickStagingQwords, xgkickCountPending);
                        xgkickCountPending = false;
                    }
                    xgkickStagingQwords = 0;
                }

                xgkickQwordAddress = (xgkickQwordAddress + (uint)transferable) & 0x3FFu;
                xgkickQwordsRemaining -= transferable;
                streamedQwords += transferable;
                if (!force)
                    xgkickCycleCredit -= transferable * XgkickCyclesPerQword;

                if (xgkickQwordsRemaining == 0 && xgkickEndPacket)
                {
                    xgkickEnabled = false;
                    xgkickEndPacket = false;
                    VpuStat &= ~0x1000u;
                    gif?.EndPath1XgkickTransfer();

                    break;
                }
            }

            return true;
        }

        // XGKICK has its own transfer lifetime. A microprogram may reach E/T/D while
        // PATH1 is backpressured, leaving XgkickEnabled set after Running becomes false.
        // Continue that already-issued transfer from the normal GIF/main-loop cadence.
        // One call is deliberately capped to one hardware admission window so a huge
        // packet cannot monopolize the EE thread merely because GIF is draining inline.
        internal void PumpDetachedXgkick()
        {
            if (!xgkickEnabled || Running || inRun || detachedXgkickPumpActive)
                return;

            detachedXgkickPumpActive = true;
            TransferXgkick(true, XgkickPublishBatchQwords);
            detachedXgkickPumpActive = false;
        }

        public void FlushPendingXgkickForVif()
        {
            TransferXgkick(false);
        }

        public void DrainPendingXgkickForVif()
        {
            TransferXgkick(true);
        }

        internal void ResetXgkickState()
        {
            xgkickEnabled = false;
            xgkickQwordAddress = 0;
            xgkickQwordsRemaining = 0;
            xgkickEndPacket = false;
            xgkickCountPending = false;
            xgkickCycleCredit = 0;
            xgkickStagingQwords = 0;
            VpuStat &= ~0x1100u;

        }

        public static ulong NativeRegistersAddress;


        public void StartMicro(uint byteAddress)
        {
            bool resumeWorker = PauseVuThreadForState();

            // A launch restarts VU1's clock against the EE. VIF used to do this for
            // its own MSCAL/MSCALF and CMSAR1 did not, so a VU0-initiated start
            // inherited whatever the previous program still owed.
            runState->Count = Cpu.CPr[9];


            Position = (int)(byteAddress & 0x3FFFu);
            v1registers->TPC = (byteAddress >> 3) & 0x7FFu;

            PX86.PS2Emulator.HWController.Vif.PrepareVu1Program(this);

            Running = true;
            Stalled = false;
            v1registers->FmacPipe = default;
            BranchPending = false;
            DelayBranchPending = false;
            DelayBranchTarget = 0;
            EBitPending = false;
            TBitPending = false;
            DBitPending = false;
            VpuStat = (VpuStat & ~0xFF00u) | 0x0100u;
            if (PX86.PS2Emulator.VU.VU0.VU0.instance != null)
                System.Threading.Interlocked.Or(ref PX86.PS2Emulator.VU.VU0.VU0.instance.v0registers->VPU_STAT, 0x100u);



            // Thread mode: VU1 starts its clock level with the EE and the worker
            // crunches from there. Nothing runs inline for this program.
            if (PX86.PS2Emulator.HWController.Vif.instance != null &&
                PX86.PS2Emulator.HWController.Vif.instance.vu1Threaded)
                VuThreadLaunch();
            if (resumeWorker)
                ResumeVuThreadAfterState();
        }

        public void ResumeMicro()
        {
            bool resumeWorker = PauseVuThreadForState();
            // MSCNT continues the current program; only a fresh StartMicro should
            // clear branch-delay and deferred E/T/D state.
            v1registers->TPC = (v1registers->position >> 1) & 0x7FFu;

            PX86.PS2Emulator.HWController.Vif.PrepareVu1Program(this);

            // Level the clock with the EE. The old vu1SyncCycles counter was incremented
            // only while the unit was Running, so time spent stopped was never owed. The
            // clock model expresses that same rule as "level at every not-running ->
            // running transition" -- and MSCNT is one. Without this the unit resumes owing
            // every EE instruction retired while it sat stopped and executes the whole
            // backlog at once, straight past whatever VIF has unpacked so far.
            runState->Count = Cpu.CPr[9];
            Running = true;
            Stalled = false;

            VpuStat = (VpuStat & ~0xFF00u) | 0x0100u;

            if (PX86.PS2Emulator.VU.VU0.VU0.instance != null)
                System.Threading.Interlocked.Or(ref PX86.PS2Emulator.VU.VU0.VU0.instance.v0registers->VPU_STAT, 0x100u);


            if (PX86.PS2Emulator.HWController.Vif.instance?.vu1Threaded == true)
                VuThreadLaunch();
            if (resumeWorker)
                ResumeVuThreadAfterState();
        }

        private static int SignExtend(int value, int bits)
        {
            int shift = 32 - bits;
            return (value << shift) >> shift;
        }

        private static void FixLowerCachedImmediates(uint u32, ref VU_ICacheEntry ic)
        {
            ic.L_IMM5 = SignExtend((int)((u32 >> 6) & 0x1F), 5);
            ic.L_IMM11 = SignExtend((int)(u32 & 0x7FF), 11);
            ic.L_IMM12 = (int)((((u32 >> 21) & 0x1u) << 11) | (u32 & 0x7FFu));
            ic.L_IMM15 = (int)((((u32 >> 21) & 0x0F) << 11) | (u32 & 0x7FF));
            ic.L_IMM16 = unchecked((short)(u32 & 0xFFFF));
            ic.L_IMM24 = (int)(u32 & 0x00FFFFFF);
        }

        // Same contract as VU0.SyncCycles: run VU1 for the EE instructions it is owed.
        // Run() settles the clock itself, by what actually retired.
        public uint SyncCycles(uint cycles)
        {
            var ee = Cpu;
            if (!Running || unchecked((int)cycles) <= 0)
                return 0;

            uint ran = Run(cycles);
            /*
            if (!ee.runState->FastBootELF)
                ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"COUNT={ee.CPr[9]:X8} PC={ee.Position:X8} {RAM.EE[ee.runState->GlobalIndex]:X8} {R5900.Disassemble(RAM.EE[ee.runState->GlobalIndex])} => vu1 sync {cycles} cycles; {ran} actually ran");
            */
            return ran;
        }

        // The interpreter's consumer-side sync. SyncX86 is the recompiler's; a
        // consumer picks between the two the way every other VU1 call site does.
        public static bool NativeSyncTraceEnabled = true;

        internal void DrainNativeSyncTrace()
        {
            if (!NativeSyncTraceEnabled)
                return;

            VU1_JITx86.NativeSyncDiagState* diag = VU1_JITx86.NativeSyncDiag;
            if (diag == null)
                return;

            int write = diag->Write;
            int read = diag->Read;
            int available = unchecked(write - read);
            if (available <= 0)
                return;

            if (available > 256)
                read = write - 256;

            uint* ring = diag->Ring;
            while (read != write)
            {
                int slot = read & 255;
                uint* rec = ring + (slot * 8);
                uint backend = rec[0];
                uint requested = rec[1];
                uint ran = rec[2];
                uint startPc = rec[3];
                uint endPc = rec[4];
                uint startCount = rec[5];
                uint endCount = rec[6];
                uint flags = rec[7];
                int running = (int)(flags & 0xFFu);
                int exitReason = unchecked((int)flags) >> 8;
                string name = backend == 2u ? "smartVU1" : "CDI1";
                ConsoleOutput.PrintLine(ConsoleColor.Gray,
                    $"[{name}] Sync({requested}) Ran={ran} PC={startPc:X4}->{endPc:X4} Count={startCount:X8}->{endCount:X8} Running={running} Exit={exitReason}");
                read++;
            }

            diag->Read = read;
        }

        public static unsafe void SyncToEe()
        {
            VU1 vu1 = instance;
            if (!vu1.Running)
                return;

            EE.EE ee = vu1.Cpu;

            // Execution is not re-entrant: an XGKICK drain inside a run can reach GIF/VIF
            // code that asks for a sync; VU1 is already level with itself at that point.
            if (vu1.inRun)
                return;

            uint startCount = vu1.runState->Count;
            uint cycles = unchecked(ee.CPr[9] - startCount);
            uint ran = vu1.SyncCycles(cycles);

            // SyncCycles/Run owns Count. If the run returned early while VU1 is still
            // active, the remainder stays owed; if the microprogram stopped, Run already
            // leveled Count to EE COUNT. Do not discard real VU1 debt here.

            ConsoleOutput.PrintLine(ConsoleColor.Gray, $"VU1 SyncToEE({cycles}) => Actually ran: {ran}");

        }

        /// <summary>
        /// Run the microprogram to its E bit, ignoring the budget. The interpreter-mode
        /// twin of FinishX86, and the same shape as VU0.FinishProgram.
        /// </summary>
        private const uint FinishYieldBudget = 4096u;

        public void FinishProgram()
        {
            // An explicit finish request gets exactly one bounded catch-up slice. It must
            // never own the emulation thread indefinitely. If the microprogram still has
            // not reached E/T/D termination after that full attempt, retire it through the
            // same architectural cleanup used by a native E-bit stop.
            if (!Running)
                return;

            Run(FinishYieldBudget);

            if (Running)
            {

                FinishNativeProgram();
            }
        }

        // Shared with the chain, which holds it for the same reason: a GIF
        // hand-off made from inside a run reaches code that asks VU1 to sync.
        internal bool inRun
        {
            get => runState->InRun != 0;
            set => runState->InRun = value ? 1 : 0;
        }

        // CTC2 requests raised by VU0's macro CTC2 (FBRST 0x200 / CMSAR1). The
        // instruction bodies only set the word; this is what acts on it, and both
        // cores go through it so neither can miss a start or a reset.
        internal unsafe void ApplyPendingVu0Control()
        {
            PX86.PS2Emulator.VU.VU0.VU0 vu0 = PX86.PS2Emulator.VU.VU0.VU0.instance;
            if (vu0 == null || vu0.v0registers->vu1Control == 0u)
                return;

            uint control = vu0.v0registers->vu1Control;
            if ((control & 0x2u) != 0u)
            {
                control &= ~0x2u;
                Running = false;
                Stalled = false;
                v1registers->FmacPipe = default;
                WaitForQ = false;
                WaitForP = false;
                VpuStat &= ~0xFF00u;
                System.Threading.Interlocked.And(ref vu0.v0registers->VPU_STAT, ~0xFF00u);
                vu0.v0registers->FBRST &= ~0xFF00u;
            }
            if ((control & 0x1u) != 0u && !Running)
            {
                control &= ~0x1u;
                StartMicro((vu0.v0registers->vu1StartAddress & 0x7FFu) << 3);
            }
            vu0.v0registers->vu1Control = control;
        }

        public bool startRec;

        public unsafe uint Run(uint cycles, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            uint ran = 0;

            inRun = true;

            // CTC2 requests raised by VU0's macro CTC2 (FBRST 0x200 / CMSAR1). The
            // instruction bodies only set the word; this loop is what acts on it.
            ApplyPendingVu0Control();

            while (ran < cycles)
            {
                if (!Running || Stalled)
                    break;
                // WAITQ/WAITP stall issue until the pending FDIV/EFU result is visible.
                // The instruction that armed the wait has already retired; consume only
                // VU issue slots here while advancing the corresponding pipelines.
                if ((WaitForQ && QBusyCycles > 0) || (WaitForP && PBusyCycles > 0))
                {
                    AdvanceFmacPipe(0);
                    AdvanceQPipe();
                    if (PBusyCycles > 0)
                        PBusyCycles--;
                    if (QBusyCycles == 0)
                        WaitForQ = false;
                    if (PBusyCycles == 0)
                        WaitForP = false;
                    AdvanceFlagCycle();
                    AdvanceXgkickClock();

                    ran++;
                    if (!TransferXgkick(false))
                        break;
                    continue;
                }

                WaitForQ = false;
                WaitForP = false;

                uint pos = v1registers->position;
                v1registers->TPC = (pos >> 1) & 0x7FFu;


                if ((pos + 1) >= CodeMem.Length)
                {
                    if (StopOnEndOfCodeMemory)
                    {
                        if (xgkickEnabled)
                            TransferXgkick(true);
                        FlushMicroPipelines();
                        Running = false;
                        VpuStat &= ~0x0100u;
                        if (PX86.PS2Emulator.VU.VU0.VU0.instance != null)
                            System.Threading.Interlocked.And(ref PX86.PS2Emulator.VU.VU0.VU0.instance.v0registers->VPU_STAT, ~0x100u);
                        Vif.NotifyVuMicroStopped(1);
                        break;
                    }

                    pos &= (uint)(CodeMem.Length - 1);
                    v1registers->position = pos;
                }

                bool applyBranchAfterThisPair = BranchPending;
                uint branchTargetAfterThisPair = BranchTarget;
                if (applyBranchAfterThisPair)
                    BranchPending = false;
                BranchDelaySlotActive = applyBranchAfterThisPair;
                BranchDelaySlotTarget = branchTargetAfterThisPair;
                bool stopAfterThisPair = EBitPending;

                CurrentInstructionPosition = (int)(pos << 2);





                uint lower = CodeMem[pos + 0];
                uint upper = CodeMem[pos + 1];



                ulong raw64 = ((ulong)upper << 32) | lower;

                ref VU_ICacheEntry ic = ref VU_ICache[pos >> 1];

                if (!ic.Valid || ic.u64 != raw64)
                {
                    int tmp_lowerIndex = MicroLowerAsm.Fetch(lower);
                    int tmp_upperIndex = MicroUpperAsm.Fetch(upper);

                    FetchLowerRegsCached(lower, tmp_lowerIndex, ref ic, this);
                    FixLowerCachedImmediates(lower, ref ic);

                    FetchUpperRegsCached(upper, tmp_upperIndex, ref ic, this);
                    BuildFmacMetadata(ref ic);

                    ic.u64 = raw64;
                    ic.Valid = true;
                }

                // VF results are written through the four-cycle FMAC pipeline. If this
                // pair reads a VF field still in flight, instruction issue stops while VU
                // time and the other independent pipelines continue to advance. VF00 is
                // never interlocked and component masks are checked independently.
                if (HasFmacReadHazard(ref ic))
                {
                    if (applyBranchAfterThisPair)
                    {
                        BranchPending = true;
                        BranchTarget = branchTargetAfterThisPair;
                    }
                    BranchDelaySlotActive = false;
                    AdvanceFmacPipe(0);
                    AdvanceQPipe();
                    if (PBusyCycles > 0)
                        PBusyCycles--;
                    if (QBusyCycles == 0)
                        WaitForQ = false;
                    if (PBusyCycles == 0)
                        WaitForP = false;
                    AdvanceFlagCycle();
                    AdvanceXgkickClock();

                    ran++;
                    if (!TransferXgkick(false))
                        break;
                    continue;
                }

                if (!ic.I_BIT &&
                    (((LowerWritesQ(ic.LowerIndex) || ic.LowerIndex == LowerOp.ASM_LOWER_WAITQ) && QBusyCycles > 0) ||
                     ((LowerWritesP(ic.LowerIndex) || ic.LowerIndex == LowerOp.ASM_LOWER_WAITP) && PBusyCycles > 0)))
                {
                    if (applyBranchAfterThisPair)
                    {
                        BranchPending = true;
                        BranchTarget = branchTargetAfterThisPair;
                    }
                    BranchDelaySlotActive = false;
                    AdvanceFmacPipe(0);
                    AdvanceQPipe();
                    if (PBusyCycles > 0)
                        PBusyCycles--;
                    AdvanceFlagCycle();
                    AdvanceXgkickClock();

                    ran++;
                    if (!TransferXgkick(false))
                        break;
                    continue;
                }

                bool currentHasEBit = ic.E_BIT;
                bool currentHasIBit = ic.I_BIT;
                bool currentHasTBit = ic.T_BIT;
                bool currentHasDBit = ic.D_BIT;
                bool currentTBitInterrupt = currentHasTBit && (Fbrst & 0x800u) != 0;
                bool currentDBitInterrupt = currentHasDBit && (Fbrst & 0x400u) != 0;

                short upperIndex = ic.UpperIndex;
                short lowerIndex = ic.LowerIndex;


                if (sRec != null)
                {
                    sRec.Tick(1, pos << 2, lower, upper);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, pos << 2, lower, upper);
                        if (sRec.LimitReached())
                        {
                            sRec.Reset();
                            startRec = false;
                        }
                    }
                    else if (sRec.IsRecording)
                    {
                        sRec.Stop(1);
                        sRec.Reset();
                    }
                }

                v1registers->position = pos + 2;

                int upperWrite = UpperVectorWrite(upperIndex, ref ic);
                int lowerWrite = !currentHasIBit ? LowerVectorWrite(lowerIndex, ref ic) : 0;
                bool suppressLowerVectorWrite = !currentHasIBit && upperWrite != 0 && upperWrite == lowerWrite;
                bool discardLower = !currentHasIBit &&
                    ((suppressLowerVectorWrite && !LowerHasNonVectorSideEffect(lowerIndex)) ||
                     (upperIndex == UpperOp.ASM_UPPER_CLIP && LowerWritesClip(lowerIndex)));
                bool restoreUpperWriteForLower = false;
                Vector4 upperWrittenValue = default;
                Vector4 oldUpperWriteValue = default;
                bool restoreClipForLower = !currentHasIBit && !discardLower &&
                    upperIndex == UpperOp.ASM_UPPER_CLIP &&
                    LowerReadsClip(lowerIndex);
                uint oldClip = 0;
                uint oldClip0 = 0, oldClip1 = 0, oldClip2 = 0, oldClip3 = 0;
                long oldClipReady0 = 0, oldClipReady1 = 0, oldClipReady2 = 0, oldClipReady3 = 0;
                int oldNextClipWrite = 0;
                uint newClip = 0;
                uint newClip0 = 0, newClip1 = 0, newClip2 = 0, newClip3 = 0;
                long newClipReady0 = 0, newClipReady1 = 0, newClipReady2 = 0, newClipReady3 = 0;
                int newNextClipWrite = 0;

                if (!currentHasIBit && !discardLower && upperWrite != 0 && ic.LowerExec != null)
                {
                    int lowerRead0 = LowerVectorRead0(lowerIndex, ref ic);
                    int lowerRead1 = LowerVectorRead1(lowerIndex, ref ic);
                    restoreUpperWriteForLower = upperWrite == lowerRead0 || upperWrite == lowerRead1;
                    if (restoreUpperWriteForLower)
                        oldUpperWriteValue = v1registers->VF[upperWrite];
                }

                if (restoreClipForLower)
                {
                    oldClip = v1registers->CLIP;
                    oldClip0 = v1registers->clipFlagPipe[0];
                    oldClip1 = v1registers->clipFlagPipe[1];
                    oldClip2 = v1registers->clipFlagPipe[2];
                    oldClip3 = v1registers->clipFlagPipe[3];
                    oldClipReady0 = v1registers->clipReadyCycle[0];
                    oldClipReady1 = v1registers->clipReadyCycle[1];
                    oldClipReady2 = v1registers->clipReadyCycle[2];
                    oldClipReady3 = v1registers->clipReadyCycle[3];
                    oldNextClipWrite = v1registers->nextClipWrite;
                }

                if (upperIndex >= 0 && ic.UpperExec != null)
                    ic.UpperExec(this, ref ic);

                if (currentHasIBit)
                {
                    v1registers->IRaw = lower;
                    FConvert.ui = lower;
                    v1registers->I = FConvert.f;
                }

                if (!currentHasIBit && lowerIndex >= 0 && !discardLower && ic.LowerExec != null)
                {
                    SuppressLowerVectorWrite = suppressLowerVectorWrite;
                    if (restoreUpperWriteForLower)
                    {
                        upperWrittenValue = v1registers->VF[upperWrite];
                        v1registers->VF[upperWrite] = oldUpperWriteValue;
                    }
                    if (restoreClipForLower)
                    {
                        newClip = v1registers->CLIP;
                        newClip0 = v1registers->clipFlagPipe[0];
                        newClip1 = v1registers->clipFlagPipe[1];
                        newClip2 = v1registers->clipFlagPipe[2];
                        newClip3 = v1registers->clipFlagPipe[3];
                        newClipReady0 = v1registers->clipReadyCycle[0];
                        newClipReady1 = v1registers->clipReadyCycle[1];
                        newClipReady2 = v1registers->clipReadyCycle[2];
                        newClipReady3 = v1registers->clipReadyCycle[3];
                        newNextClipWrite = v1registers->nextClipWrite;
                        v1registers->CLIP = oldClip;
                        v1registers->clipFlagPipe[0] = oldClip0;
                        v1registers->clipFlagPipe[1] = oldClip1;
                        v1registers->clipFlagPipe[2] = oldClip2;
                        v1registers->clipFlagPipe[3] = oldClip3;
                        v1registers->clipReadyCycle[0] = oldClipReady0;
                        v1registers->clipReadyCycle[1] = oldClipReady1;
                        v1registers->clipReadyCycle[2] = oldClipReady2;
                        v1registers->clipReadyCycle[3] = oldClipReady3;
                        v1registers->nextClipWrite = oldNextClipWrite;
                    }

                    ic.LowerExec(this, ref ic);
                    SuppressLowerVectorWrite = false;

                    if (restoreUpperWriteForLower)
                        v1registers->VF[upperWrite] = upperWrittenValue;
                    if (restoreClipForLower)
                    {
                        v1registers->CLIP = newClip;
                        v1registers->clipFlagPipe[0] = newClip0;
                        v1registers->clipFlagPipe[1] = newClip1;
                        v1registers->clipFlagPipe[2] = newClip2;
                        v1registers->clipFlagPipe[3] = newClip3;
                        v1registers->clipReadyCycle[0] = newClipReady0;
                        v1registers->clipReadyCycle[1] = newClipReady1;
                        v1registers->clipReadyCycle[2] = newClipReady2;
                        v1registers->clipReadyCycle[3] = newClipReady3;
                        v1registers->nextClipWrite = newNextClipWrite;
                    }
                }



                BranchDelaySlotActive = false;

                uint fmacStage = PackFmacStage(
                    ic.FmacUpperWrite,
                    (!currentHasIBit && !discardLower && !suppressLowerVectorWrite) ? ic.FmacLowerWrite : 0u);
                AdvanceFmacPipe(fmacStage);
                AdvanceQPipe();
                if (PBusyCycles > 0)
                    PBusyCycles--;
                if (QBusyCycles == 0)
                    WaitForQ = false;
                if (PBusyCycles == 0)
                    WaitForP = false;
                AdvanceFlagCycle();

                ran++;



                // This pair has already fully retired at this point (position was
                // advanced above, both instruction bodies already executed) -- a
                // branch due after it must be applied unconditionally, regardless of
                // what AdvanceXgkickClock()/TransferXgkick(false) below decide about
                // an unrelated, already-dispatched xgkick transfer still draining.
                // Applying it AFTER that check let a `break` on refusal skip this
                // block entirely: Position stayed at the sequential-fallthrough
                // address (pos+2) forever, and since BranchPending was already
                // cleared at the top of this iteration on the assumption the pair
                // would complete, the branch was not merely delayed -- it was
                // permanently lost. The next Run() call resumed from the wrong
                // address (see vif1-vu1-signal-stall-three-fixes-2026-08-23.md for
                // the live trace that proved this exact mechanism).
                if (applyBranchAfterThisPair)
                {
                    Position = (int)branchTargetAfterThisPair;
                    if (DelayBranchPending)
                    {
                        BranchPending = true;
                        BranchTarget = DelayBranchTarget;
                        DelayBranchPending = false;
                    }
                }

                if (currentTBitInterrupt)
                {
                    VpuStat |= 0x0400u;
                    Intc.SetInterrupt(Intc.IRQ.VU1);
                    stopAfterThisPair = true;
                }

                if (currentDBitInterrupt)
                {
                    VpuStat |= 0x0200u;
                    Intc.SetInterrupt(Intc.IRQ.VU1);
                    stopAfterThisPair = true;
                }

                if (stopAfterThisPair)
                {
                    EBitPending = false;
                    TBitPending = false;
                    DBitPending = false;
                    // A stopped VU owes the EE nothing; the unrun remainder of this
                    // budget is not a debt the next program inherits.
                    runState->Count = Cpu.CPr[9];

                    if (xgkickEnabled)
                        TransferXgkick(true);

                    FlushMicroPipelines();

                    Running = false;
                    VpuStat &= ~0x0100u;

                    if (PX86.PS2Emulator.VU.VU0.VU0.instance != null)
                        System.Threading.Interlocked.And(ref PX86.PS2Emulator.VU.VU0.VU0.instance.v0registers->VPU_STAT, ~0x100u);

                    Vif.NotifyVuMicroStopped(1);

                    break;
                }

                if (currentHasEBit)
                    EBitPending = true;

                if (currentHasTBit)
                    TBitPending = true;

                if (currentHasDBit)
                    DBitPending = true;

                AdvanceXgkickClock();
                if (!TransferXgkick(false))
                    break;
            }


            inRun = false;

            // VU1 owns its own clock. While the program is still running, advance that
            // clock only by the pairs that actually retired. An early return (for example
            // XGKICK/GIF backpressure) must preserve the unspent EE->VU debt for the next
            // run instead of pretending the unit reached the caller's target. When a
            // program stops, the stop path above already levels Count to the EE so the
            // next program starts with no inherited debt.
            if (Running)
                runState->Count = unchecked(runState->Count + (uint)ran);

            // What this run retired, published the same way the chain exit publishes it.
            // VIF reads it to tell a VU1 that simply has no budget left from one that is
            // genuinely unable to progress.
            runState->CyclesRan = unchecked((uint)ran);

            return ran;
        }

        public unsafe int Tick()
        {
            Run(1);
            return 0;
        }

        private const uint FmacDescValid = 0x00000200u;
        private const uint FmacDescBits = 0x000003FFu;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint PackFmacDescriptor(int reg, int mask)
        {
            reg &= 0x1F;
            mask &= 0xF;
            if (reg == 0 || mask == 0)
                return 0;
            return FmacDescValid | (uint)reg | ((uint)mask << 5);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static uint PackFmacStage(uint upperWrite, uint lowerWrite)
        {
            return (upperWrite & FmacDescBits) | ((lowerWrite & FmacDescBits) << 16);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void AdvanceFmacPipe(uint newestStage)
        {
            ref FmacPipe pipe = ref v1registers->FmacPipe;
            pipe.Stage3 = pipe.Stage2;
            pipe.Stage2 = pipe.Stage1;
            pipe.Stage1 = pipe.Stage0;
            pipe.Stage0 = newestStage;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool FmacDescriptorHazard(uint producer, uint reader)
        {
            if ((producer & FmacDescValid) == 0 || (reader & FmacDescValid) == 0)
                return false;
            return (producer & 0x1Fu) == (reader & 0x1Fu) &&
                   (((producer >> 5) & 0xFu) & ((reader >> 5) & 0xFu)) != 0;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool FmacStageHazard(uint stage, uint reader)
        {
            return FmacDescriptorHazard(stage & FmacDescBits, reader) ||
                   FmacDescriptorHazard((stage >> 16) & FmacDescBits, reader);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool HasFmacReadHazard(ref VU_ICacheEntry ic)
        {
            // Stage3 has reached writeback age and is readable this cycle. Only the
            // previous three issue cycles can still block the register-read stage.
            ref FmacPipe pipe = ref v1registers->FmacPipe;
            uint r0 = ic.FmacRead0;
            uint r1 = ic.FmacRead1;
            uint r2 = ic.FmacRead2;
            uint r3 = ic.FmacRead3;

            return FmacStageHazard(pipe.Stage0, r0) || FmacStageHazard(pipe.Stage1, r0) || FmacStageHazard(pipe.Stage2, r0) ||
                   FmacStageHazard(pipe.Stage0, r1) || FmacStageHazard(pipe.Stage1, r1) || FmacStageHazard(pipe.Stage2, r1) ||
                   FmacStageHazard(pipe.Stage0, r2) || FmacStageHazard(pipe.Stage1, r2) || FmacStageHazard(pipe.Stage2, r2) ||
                   FmacStageHazard(pipe.Stage0, r3) || FmacStageHazard(pipe.Stage1, r3) || FmacStageHazard(pipe.Stage2, r3);
        }

        private static int FmacComponentMask(int field)
        {
            return 0x8 >> (field & 3);
        }

        private static void AddFmacRead(ref VU_ICacheEntry ic, int reg, int mask)
        {
            uint d = PackFmacDescriptor(reg, mask);
            if (d == 0)
                return;

            int r = reg & 0x1F;
            uint mergedMask = (uint)(mask & 0xF);
            if ((ic.FmacRead0 & FmacDescValid) != 0 && (ic.FmacRead0 & 0x1F) == r)
            {
                ic.FmacRead0 |= mergedMask << 5;
                return;
            }
            if ((ic.FmacRead1 & FmacDescValid) != 0 && (ic.FmacRead1 & 0x1F) == r)
            {
                ic.FmacRead1 |= mergedMask << 5;
                return;
            }
            if ((ic.FmacRead2 & FmacDescValid) != 0 && (ic.FmacRead2 & 0x1F) == r)
            {
                ic.FmacRead2 |= mergedMask << 5;
                return;
            }
            if ((ic.FmacRead3 & FmacDescValid) != 0 && (ic.FmacRead3 & 0x1F) == r)
            {
                ic.FmacRead3 |= mergedMask << 5;
                return;
            }

            if (ic.FmacRead0 == 0) ic.FmacRead0 = d;
            else if (ic.FmacRead1 == 0) ic.FmacRead1 = d;
            else if (ic.FmacRead2 == 0) ic.FmacRead2 = d;
            else if (ic.FmacRead3 == 0) ic.FmacRead3 = d;
        }

        private static void BuildFmacMetadata(ref VU_ICacheEntry ic)
        {
            ic.FmacRead0 = 0;
            ic.FmacRead1 = 0;
            ic.FmacRead2 = 0;
            ic.FmacRead3 = 0;
            ic.FmacUpperWrite = 0;
            ic.FmacLowerWrite = 0;

            BuildUpperFmacReads(ref ic);
            if (!ic.I_BIT)
                BuildLowerFmacReads(ref ic);

            int upperWrite = UpperVectorWrite(ic.UpperIndex, ref ic);
            if (upperWrite != 0)
            {
                int upperWriteMask = ic.UpperIndex == UpperOp.ASM_UPPER_OPMSUB ? 0xE : ic.U_DEST;
                ic.FmacUpperWrite = PackFmacDescriptor(upperWrite, upperWriteMask);
            }

            if (!ic.I_BIT)
            {
                int lowerWrite = LowerVectorWrite(ic.LowerIndex, ref ic);
                if (lowerWrite != 0)
                    ic.FmacLowerWrite = PackFmacDescriptor(lowerWrite, ic.L_DEST);
            }
        }

        private static void BuildUpperFmacReads(ref VU_ICacheEntry ic)
        {
            int op = ic.UpperIndex;
            if (op < 0 || op == UpperOp.ASM_UPPER_NOP)
                return;

            if (op == UpperOp.ASM_UPPER_CLIP)
            {
                AddFmacRead(ref ic, ic.U_FS, 0xE);
                AddFmacRead(ref ic, ic.U_FT, 0x1);
                return;
            }

            if (op == UpperOp.ASM_UPPER_ABS ||
                op == UpperOp.ASM_UPPER_FTOI0 || op == UpperOp.ASM_UPPER_FTOI4 ||
                op == UpperOp.ASM_UPPER_FTOI12 || op == UpperOp.ASM_UPPER_FTOI15 ||
                op == UpperOp.ASM_UPPER_ITOF0 || op == UpperOp.ASM_UPPER_ITOF4 ||
                op == UpperOp.ASM_UPPER_ITOF12 || op == UpperOp.ASM_UPPER_ITOF15)
            {
                AddFmacRead(ref ic, ic.U_FS, ic.U_DEST);
                return;
            }

            if (op == UpperOp.ASM_UPPER_OPMULA || op == UpperOp.ASM_UPPER_OPMSUB)
            {
                AddFmacRead(ref ic, ic.U_FS, 0xE);
                AddFmacRead(ref ic, ic.U_FT, 0xE);
                return;
            }

            if (ic.U_DEST == 0)
                return;

            AddFmacRead(ref ic, ic.U_FS, ic.U_DEST);

            int broadcastMask = UpperBroadcastReadMask(op);
            if (broadcastMask != 0)
            {
                AddFmacRead(ref ic, ic.U_FT, broadcastMask);
                return;
            }

            if (!UpperUsesIOrQScalar(op))
                AddFmacRead(ref ic, ic.U_FT, ic.U_DEST);
        }

        private static bool UpperUsesIOrQScalar(int op)
        {
            return op == UpperOp.ASM_UPPER_ADDi || op == UpperOp.ASM_UPPER_ADDq ||
                   op == UpperOp.ASM_UPPER_ADDAi || op == UpperOp.ASM_UPPER_ADDAq ||
                   op == UpperOp.ASM_UPPER_MADDi || op == UpperOp.ASM_UPPER_MADDq ||
                   op == UpperOp.ASM_UPPER_MADDAi || op == UpperOp.ASM_UPPER_MADDAq ||
                   op == UpperOp.ASM_UPPER_MAXi ||
                   op == UpperOp.ASM_UPPER_MINIi ||
                   op == UpperOp.ASM_UPPER_MSUBi || op == UpperOp.ASM_UPPER_MSUBq ||
                   op == UpperOp.ASM_UPPER_MSUBAi || op == UpperOp.ASM_UPPER_MSUBAq ||
                   op == UpperOp.ASM_UPPER_MULi || op == UpperOp.ASM_UPPER_MULq ||
                   op == UpperOp.ASM_UPPER_MULAi || op == UpperOp.ASM_UPPER_MULAq ||
                   op == UpperOp.ASM_UPPER_SUBi || op == UpperOp.ASM_UPPER_SUBq ||
                   op == UpperOp.ASM_UPPER_SUBAi || op == UpperOp.ASM_UPPER_SUBAq;
        }

        private static int UpperBroadcastReadMask(int op)
        {
            if (op == UpperOp.ASM_UPPER_ADDx || op == UpperOp.ASM_UPPER_ADDAx ||
                op == UpperOp.ASM_UPPER_MADDx || op == UpperOp.ASM_UPPER_MADDAx ||
                op == UpperOp.ASM_UPPER_MAXx || op == UpperOp.ASM_UPPER_MINIx ||
                op == UpperOp.ASM_UPPER_MSUBx || op == UpperOp.ASM_UPPER_MSUBAx ||
                op == UpperOp.ASM_UPPER_MULx || op == UpperOp.ASM_UPPER_MULAx ||
                op == UpperOp.ASM_UPPER_SUBx || op == UpperOp.ASM_UPPER_SUBAx)
                return 0x8;

            if (op == UpperOp.ASM_UPPER_ADDy || op == UpperOp.ASM_UPPER_ADDAy ||
                op == UpperOp.ASM_UPPER_MADDy || op == UpperOp.ASM_UPPER_MADDAy ||
                op == UpperOp.ASM_UPPER_MAXy || op == UpperOp.ASM_UPPER_MINIy ||
                op == UpperOp.ASM_UPPER_MSUBy || op == UpperOp.ASM_UPPER_MSUBAy ||
                op == UpperOp.ASM_UPPER_MULy || op == UpperOp.ASM_UPPER_MULAy ||
                op == UpperOp.ASM_UPPER_SUBy || op == UpperOp.ASM_UPPER_SUBAy)
                return 0x4;

            if (op == UpperOp.ASM_UPPER_ADDz || op == UpperOp.ASM_UPPER_ADDAz ||
                op == UpperOp.ASM_UPPER_MADDz || op == UpperOp.ASM_UPPER_MADDAz ||
                op == UpperOp.ASM_UPPER_MAXz || op == UpperOp.ASM_UPPER_MINIz ||
                op == UpperOp.ASM_UPPER_MSUBz || op == UpperOp.ASM_UPPER_MSUBAz ||
                op == UpperOp.ASM_UPPER_MULz || op == UpperOp.ASM_UPPER_MULAz ||
                op == UpperOp.ASM_UPPER_SUBz || op == UpperOp.ASM_UPPER_SUBAz)
                return 0x2;

            if (op == UpperOp.ASM_UPPER_ADDw || op == UpperOp.ASM_UPPER_ADDAw ||
                op == UpperOp.ASM_UPPER_MADDw || op == UpperOp.ASM_UPPER_MADDAw ||
                op == UpperOp.ASM_UPPER_MAXw || op == UpperOp.ASM_UPPER_MINIw ||
                op == UpperOp.ASM_UPPER_MSUBw || op == UpperOp.ASM_UPPER_MSUBAw ||
                op == UpperOp.ASM_UPPER_MULw || op == UpperOp.ASM_UPPER_MULAw ||
                op == UpperOp.ASM_UPPER_SUBw || op == UpperOp.ASM_UPPER_SUBAw)
                return 0x1;

            return 0;
        }

        private static void BuildLowerFmacReads(ref VU_ICacheEntry ic)
        {
            int op = ic.LowerIndex;
            int component = FmacComponentMask(ic.L_FSF);
            int ftComponent = FmacComponentMask(ic.L_FTF);

            if (op == LowerOp.ASM_LOWER_DIV || op == LowerOp.ASM_LOWER_RSQRT)
            {
                AddFmacRead(ref ic, ic.L_FS, component);
                AddFmacRead(ref ic, ic.L_FT, ftComponent);
                return;
            }

            if (op == LowerOp.ASM_LOWER_SQRT)
            {
                AddFmacRead(ref ic, ic.L_FT, ftComponent);
                return;
            }

            if (op == LowerOp.ASM_LOWER_EATAN || op == LowerOp.ASM_LOWER_EEXP ||
                op == LowerOp.ASM_LOWER_ERCPR || op == LowerOp.ASM_LOWER_ERSQRT ||
                op == LowerOp.ASM_LOWER_ESIN || op == LowerOp.ASM_LOWER_ESQRT ||
                op == LowerOp.ASM_LOWER_MTIR || op == LowerOp.ASM_LOWER_RINIT ||
                op == LowerOp.ASM_LOWER_RXOR)
            {
                AddFmacRead(ref ic, ic.L_FS, component);
                return;
            }

            if (op == LowerOp.ASM_LOWER_EATANxy)
            {
                AddFmacRead(ref ic, ic.L_FS, 0xC);
                return;
            }

            if (op == LowerOp.ASM_LOWER_EATANxz)
            {
                AddFmacRead(ref ic, ic.L_FS, 0xA);
                return;
            }

            if (op == LowerOp.ASM_LOWER_ELENG || op == LowerOp.ASM_LOWER_ERLENG ||
                op == LowerOp.ASM_LOWER_ERSADD || op == LowerOp.ASM_LOWER_ESADD)
            {
                AddFmacRead(ref ic, ic.L_FS, 0xE);
                return;
            }

            if (op == LowerOp.ASM_LOWER_ESUM)
            {
                AddFmacRead(ref ic, ic.L_FS, 0xF);
                return;
            }

            if (op == LowerOp.ASM_LOWER_MOVE ||
                op == LowerOp.ASM_LOWER_SQ || op == LowerOp.ASM_LOWER_SQD || op == LowerOp.ASM_LOWER_SQI)
            {
                AddFmacRead(ref ic, ic.L_FS, ic.L_DEST);
                return;
            }

            if (op == LowerOp.ASM_LOWER_MR32)
            {
                int mask = 0;
                if ((ic.L_DEST & 0x8) != 0) mask |= 0x4; // x <- y
                if ((ic.L_DEST & 0x4) != 0) mask |= 0x2; // y <- z
                if ((ic.L_DEST & 0x2) != 0) mask |= 0x1; // z <- w
                if ((ic.L_DEST & 0x1) != 0) mask |= 0x8; // w <- x
                AddFmacRead(ref ic, ic.L_FS, mask);
            }
        }

        private static bool LowerReadsFlags(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_FCAND ||
                   lowerIndex == LowerOp.ASM_LOWER_FCEQ ||
                   lowerIndex == LowerOp.ASM_LOWER_FCGET ||
                   lowerIndex == LowerOp.ASM_LOWER_FCOR ||
                   lowerIndex == LowerOp.ASM_LOWER_FMAND ||
                   lowerIndex == LowerOp.ASM_LOWER_FMEQ ||
                   lowerIndex == LowerOp.ASM_LOWER_FMOR ||
                   lowerIndex == LowerOp.ASM_LOWER_FSAND ||
                   lowerIndex == LowerOp.ASM_LOWER_FSEQ ||
                   lowerIndex == LowerOp.ASM_LOWER_FSOR;
        }

        internal static bool LowerReadsClip(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_FCAND ||
                   lowerIndex == LowerOp.ASM_LOWER_FCEQ ||
                   lowerIndex == LowerOp.ASM_LOWER_FCGET ||
                   lowerIndex == LowerOp.ASM_LOWER_FCOR;
        }

        internal static bool LowerWritesClip(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_FCSET;
        }

        internal static bool LowerHasNonVectorSideEffect(int lowerIndex)
        {
            // When the upper and lower op write the same VF register the lower's VF write is
            // dropped, but its other effects survive: microVU mVUsetCycles keeps the op (noWriteVF)
            // when it modifies R or a VI and only NOPs it otherwise. These bodies already gate
            // their VF write on SuppressLowerVectorWrite and still run the VI/R update.
            return lowerIndex == LowerOp.ASM_LOWER_LQD ||
                   lowerIndex == LowerOp.ASM_LOWER_LQI ||
                   lowerIndex == LowerOp.ASM_LOWER_RNEXT;
        }

        internal static int UpperVectorWrite(int upperIndex, ref VU_ICacheEntry ic)
        {
            if (upperIndex < 0 ||
                upperIndex == UpperOp.ASM_UPPER_NOP ||
                upperIndex == UpperOp.ASM_UPPER_CLIP ||
                WritesAcc(upperIndex))
                return 0;

            return UpperVectorTarget(upperIndex, ref ic) & 0x1F;
        }

        internal static int LowerVectorWrite(int lowerIndex, ref VU_ICacheEntry ic)
        {
            return lowerIndex switch
            {
                LowerOp.ASM_LOWER_LQ or
                LowerOp.ASM_LOWER_LQD or
                LowerOp.ASM_LOWER_LQI or
                LowerOp.ASM_LOWER_MFIR or
                LowerOp.ASM_LOWER_MFP or
                LowerOp.ASM_LOWER_MOVE or
                LowerOp.ASM_LOWER_MR32 or
                LowerOp.ASM_LOWER_RGET or
                LowerOp.ASM_LOWER_RNEXT => ic.L_FT & 0x1F,
                _ => 0,
            };
        }

        internal static int LowerVectorRead0(int lowerIndex, ref VU_ICacheEntry ic)
        {
            return lowerIndex switch
            {
                LowerOp.ASM_LOWER_DIV or
                LowerOp.ASM_LOWER_EATAN or
                LowerOp.ASM_LOWER_EATANxy or
                LowerOp.ASM_LOWER_EATANxz or
                LowerOp.ASM_LOWER_EEXP or
                LowerOp.ASM_LOWER_ELENG or
                LowerOp.ASM_LOWER_ERCPR or
                LowerOp.ASM_LOWER_ERLENG or
                LowerOp.ASM_LOWER_ERSADD or
                LowerOp.ASM_LOWER_ERSQRT or
                LowerOp.ASM_LOWER_ESADD or
                LowerOp.ASM_LOWER_ESIN or
                LowerOp.ASM_LOWER_ESQRT or
                LowerOp.ASM_LOWER_ESUM or
                LowerOp.ASM_LOWER_MOVE or
                LowerOp.ASM_LOWER_MR32 or
                LowerOp.ASM_LOWER_MTIR or
                LowerOp.ASM_LOWER_RINIT or
                LowerOp.ASM_LOWER_RSQRT or
                LowerOp.ASM_LOWER_RXOR or
                LowerOp.ASM_LOWER_SQ or
                LowerOp.ASM_LOWER_SQD or
                LowerOp.ASM_LOWER_SQI => ic.L_FS & 0x1F,
                LowerOp.ASM_LOWER_SQRT => ic.L_FT & 0x1F,
                _ => 0,
            };
        }

        internal static int LowerVectorRead1(int lowerIndex, ref VU_ICacheEntry ic)
        {
            return lowerIndex switch
            {
                LowerOp.ASM_LOWER_DIV or
                LowerOp.ASM_LOWER_RSQRT => ic.L_FT & 0x1F,
                _ => 0,
            };
        }

        internal static bool LowerWritesQ(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_DIV ||
                   lowerIndex == LowerOp.ASM_LOWER_SQRT ||
                   lowerIndex == LowerOp.ASM_LOWER_RSQRT;
        }

        internal static bool LowerWritesP(int lowerIndex)
        {
            return lowerIndex == LowerOp.ASM_LOWER_EATAN ||
                   lowerIndex == LowerOp.ASM_LOWER_EATANxy ||
                   lowerIndex == LowerOp.ASM_LOWER_EATANxz ||
                   lowerIndex == LowerOp.ASM_LOWER_EEXP ||
                   lowerIndex == LowerOp.ASM_LOWER_ELENG ||
                   lowerIndex == LowerOp.ASM_LOWER_ERCPR ||
                   lowerIndex == LowerOp.ASM_LOWER_ERLENG ||
                   lowerIndex == LowerOp.ASM_LOWER_ERSADD ||
                   lowerIndex == LowerOp.ASM_LOWER_ERSQRT ||
                   lowerIndex == LowerOp.ASM_LOWER_ESADD ||
                   lowerIndex == LowerOp.ASM_LOWER_ESIN ||
                   lowerIndex == LowerOp.ASM_LOWER_ESQRT ||
                   lowerIndex == LowerOp.ASM_LOWER_ESUM;
        }

        internal static bool WritesAcc(int upperIndex)
        {
            return upperIndex == UpperOp.ASM_UPPER_ADDA ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAi ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAq ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAw ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAx ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAy ||
                   upperIndex == UpperOp.ASM_UPPER_ADDAz ||
                   upperIndex == UpperOp.ASM_UPPER_MADDA ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAi ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAq ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAw ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAx ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAy ||
                   upperIndex == UpperOp.ASM_UPPER_MADDAz ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBA ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAi ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAq ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAw ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAx ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAy ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBAz ||
                   upperIndex == UpperOp.ASM_UPPER_MULA ||
                   upperIndex == UpperOp.ASM_UPPER_MULAi ||
                   upperIndex == UpperOp.ASM_UPPER_MULAq ||
                   upperIndex == UpperOp.ASM_UPPER_MULAw ||
                   upperIndex == UpperOp.ASM_UPPER_MULAx ||
                   upperIndex == UpperOp.ASM_UPPER_MULAy ||
                   upperIndex == UpperOp.ASM_UPPER_MULAz ||
                   upperIndex == UpperOp.ASM_UPPER_SUBA ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAi ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAq ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAw ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAx ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAy ||
                   upperIndex == UpperOp.ASM_UPPER_SUBAz ||
                   upperIndex == UpperOp.ASM_UPPER_OPMULA;
        }

        private static bool UpperWritesMacFlags(int upperIndex)
        {
            return WritesAcc(upperIndex) ||
                   upperIndex == UpperOp.ASM_UPPER_ADD ||
                   upperIndex == UpperOp.ASM_UPPER_ADDi ||
                   upperIndex == UpperOp.ASM_UPPER_ADDq ||
                   upperIndex == UpperOp.ASM_UPPER_ADDw ||
                   upperIndex == UpperOp.ASM_UPPER_ADDx ||
                   upperIndex == UpperOp.ASM_UPPER_ADDy ||
                   upperIndex == UpperOp.ASM_UPPER_ADDz ||
                   upperIndex == UpperOp.ASM_UPPER_MADD ||
                   upperIndex == UpperOp.ASM_UPPER_MADDi ||
                   upperIndex == UpperOp.ASM_UPPER_MADDq ||
                   upperIndex == UpperOp.ASM_UPPER_MADDw ||
                   upperIndex == UpperOp.ASM_UPPER_MADDx ||
                   upperIndex == UpperOp.ASM_UPPER_MADDy ||
                   upperIndex == UpperOp.ASM_UPPER_MADDz ||
                   upperIndex == UpperOp.ASM_UPPER_MSUB ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBi ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBq ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBw ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBx ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBy ||
                   upperIndex == UpperOp.ASM_UPPER_MSUBz ||
                   upperIndex == UpperOp.ASM_UPPER_MUL ||
                   upperIndex == UpperOp.ASM_UPPER_MULi ||
                   upperIndex == UpperOp.ASM_UPPER_MULq ||
                   upperIndex == UpperOp.ASM_UPPER_MULw ||
                   upperIndex == UpperOp.ASM_UPPER_MULx ||
                   upperIndex == UpperOp.ASM_UPPER_MULy ||
                   upperIndex == UpperOp.ASM_UPPER_MULz ||
                   upperIndex == UpperOp.ASM_UPPER_OPMSUB ||
                   upperIndex == UpperOp.ASM_UPPER_SUB ||
                   upperIndex == UpperOp.ASM_UPPER_SUBi ||
                   upperIndex == UpperOp.ASM_UPPER_SUBq ||
                   upperIndex == UpperOp.ASM_UPPER_SUBw ||
                   upperIndex == UpperOp.ASM_UPPER_SUBx ||
                   upperIndex == UpperOp.ASM_UPPER_SUBy ||
                   upperIndex == UpperOp.ASM_UPPER_SUBz;
        }

        private static bool IsArithmeticUpper(int upperIndex)
        {
            return upperIndex != UpperOp.ASM_UPPER_ABS &&
                   upperIndex != UpperOp.ASM_UPPER_FTOI0 &&
                   upperIndex != UpperOp.ASM_UPPER_FTOI4 &&
                   upperIndex != UpperOp.ASM_UPPER_FTOI12 &&
                   upperIndex != UpperOp.ASM_UPPER_FTOI15;
        }

        internal static int UpperVectorTarget(int upperIndex, ref VU_ICacheEntry ic)
        {
            return upperIndex switch
            {
                UpperOp.ASM_UPPER_ABS or
                UpperOp.ASM_UPPER_FTOI0 or
                UpperOp.ASM_UPPER_FTOI12 or
                UpperOp.ASM_UPPER_FTOI15 or
                UpperOp.ASM_UPPER_FTOI4 or
                UpperOp.ASM_UPPER_ITOF0 or
                UpperOp.ASM_UPPER_ITOF12 or
                UpperOp.ASM_UPPER_ITOF15 or
                UpperOp.ASM_UPPER_ITOF4 => ic.U_FT,

                _ => ic.U_FD,
            };
        }


    }
}
