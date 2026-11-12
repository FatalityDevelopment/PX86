using PX86;
using MicroUpperAsm = global::PX86.MicroUpperAsm;
using MicroLowerAsm = global::PX86.MicroLowerAsm;
using System;
using System.Collections.Generic;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using L = global::PX86.MicroLowerAsm.OpIndexes;
using U = global::PX86.MicroUpperAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_V2
    {
        // Compile-time diagnostics only: every compiled program's pairs and native image
        // under dumps/microVU0.
        public static bool SmartProgramDumpEnabled = System.Environment.GetEnvironmentVariable("PX86_PS2_VUDUMP") == "1"; // DIAG
        private static int SmartProgramDumpSequence;

        // The compilation workspace; a program's bytes are copied into the arena.
        [ThreadStatic] private static X64Emitter _compileEmitter;
        // Generic-program FMAC fixups exist only while emitting one program.
        [ThreadStatic] private static List<int>[] _smartFmacPatchScratch;
        [ThreadStatic] private static List<int> _smartParkedFmacScratch;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static X64Emitter AcquireCompileEmitter()
        {
            X64Emitter x = _compileEmitter;
            if (x == null)
                _compileEmitter = x = new X64Emitter();
            else
                x.Reset();
            return x;
        }

        // Analysis-only arrays, reused on the compilation thread.
        private sealed class SmartArrayScratch
        {
            internal bool[][] Bools = new bool[64][];
            internal int[][] Ints = new int[64][];
            internal uint[][] Uints = new uint[64][];
            internal byte[][] Bytes = new byte[64][];
        }

        [ThreadStatic] private static SmartArrayScratch _smartGenericArrays;

        // Mutable lists/maps for one codegen pass.
        private sealed class SmartGenericCollections
        {
            internal readonly List<int> Roots = new(512);
            internal readonly List<int> CachedVf = new(16);
            internal readonly List<int> JumpPos = new(4096);
            internal readonly List<int> JumpPair = new(4096);
            internal readonly List<int> JumpKind = new(4096);
            internal readonly List<int> ImmPos = new(4096);
            internal readonly List<int> ImmPair = new(4096);
            internal readonly List<int> ImmKind = new(4096);
            internal readonly List<int> JrTableImm = new(1024);
            internal readonly Dictionary<int, int> ReloadStub = new(4096);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal void Reset()
            {
                Roots.Clear();
                CachedVf.Clear();
                JumpPos.Clear(); JumpPair.Clear(); JumpKind.Clear();
                ImmPos.Clear(); ImmPair.Clear(); ImmKind.Clear();
                JrTableImm.Clear(); ReloadStub.Clear();
            }
        }

        [ThreadStatic] private static SmartGenericCollections _smartGenericCollections;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static T[] ReuseSmartScratch<T>(ref T[][] pool, int slot, int length)
        {
            T[] values = pool[slot];
            if (values == null || values.Length < length)
                pool[slot] = values = new T[length];
            else
            {
                Array.Clear(values);
            }
            return values;
        }

        // Compile-time switches the instruction emitters read while a program compiles.
        // False while a program's FAST copy is emitted: the compiler carries the FMAC
        // pipe, so EmitSmartPair shifts nothing into the run-time pipe.
        private static bool _smartPipeLive = true;
        // The pair being emitted issues at SmartEventLimit - R10 + this.
        private static int _smartPairStall;
        // Cycles the earlier pairs of the current straight line have retired that R10 has
        // not been charged yet.
        private static int _smartCycleBias;
        // The VI backup a pair would write can only be read by the very next pair to
        // execute; when none of those is a branch reading VI, it is not emitted at all.
        private static bool _smartSkipViBackup;
        // For a branch pair: the VI the pair before it backs up (-1 none), or -2 when the
        // branch can be entered from somewhere else and the backup must be checked live.
        private static int _smartBranchBackupReg = -2;
        // Compile-time VI backup: this pair only saves the old value; this branch reads
        // the saved value (1) or the register (2) outright.
        private static bool _smartV2BackupDirect;
        private static int _smartV2BranchDirect;
        // A sticky STATUS read makes every arithmetic producer relevant, but a producer
        // superseded before any reader sees it contributes only its sticky bits.
        private static bool _smartStickyOnly;
        // A CLIP producer nothing reads before it is superseded writes the history
        // register only, not the pipe.
        private static bool _smartSkipClipRing;
        // VF registers known to hold an in-range value. VU0 keeps only VF00 here: the EE
        // can write any VF between two runs.
        private static uint _smartClampedVf = 1u;

        // VF register -> the host XMM register a program keeps it in, or -1.
        internal const int SmartCacheFirstXmm = 7;
        internal const int SmartCacheXmmCount = 9;
        private static readonly int[] _smartVfCache = CreateEmptyVfCache();
        // The program's hottest VI, sign-extended in RDI, written through.
        private static int _smartViCache = -1;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int[] CreateEmptyVfCache()
        {
            int[] map = new int[32];
            for (int r = 0; r < 32; r++) map[r] = -1;
            return map;
        }

        // VU dest mask (x = 8 ... w = 1) to a BLENDPS immediate (lane 0 = x = bit 0).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static byte BlendMask(int mask) =>
            (byte)(((mask >> 3) & 1) | ((mask >> 1) & 2) | ((mask << 1) & 4) | ((mask << 3) & 8));

        // Descriptors pack the VF register in bits 0-4, the xyzw field in bits 5-8 and
        // valid in bit 9.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool DescriptorConflicts(uint write, in VU0.VU_ICacheEntry reader)
        {
            if ((write & 0x200u) == 0)
                return false;
            return ReadConflicts(write, reader.FmacRead0) || ReadConflicts(write, reader.FmacRead1)
                || ReadConflicts(write, reader.FmacRead2) || ReadConflicts(write, reader.FmacRead3);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool ReadConflicts(uint write, uint read) =>
            (read & 0x200u) != 0 && (write & 0x1Fu) == (read & 0x1Fu) && (write & read & 0x1E0u) != 0;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitPrologue(X64Emitter x)
        {
            for (int i = 0; i < Reg.Preserved.Length; i++)
            {
                x.Push(Reg.Preserved[i]);
                x.RecordUnwindPush(Reg.Preserved[i]);
            }
            x.SubRspImm32(Reg.FrameBytes);
            x.RecordUnwindStackAllocation(Reg.FrameBytes);
        }

        // call qword ptr [R14 + slot]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitCallRoutine(X64Emitter x, int slot)
        {
            x.Code.Add(0x41); x.Code.Add(0xFF); x.Code.Add(0x96);
            x.Code.AddI32(slot);
        }

        // jmp qword ptr [R14 + slot] -- a terminal shared block, never returns.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitJumpToRoutine(X64Emitter x, int slot)
        {
            x.Code.Add(0x41); x.Code.Add(0xFF); x.Code.Add(0xA6);
            x.Code.AddI32(slot);
        }

        // stmxcsr / ldmxcsr [X64Reg.RSP + disp]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitMxcsr(X64Emitter x, bool load, int disp)
        {
            x.Code.Add(0x0F); x.Code.Add(0xAE); x.Code.Add(load ? (byte)0x94 : (byte)0x9C);
            x.Code.Add(0x24); x.Code.AddI32(disp);
        }

        // ---------------------------------------------------------------------
        //  Result stores. XMM0 holds the value; the mask uses the VU's xyzw = 8/4/2/1
        //  encoding and VF00 is hardwired, so a write to it is dropped at compile time.
        // ---------------------------------------------------------------------
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void StoreVector(X64Emitter x, int target, int mask)
        {
            if (target == 0 || mask == 0)
                return;
            if (_smartVfCache[target] >= 0)
            {
                // The register IS this VF for the run; memory is brought up to date only
                // when something outside the run could look (SmartCacheMap).
                byte cached = (byte)_smartVfCache[target];
                if (mask == 15) x.MovdquReg(cached, 0);
                else x.Blendps(cached, 0, BlendMask(mask));
                return;
            }
            StoreVectorAt(x, Reg.Vu, Vu.VF + target * 16, mask);
        }

        // StoreVector for a result that is in another XMM.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void StoreVectorFrom(X64Emitter x, int target, int mask, byte source)
        {
            if (target == 0 || mask == 0)
                return;
            if (_smartVfCache[target] >= 0)
            {
                byte cached = (byte)_smartVfCache[target];
                if (mask == 15) x.MovdquReg(cached, source);
                else x.Blendps(cached, source, BlendMask(mask));
                return;
            }
            if (source != 0)
                x.MovdquReg(0, source);
            StoreVectorAt(x, Reg.Vu, Vu.VF + target * 16, mask);
        }

        // A whole VF operand into an XMM: from the register the run keeps it in, or from
        // the register file.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void LoadVf(X64Emitter x, byte xmm, int register)
        {
            if (_smartVfCache[register] >= 0)
                x.MovdquReg(xmm, (byte)_smartVfCache[register]);
            else
                x.MovdquLoad(xmm, Reg.Vu, Vu.VF + register * 16);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void StoreVectorAt(X64Emitter x, X64Reg baseReg, int offset, int mask)
        {
            if (mask == 15)
            {
                x.MovdquStore(baseReg, offset, 0);
                return;
            }
            if (mask == 0)
                return;
            x.MovdquLoad(5, baseReg, offset);
            x.Blendps(5, 0, BlendMask(mask));
            x.MovdquStore(baseReg, offset, 5);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static string SmartDumpBaseName(int startPair)
        {
            int seq = System.Threading.Interlocked.Increment(ref SmartProgramDumpSequence);
            string dir = System.IO.Path.Combine("dumps", "microVU0");
            System.IO.Directory.CreateDirectory(dir);
            return System.IO.Path.Combine(dir, $"{seq:D6}_program_pc{startPair * 8:X4}");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void DumpSmartGenericProgram(int startPair,
            VU0.VU_ICacheEntry[] decoded, bool[] inProgram, bool[] root, int[] staticTarget,
            int[] genericEntry, ReadOnlySpan<byte> nativeCode, IntPtr nativeImage, int[] fastCode)
        {
            if (!SmartProgramDumpEnabled)
                return;

            string baseName = SmartDumpBaseName(startPair);
            var sb = new System.Text.StringBuilder(32 * 1024);
            sb.AppendLine("smartV2 VU0 program");
            sb.AppendLine($"nativeImage=0x{unchecked((ulong)nativeImage.ToInt64()):X16}");
            sb.AppendLine($"startPC=0x{startPair * 8:X4}");
            sb.AppendLine($"nativeBytes={nativeCode.Length}");
            sb.AppendLine("R PC   UPPER.LOWER       nativeOff fastOff  flags target  UPPER | LOWER");

            for (int i = 0; i < decoded.Length; i++)
            {
                if (!inProgram[i])
                    continue;

                ref VU0.VU_ICacheEntry d = ref decoded[i];
                string upper = MicroUpperAsm.Disassemble(d.UpperRaw);
                int li = MicroLowerAsm.Fetch(d.LowerRaw);
                string lower = li >= 0 && li < L.Instr.Length ? L.Instr[li] : "?";
                string flags = $"{(d.E_BIT ? 'E' : '-')}{(d.I_BIT ? 'I' : '-')}{(d.M_BIT ? 'M' : '-')}{(d.D_BIT ? 'D' : '-')}{(d.T_BIT ? 'T' : '-')}";
                string target = staticTarget[i] >= 0 ? $"0x{staticTarget[i] * 8:X4}" : "----";
                sb.Append(root[i] ? 'R' : ' ').Append(' ')
                  .Append((i * 8).ToString("X4")).Append(' ')
                  .Append(d.UpperRaw.ToString("X8")).Append('.').Append(d.LowerRaw.ToString("X8")).Append(' ')
                  .Append(genericEntry[i].ToString("X8")).Append(' ')
                  .Append(fastCode[i].ToString("X8")).Append(' ')
                  .Append(flags).Append(' ').Append(target).Append("  ")
                  .Append(upper).Append(" | ").Append(lower).AppendLine();
            }

            System.IO.File.WriteAllText(baseName + ".txt", sb.ToString());
            System.IO.File.WriteAllBytes(baseName + ".x64.bin", nativeCode);
        }

        // Advance the architectural FMAC pipe by one VU cycle. One 16-byte store: the next
        // shift's 16-byte load forwards from it. A zero producer (stall/wait ageing) leaves
        // RAX alone.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSmartAdvanceFmacPipe(X64Emitter x, int producerImmediate)
        {
            x.MovdquLoad(0, Reg.State, St.FmacPipe);
            x.Pslldq(0, 4);
            if (producerImmediate != 0)
            {
                x.MovReg32Imm32(RAX, producerImmediate);
                x.Pinsrd(0, RAX, 0);
            }
            x.MovdquStore(Reg.State, St.FmacPipe, 0);
        }

        // SmartWaitQ/P returns the number of VU cycles it consumed in RAX. Age the FMAC
        // pipe by the same count without destroying RAX (the caller still charges that
        // exact count to R10). Four or more empty cycles fully drain the 4-stage pipe.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSmartAgeFmacByWaitInRax(X64Emitter x)
        {
            x.Cmp64Imm(RAX, 0);
            int none = x.JleRel32Placeholder();
            x.Cmp64Imm(RAX, 4);
            int drain = x.JaeRel32Placeholder();
            x.Cmp64Imm(RAX, 1);
            int one = x.JeRel32Placeholder();
            x.Cmp64Imm(RAX, 2);
            int two = x.JeRel32Placeholder();

            // wait == 3
            EmitSmartAdvanceFmacPipe(x, 0);
            EmitSmartAdvanceFmacPipe(x, 0);
            EmitSmartAdvanceFmacPipe(x, 0);
            int done3 = x.JmpRel32Placeholder();

            x.PatchRel32(two, x.Position);
            EmitSmartAdvanceFmacPipe(x, 0);
            EmitSmartAdvanceFmacPipe(x, 0);
            int done2 = x.JmpRel32Placeholder();

            x.PatchRel32(one, x.Position);
            EmitSmartAdvanceFmacPipe(x, 0);
            int done1 = x.JmpRel32Placeholder();

            x.PatchRel32(drain, x.Position);
            x.MovMem32Imm32(Reg.State, St.FmacPipe + 0, 0);
            x.MovMem32Imm32(Reg.State, St.FmacPipe + 4, 0);
            x.MovMem32Imm32(Reg.State, St.FmacPipe + 8, 0);
            x.MovMem32Imm32(Reg.State, St.FmacPipe + 12, 0);

            int done = x.Position;
            x.PatchRel32(done3, done);
            x.PatchRel32(done2, done);
            x.PatchRel32(done1, done);
            x.PatchRel32(none, done);
        }

        // Consume the exact live 3/2/1-cycle FMAC RAW interlock before this pair issues.
        // If a stall cycle reaches SmartEvent, the caller services that event and resumes
        // this same unissued pair; the already-aged live pipe is then rescanned.
        // The live copy's FMAC RAW scan as one SSE pass. Off only to compare in tools.
        internal static bool SmartVectorInterlock = true;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSmartFmacInterlock(X64Emitter x, in VU0.VU_ICacheEntry p,
            List<int> eventPatches)
        {
            if (p.FmacRead0 == 0 && p.FmacRead1 == 0 && p.FmacRead2 == 0 && p.FmacRead3 == 0)
                return;

            Span<int> stagePatches = stackalloc int[3 * 8];
            Span<int> stageCounts = stackalloc int[3];
            stageCounts.Clear();
            Span<int> groupRegister = stackalloc int[4];
            Span<int> groupFields = stackalloc int[4];
            int groupCount = 0;
            for (int reader = 0; reader < 4; reader++)
            {
                uint rd = reader == 0 ? p.FmacRead0 : reader == 1 ? p.FmacRead1
                        : reader == 2 ? p.FmacRead2 : p.FmacRead3;
                if ((rd & 0x200u) == 0)
                    continue;

                int register = (int)(rd & 0x1Fu);
                int fields = (int)(rd & 0x1E0u);
                int existing = -1;
                for (int g = 0; g < groupCount; g++)
                    if (groupRegister[g] == register) { existing = g; break; }

                if (existing >= 0)
                    groupFields[existing] |= fields;
                else
                {
                    groupRegister[groupCount] = register;
                    groupFields[groupCount] = fields;
                    groupCount++;
                }
            }

            x.Mov32(RAX, Reg.State, St.FmacPipe + 0);
            x.Or32(RAX, Reg.State, St.FmacPipe + 4);
            x.Or32(RAX, Reg.State, St.FmacPipe + 8);
            x.Test32Imm(RAX, 0x02000200);
            int pipeEmpty = x.JzRel32Placeholder();

            if (!SmartVectorInterlock)
            {
                for (int stage = 0; stage < 3; stage++)
                {
                    x.Mov32(R8, Reg.State, St.FmacPipe + stage * 4);
                    x.Test32Imm(R8, 0x02000200);
                    int stageEmpty = x.JzRel32Placeholder();

                    for (int half = 0; half < 2; half++)
                    {
                        x.MovReg32Reg32(RAX, R8);
                        if (half == 1) x.Shr32Imm(RAX, 16);
                        x.Test32Imm(RAX, 0x200);
                        int noProducer = x.JzRel32Placeholder();

                        x.MovReg32Reg32(R9, RAX);
                        x.And32Imm(R9, 0x1F);
                        for (int g = 0; g < groupCount; g++)
                        {
                            x.Cmp32Imm(R9, groupRegister[g]);
                            int otherRegister = x.JnzRel32Placeholder();
                            x.Test32Imm(RAX, groupFields[g]);
                            stagePatches[stage * 8 + stageCounts[stage]++] = x.JnzRel32Placeholder();
                            x.PatchRel32(otherRegister, x.Position);
                        }
                        x.PatchRel32(noProducer, x.Position);
                    }
                    x.PatchRel32(stageEmpty, x.Position);
                }
            }
            else
            {
                // The six producer halves of stages 0-2 at once: a half is a hazard when it
                // is valid (0x200), names the register and shares a field with the read.
                // pmovmskb gives four mask bits per stage; the newest stage hit stalls most.
                x.MovdquLoad(0, Reg.State, St.FmacPipe);
                x.PxorXmm(3, 3);
                x.PxorXmm(4, 4);
                x.MovReg32Imm32(RAX, 0x021F021F);
                x.MovdXmmFromReg32(5, RAX);
                x.Pshufd(5, 5, 0x00);
                for (int g = 0; g < groupCount; g++)
                {
                    x.Pshufd(1, 0, 0xE4);
                    x.PandXmm(1, 5);
                    x.MovReg32Imm32(RAX, (0x200 | groupRegister[g]) * 0x10001);
                    x.MovdXmmFromReg32(2, RAX);
                    x.Pshufd(2, 2, 0x00);
                    x.Pcmpeqw(1, 2);
                    x.MovReg32Imm32(RAX, groupFields[g] * 0x10001);
                    x.MovdXmmFromReg32(2, RAX);
                    x.Pshufd(2, 2, 0x00);
                    x.PandXmm(2, 0);
                    x.Pcmpeqw(2, 3);
                    x.PandnXmm(2, 1);
                    x.PorXmm(4, 2);
                }
                x.Pmovmskb(RAX, 4);
                x.Test32Imm(RAX, 0x00F);
                stagePatches[stageCounts[0]++] = x.JnzRel32Placeholder();
                x.Test32Imm(RAX, 0x0F0);
                stagePatches[8 + stageCounts[1]++] = x.JnzRel32Placeholder();
                x.Test32Imm(RAX, 0xF00);
                stagePatches[16 + stageCounts[2]++] = x.JnzRel32Placeholder();
            }

            int noStall = x.JmpRel32Placeholder();
            Span<int> stalled = stackalloc int[3];
            int stalledCount = 0;
            for (int stage = 0; stage < 3; stage++)
            {
                if (stageCounts[stage] == 0)
                    continue;
                int entry = x.Position;
                for (int i = 0; i < stageCounts[stage]; i++)
                    x.PatchRel32(stagePatches[stage * 8 + i], entry);

                for (int cycle = 3 - stage; cycle > 0; cycle--)
                {
                    EmitSmartAdvanceFmacPipe(x, 0);
                    x.Add64Imm(R10, -1);
                    x.Test64RegReg(R10, R10);
                    eventPatches.Add(x.JleRel32Placeholder());
                }
                stalled[stalledCount++] = x.JmpRel32Placeholder();
            }

            x.PatchRel32(noStall, x.Position);
            for (int i = 0; i < stalledCount; i++)
                x.PatchRel32(stalled[i], x.Position);
            x.PatchRel32(pipeEmpty, x.Position);
        }

        // One pair's work, entered with R10 = SmartEventLimit - (the cycle this pair
        // starts at). Returns the pair's static cycle cost -- its FMAC stall plus the cycle
        // it issues in -- which the caller takes off R10.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitSmartPair(X64Emitter x, in VU0.VU_ICacheEntry p, int index,
            int stallCycles, bool needsMacStatus, bool parkedBranch, bool interlockAlreadyServiced = false)
        {
            int op = p.I_BIT ? -1 : p.LowerIndex;
            int up = p.UpperIndex;

            bool qInterlock = !p.I_BIT && (LowerWritesQ(op) || op == L.ASM_LOWER_WAITQ);
            bool pInterlock = !p.I_BIT && (LowerWritesP(op) || op == L.ASM_LOWER_WAITP);

            // An upper op whose right-hand operand is Q.
            bool upperReadsQ = false;
            if (SupportsUpper(up) && up != U.ASM_UPPER_OPMULA && up != U.ASM_UPPER_OPMSUB &&
                !(up == U.ASM_UPPER_NOP || up == U.ASM_UPPER_ABS || up == U.ASM_UPPER_CLIP ||
                  (up >= U.ASM_UPPER_FTOI0 && up <= U.ASM_UPPER_ITOF4) ||
                  (up >= U.ASM_UPPER_MAX && up <= U.ASM_UPPER_MINIz)))
            {
                int variant = ArithmeticVariant(up, out _);
                int rhs = variant >= 8 ? variant - 6 : variant;
                upperReadsQ = rhs == 3;
            }

            // A lower op that reads the P countdown. The VI backup the integer, LQ/SQ
            // increment and branch ops touch is an absolute cycle (SmartViExpire) they test
            // and set inline, so those pairs do not call SmartAge at all.
            bool lowerAges = !p.I_BIT && op == L.ASM_LOWER_MFP;
            int nowOffset = stallCycles + _smartCycleBias;
            _smartPairStall = nowOffset;
            bool needsAge = lowerAges || upperReadsQ;
            bool needsFlagClock = needsMacStatus || (up == U.ASM_UPPER_CLIP && !_smartSkipClipRing) ||
                (!p.I_BIT && op >= L.ASM_LOWER_FCAND && op <= L.ASM_LOWER_FSSET &&
                 (op != L.ASM_LOWER_FCSET || !_smartSkipClipRing));

            // ---- the runtime pipes, brought up to the cycle this pair issues in -----
            if ((qInterlock || pInterlock) && !interlockAlreadyServiced)
            {
                x.Mov64(RCX, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(RCX, R10);
                if (nowOffset != 0) x.Add64Imm(RCX, nowOffset);
                // -1 means "no invocation-limit probe".
                x.MovReg64Imm64(RDX, -1);
                EmitCallRoutine(x, qInterlock ? SmartWaitQSlot : SmartWaitPSlot);
                x.Sub64RegReg(R10, RAX);
            }
            else if (!(qInterlock || pInterlock) && needsAge)
            {
                // SmartAge only has work while a Q or P result is in flight.
                x.Mov32(RAX, Reg.State, St.QBusy);
                x.Or32(RAX, Reg.State, St.PBusy);
                int pipesIdle = x.JzRel32Placeholder();
                x.Mov64(RCX, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(RCX, R10);
                if (nowOffset != 0) x.Add64Imm(RCX, nowOffset);
                EmitCallRoutine(x, SmartAgeSlot);
                x.PatchRel32(pipesIdle, x.Position);
            }
            if (needsFlagClock)
            {
                x.Mov64(RAX, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(RAX, R10);
                x.Add64(RAX, Reg.State, St.SmartFlagDelta);
                if (nowOffset != 0) x.Add64Imm(RAX, nowOffset);
                x.MovMem64(Reg.Vu, Vu.FlagCycle, RAX);
            }

            // ---- the two halves ----------------------------------------------------
            // A decoded half with no native emitter is a native NOP for that half.
            bool upperEmitter = SupportsUpper(p.UpperIndex);
            bool lowerEmitter = p.I_BIT || SupportsLower(p.LowerIndex);
            int upperWrite = upperEmitter ? UpperTarget(in p) : 0;
            int lowerWrite = p.I_BIT || !lowerEmitter ? 0 : LowerTarget(in p);
            bool suppressLower = lowerEmitter && upperWrite != 0 && upperWrite == lowerWrite;
            bool discardLower = lowerEmitter && !p.I_BIT &&
                ((suppressLower && !LowerHasNonVectorSideEffect(p.LowerIndex)) ||
                 (upperEmitter && p.UpperIndex == U.ASM_UPPER_CLIP && LowerWritesClip(p.LowerIndex)));
            bool lowerReadsFs = lowerEmitter && !p.I_BIT && !discardLower && LowerReadsFsSource(p.LowerIndex);
            bool lowerReadsFt = lowerEmitter && !p.I_BIT && !discardLower && LowerReadsFt(p.LowerIndex);
            bool snapshotFs = lowerReadsFs && upperWrite != 0 && upperWrite == p.L_FS;
            bool snapshotFt = lowerReadsFt && upperWrite != 0 && upperWrite == p.L_FT;
            bool lowerReadsClip = lowerEmitter && upperEmitter && !p.I_BIT && !discardLower &&
                p.UpperIndex == U.ASM_UPPER_CLIP && LowerReadsClip(p.LowerIndex);
            bool branch = lowerEmitter && !p.I_BIT && op is
                L.ASM_LOWER_B or L.ASM_LOWER_BAL or L.ASM_LOWER_JR or L.ASM_LOWER_JALR or
                L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE or L.ASM_LOWER_IBGEZ or
                L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ;

            if (snapshotFs)
            {
                LoadVf(x, 0, p.L_FS);
                x.MovdquStore(X64Reg.RSP, Reg.ScratchVf, 0);
            }
            if (snapshotFt)
            {
                if (_smartVfCache[p.L_FT] >= 0)
                    x.Pextrd(RAX, (byte)_smartVfCache[p.L_FT], (byte)p.L_FTF);
                else
                    x.Mov32(RAX, Reg.Vu, Vu.VF + p.L_FT * 16 + p.L_FTF * 4);
                x.MovMem32(X64Reg.RSP, Reg.ScratchFt, RAX);
            }

            if (lowerReadsClip)
            {
                if (lowerEmitter && !EmitLower(x, in p, index, suppressLower, snapshotFs, snapshotFt))
                    lowerEmitter = false;
                if (upperEmitter && !EmitUpper(x, in p, needsMacStatus))
                    upperEmitter = false;
            }
            else
            {
                if (upperEmitter && !EmitUpper(x, in p, needsMacStatus))
                    upperEmitter = false;

                if (p.I_BIT)
                {
                    // I is published by the I-bit pair itself; the few I-consuming upper
                    // ops load it from memory.
                    x.MovReg32Imm32(RAX, unchecked((int)p.LowerRaw));
                    x.MovMem32(Reg.Vu, Vu.I, RAX);
                    x.MovMem32(Reg.Vu, Vu.IRaw, RAX);
                }
                else if (branch)
                {
                    // ---- branch: store the outcome and the target; the delay pair
                    // acts on it. A branch sitting in a delay pair parks its outcome
                    // instead, so the one landing is not disturbed.
                    int condSlot = parkedBranch ? Reg.ScratchParked : Reg.ScratchBranch;
                    int targetSlot = parkedBranch ? Reg.ScratchParkedTarget : Reg.ScratchTarget;

                    // A compare against zero (IBxx on one VI, or IBEQ/IBNE with VI00) whose
                    // operand is the register file itself is one 16-bit compare in memory --
                    // the signed 16-bit order is the order of the sign-extended VI.
                    int zeroTest = -1;
                    if (op is L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE)
                    {
                        if ((p.L_IS == 0) != (p.L_IT == 0))
                            zeroTest = p.L_IS == 0 ? p.L_IT : p.L_IS;
                    }
                    else if (op is L.ASM_LOWER_IBGEZ or L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ &&
                        p.L_IS != 0)
                        zeroTest = p.L_IS;
                    if (zeroTest > 0)
                    {
                        bool fromFile = zeroTest != _smartViCache &&
                            ((_smartBranchBackupReg != -2 && _smartBranchBackupReg != zeroTest) ||
                             (_smartV2BranchDirect == 2 && _smartBranchBackupReg == zeroTest));
                        if (fromFile)
                            x.CmpMem16Imm8(Reg.Vu, Vu.VI + zeroTest * 2, 0);
                        else
                        {
                            ReadBranchVI(x, RAX, zeroTest);
                            x.Cmp32Imm(RAX, 0);
                        }
                        x.SetccMem8(op switch
                        {
                            L.ASM_LOWER_IBEQ => (byte)0x94,
                            L.ASM_LOWER_IBNE => (byte)0x95,
                            L.ASM_LOWER_IBGEZ => (byte)0x9D,
                            L.ASM_LOWER_IBGTZ => (byte)0x9F,
                            L.ASM_LOWER_IBLEZ => (byte)0x9E,
                            _ => (byte)0x9C,
                        }, X64Reg.RSP, condSlot);
                    }
                    else if (op is L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE &&
                        p.L_IS != _smartViCache && p.L_IT != _smartViCache &&
                        (_smartBranchBackupReg != -2 && _smartBranchBackupReg != p.L_IS && _smartBranchBackupReg != p.L_IT))
                    {
                        // Both operands straight from the register file -- one load and a
                        // 16-bit compare against the other (equality of the 16 bits is
                        // equality of the sign-extended values).
                        x.Movzx32FromMem16(RAX, Reg.Vu, Vu.VI + p.L_IS * 2);
                        x.Alu16RegMem(0x3B, RAX, Reg.Vu, Vu.VI + p.L_IT * 2);
                        x.SetccMem8(op == L.ASM_LOWER_IBEQ ? (byte)0x94 : (byte)0x95, X64Reg.RSP, condSlot);
                    }
                    else switch (op)
                    {
                        case L.ASM_LOWER_IBEQ: case L.ASM_LOWER_IBNE:
                            ReadBranchVI(x, RAX, p.L_IS);
                            ReadBranchVI(x, RCX, p.L_IT);
                            x.Cmp32RegReg(RAX, RCX);
                            x.SetccMem8(op == L.ASM_LOWER_IBEQ ? (byte)0x94 : (byte)0x95, X64Reg.RSP, condSlot);
                            break;
                        case L.ASM_LOWER_IBGEZ: case L.ASM_LOWER_IBGTZ:
                        case L.ASM_LOWER_IBLEZ: case L.ASM_LOWER_IBLTZ:
                            ReadBranchVI(x, RAX, p.L_IS);
                            x.Cmp32Imm(RAX, 0);
                            x.SetccMem8(op switch
                            {
                                L.ASM_LOWER_IBGEZ => (byte)0x9D,
                                L.ASM_LOWER_IBGTZ => (byte)0x9F,
                                L.ASM_LOWER_IBLEZ => (byte)0x9E,
                                _ => (byte)0x9C,
                            }, X64Reg.RSP, condSlot);
                            break;
                        default:
                            // B/BAL/JR/JALR are unconditional, but still latch an explicit
                            // outcome: noBranchEntry clears this byte when the physical
                            // delay-slot address is reached as an ordinary branch target.
                            x.MovMem32Imm32(X64Reg.RSP, condSlot, 1);
                            break;
                    }

                    if (op is L.ASM_LOWER_JR or L.ASM_LOWER_JALR)
                    {
                        // A computed jump reads the live VI; VU0 code is 4 KB.
                        ReadVI(x, R8, p.L_IS);
                        x.Shl32Imm(R8, 3);
                        x.And32Imm(R8, 0xFFF);
                        x.MovMem32(X64Reg.RSP, targetSlot, R8);
                    }
                    else if (parkedBranch)
                    {
                        // A parked branch's outcome survives while the outer branch lands,
                        // so its target is spilled.
                        x.MovMem32Imm32(X64Reg.RSP, targetSlot, ((index + 1 + p.L_IMM11) << 3) & 0xFFF);
                    }

                    if ((op is L.ASM_LOWER_BAL or L.ASM_LOWER_JALR) && p.L_IT != 0)
                    {
                        // The link register holds the pair after the delay pair -- which,
                        // for a branch sitting in another branch's delay pair, is that
                        // branch's own target when it lands.
                        x.MovReg32Imm32(RAX, (index + 2) & PairIndexMask);
                        if (parkedBranch)
                        {
                            x.CmpMem8Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
                            int normalLink = x.JzRel32Placeholder();
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                            x.Add32Imm(RAX, 8);
                            x.Shr32Imm(RAX, 3);
                            x.PatchRel32(normalLink, x.Position);
                        }
                        x.MovMem16FromReg16(Reg.Vu, Vu.VI + p.L_IT * 2, RAX);
                        if (p.L_IT == _smartViCache) { x.Code.Add(0x0F); x.Code.Add(0xBF); x.Code.Add(0xF8); } // movsx edi, ax
                    }
                }
                else if (lowerEmitter && !discardLower)
                {
                    if (!EmitLower(x, in p, index, suppressLower, snapshotFs, snapshotFt))
                        lowerEmitter = false;
                }
            }

            if (p.E_BIT)
                x.MovMem32Imm32(Reg.State, St.EndsAfterPair, 1);

            if (_smartPipeLive)
            {
                uint producer = p.FmacUpperWrite |
                    ((!p.I_BIT && !discardLower && !suppressLower ? p.FmacLowerWrite : 0u) << 16);
                EmitSmartAdvanceFmacPipe(x, unchecked((int)producer));
            }

            return stallCycles + 1;
        }
    }
}
