using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The VIF command stream, as native code.
    //
    //  A geometry DMA is a run of short commands -- STCYCL, STMOD, STROW, BASE/OFFSET,
    //  UNPACK and its payload, over and over. Each used to be a managed ProcessWord, a
    //  ProcessCommand with its synchronisation checks, and for UNPACK a managed
    //  DecodeAndWriteUnpack that picks a kernel and calls it. This routine runs that
    //  stream directly from EE RAM/scratchpad: it decodes each command, writes the unit
    //  state exactly as the managed parser leaves it, and converts each UNPACK's payload
    //  straight into VU data memory with the same emitted kernels.
    //
    //  It stops, returning the index of the word it did not take, at anything it does not
    //  own: a command with the I bit, the VU- or GIF-synchronised commands VIFx86VuSync
    //  does not take (MPG, and the rest under its conditions), MSKPATH3, NOP with a queued VU start, a masked UNPACK,
    //  an UNPACK whose format, cycle or mode has no direct kernel, and any command whose
    //  payload runs past the end of the transfer. The managed parser takes that word, so
    //  every boundary keeps the exact behaviour it had.
    //
    //  int ParseCommands(uint* source, int startSlot, int totalWords, int wordIndex, byte* slots)
    //    source[i] is in qword slot slots[i] & 3, or (startSlot + i) & 3 when slots is
    //    null (a DMA transfer straight from memory). Returns the next word index.
    //  Entered only with no command open: no payload, no DIRECT, no pending interrupt
    //  stall, no stall and no latched command.
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        private static readonly System.Runtime.InteropServices.GCHandle[] vuDataPins =
            new System.Runtime.InteropServices.GCHandle[2];

        // Per format (CMD & 0x1F): the direct kernel by zero-extend bit, and the bits
        // one source vector takes. Zero bits: the parser does not own the format.
        private static nint* parserKernels;
        private static nint* parserStridedKernels;
        private static int* parserVectorBits;

        // Frame: eight pushes, then 32 bytes of shadow space, the fifth-argument slot at
        // +0x20, and the spills (RBP-based) above it.
        private const int FrameBytes = 328;
        // An UNPACK's shape: what its command (without the address), CYCLE, MODE and the start's
        // parity decide. One 48-byte block, remembered whole in the unit's shape table.
        private const int SpillShape = 256;
        private const int SpillKernel = 256;      // kernel address (direct or strided)
        private const int SpillVectors = 264;     // UNPACK vector count
        private const int SpillSourceBytes = 268; // source bytes per vector
        private const int SpillKind = 272;        // UnpackDirect / Mode / V3 / Strided
        private const int SpillCl = 276;
        private const int SpillWl = 280;
        private const int SpillWords = 284;       // payload words
        private const int SpillSourceVectors = 288;
        private const int SpillMode = 292;
        private const int SpillFormat = 296;      // CMD & 0x0F
        private const int SpillSpan = 300;        // strided: destination vectors from the first to the last
        private const int SpillShapeEntry = 304;  // 8 bytes: where to remember the shape being decided, 0 nowhere
        private const int SpillShapeKey = 312;    // 8 bytes
        // The table: 64-byte entries, the shape at +0 and its key at +48 (0: empty; no UNPACK has it).
        private const int ShapeEntries = 256;
        private const int ShapeKeyOffset = 48;

        private const int SpillWordIndex = 52;    // destination word in VU data memory
        private const int SpillDone = 72;         // vectors written so far
        private const int SpillRun = 76;          // vectors in the current call
        private const int SpillCommand = 80;      // the UNPACK command word
        private const int SpillSlots = 104;       // per-word slot bytes, or null for the pattern
        // The generic decoder's (UnpackGeneric) per-command values and cursors.
        private const int SpillSkip = 116;        // CL - WL in skip mode, else 0
        private const int SpillIsFill = 120;      // CL < WL
        private const int SpillMasked = 124;
        private const int SpillPayloadPtr = 128;  // 8 bytes
        private const int SpillDstVector = 140;
        private const int SpillConsumed = 144;    // source vectors consumed (V3 W rule)
        private const int SpillSrcOffset = 156;   // source bytes consumed
        private const int SpillIndex = 160;       // output vector
        private const int SpillLanes = 164;       // 16 bytes: x, y, z, w
        private const int SpillMaskRow = 180;
        private const int SpillPayloadBytes = 184;
        private const int SpillCodes = 192;       // 16 bytes: per mask row, the four lane codes (a byte each)
        private const int SpillSaveR12 = 208;     // the generic loop borrows R12/R13/R15
        private const int SpillSaveR13 = 212;
        private const int SpillSaveR15 = 216;
        private const int SpillOpenUnpack = 224;  // entered with the UNPACK already open (ParseOpenUnpack)
        private const int SpillRetryHeld = 228;   // entered with a held VU-synchronised command (RetryHeld)
        private const int SpillIBit = 236;        // the word index of a command with the I bit taken here, -1 none
        private const int SpillIBitPayload = 240; // that command opens a payload
        private const int SpillPlain = 232;       // generic UNPACK: every lane code 0 and MODE 0 (plain stores)

        // How an owned UNPACK is written.
        private const int UnpackDirect = 0;       // 1:1 direct kernel, or the V4-32 copy (16 source bytes)
        private const int UnpackMode = 1;         // V4-32 under MODE 1/2: ROW add
        private const int UnpackV3 = 2;           // V3-32, MODE 0
        private const int UnpackStrided = 3;      // skip mode (CL > WL), MODE 0
        private const int UnpackGeneric = 4;      // everything else of a decoded format
        private const int UnpackWidened = 5;      // CL == WL: widened to 32-bit lanes, then MODE or the mask

        private static void BuildParserTables()
        {
            if (parserKernels != null)
                return;
            parserKernels = (nint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(64, (nuint)sizeof(nint));
            parserStridedKernels = (nint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(64, (nuint)sizeof(nint));
            parserVectorBits = (int*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(32, sizeof(int));
            foreach ((uint cmd, int bits) in new[]
            {
                (0x60u, 32), (0x61u, 16), (0x62u, 8),
                (0x64u, 64), (0x65u, 32), (0x66u, 16),
                (0x6Du, 64), (0x6Eu, 32),
            })
            {
                nint signed = X86.NativeHelpers.GetVifUnpackDirect(cmd, false, out _);
                nint unsigned = X86.NativeHelpers.GetVifUnpackDirect(cmd, true, out _);
                if (signed == 0 || unsigned == 0)
                    continue;
                parserKernels[(cmd & 0x1F) * 2] = signed;
                parserKernels[(cmd & 0x1F) * 2 + 1] = unsigned;
                parserVectorBits[cmd & 0x1F] = bits;
            }
            // V4-32 is a straight copy, done inline (kernel 0); V3-32 is written inline too.
            parserVectorBits[0x6C & 0x1F] = 128;
            parserVectorBits[0x68 & 0x1F] = 96;
            // Formats only the generic decoder writes (no direct kernel): V4-5, V3-16, V3-8.
            parserVectorBits[0x6F & 0x1F] = 16;
            parserVectorBits[0x69 & 0x1F] = 48;
            parserVectorBits[0x6A & 0x1F] = 24;
            // Skip mode: the strided twins, V4-32's included.
            foreach (uint cmd in new[] { 0x60u, 0x61u, 0x62u, 0x64u, 0x65u, 0x66u, 0x6Cu, 0x6Du, 0x6Eu })
            {
                nint signed = X86.NativeHelpers.GetVifUnpackDirectStrided(cmd, false, out int bytes);
                nint unsigned = X86.NativeHelpers.GetVifUnpackDirectStrided(cmd, true, out _);
                if (signed == 0 || unsigned == 0 || bytes == 0)
                    continue;
                parserStridedKernels[(cmd & 0x1F) * 2] = signed;
                parserStridedKernels[(cmd & 0x1F) * 2 + 1] = unsigned;
            }
        }

        // Profile labels for the routine being emitted (name, code offset).
        private static System.Collections.Generic.List<(string Name, int Offset)> parserLabels;

        private static void Label(X64Emitter x, string name) => parserLabels.Add((name, x.Position));

        private static nint BuildParser(VifRuntimeState* state, int id, out nint openUnpack, out nint retryHeld)
        {
            parserLabels = new System.Collections.Generic.List<(string, int)>();
            BuildParserTables();
            uint[] data = id == 0 ? PX86.PS2Emulator.Memory.RAM.VU0_DATA : PX86.PS2Emulator.Memory.RAM.VU1_DATA;
            if (!vuDataPins[id].IsAllocated)
                vuDataPins[id] = System.Runtime.InteropServices.GCHandle.Alloc(data, System.Runtime.InteropServices.GCHandleType.Pinned);
            long dataBase = (long)vuDataPins[id].AddrOfPinnedObject();
            int dataWordCount = (int)state->DataWordCount;
            int dataWordMask = (int)state->DataWordMask;
            int dataQwordMask = (int)state->DataQwordMask;

            // Per unit, process lifetime: a shape is a pure function of its key.
            byte* unpackShapes = (byte*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc(ShapeEntries * 64, 64);
            System.Runtime.InteropServices.NativeMemory.Clear(unpackShapes, ShapeEntries * 64);

            X64Emitter x = new X64Emitter();
            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -FrameBytes);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            // Fifth argument: above the return address's shadow space, past the pushes.
            x.Mov64(RAX, RBP, FrameBytes + 8 * 8 + 0x28);
            x.MovMem64(RBP, SpillSlots, RAX);

            x.MovReg64Reg64(RSI, RCX);          // source
            x.MovReg32Reg32(R13, RDX);          // startSlot
            x.MovReg32Reg32(R12, R8);           // totalWords
            x.MovReg32Reg32(RDI, R9);           // wordIndex
            x.MovReg64Imm64(RBX, (long)state);
            x.MovReg64Imm64(R14, dataBase);

            var exits = new System.Collections.Generic.List<int>();
            var toLoop = new System.Collections.Generic.List<int>();
            x.MovMem32Imm32(RBP, SpillOpenUnpack, 0);
            x.MovMem32Imm32(RBP, SpillRetryHeld, 0);
            x.MovMem32Imm32(RBP, SpillIBit, -1);

            // Entry: nothing may be open or latched.
            x.Mov32(RAX, RBX, St.PendingCommandWords);
            x.Or32(RAX, RBX, St.PendingDirect);
            x.Or32(RAX, RBX, Off(nameof(VifRuntimeState.PendingUnpack)));
            x.Or32(RAX, RBX, Off(nameof(VifRuntimeState.PendingMpg)));
            x.Or32(RAX, RBX, St.PendingInterruptStall);
            x.Or32(RAX, RBX, St.StalledStop);
            x.Or32(RAX, RBX, St.StalledForceBreak);
            x.Or32(RAX, RBX, St.StalledInterrupt);
            x.Or32(RAX, RBX, St.WaitingExecCommandValid);
            x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
            x.Or32(RAX, RBX, St.GifWait);
            x.Cmp32Imm(RAX, 0);
            exits.Add(x.JnzRel32Placeholder());

            // A command with the I bit taken: its tail before the next word (see EmitIBitTail).
            var iBitTailCalls = new System.Collections.Generic.List<int>();
            var iBitSites = new System.Collections.Generic.List<int>();
            int loop = x.Position;
            x.CmpMem32Imm8(RBP, SpillIBit, -1);
            int noIBitTail = x.JeRel32Placeholder();
            x.Xor32RegReg(RDX, RDX);
            x.Cmp32RegReg(RDI, R12);
            int notAtEnd = x.JlRel32Placeholder();
            x.MovReg32Imm32(RDX, 1);
            x.PatchRel32(notAtEnd, x.Position);
            iBitTailCalls.Add(x.CallRel32Placeholder());
            x.Test32RegReg(RAX, RAX);
            exits.Add(x.JnzRel32Placeholder());                          // stalled: the rest waits
            x.PatchRel32(noIBitTail, x.Position);
            Label(x, "dispatch");
            x.Cmp32RegReg(RDI, R12);
            exits.Add(x.JgeRel32Placeholder());
            x.Mov32BaseIndexScale4Disp32(RAX, RSI, RDI, 0);             // EAX = command
            x.Test32Imm(RAX, unchecked((int)0x80000000u));
            iBitSites.Add(x.JnzRel32Placeholder());                      // I bit: noted, then as without
            int afterIBit = x.Position;
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);                                       // ECX = CMD
            EmitSlot(x, R15, RDI, 0, R10);                               // R15D = slot

            // ---- one table jump on CMD (the parser's own dispatch table) ----
            // Each command's handler straight from a 128-entry table, filled once the parser is
            // placed. The compare chain below is never run: it stays only as the record of which
            // handler each command goes to (its placeholders are patched as before), and its
            // final exit jump is the table's default.
            long* dispatchTable = (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(128 * 8);
            x.MovReg64Imm64(R11, (long)dispatchTable);
            x.Mov64BaseIndexScale8(R11, R11, RCX);
            x.JmpReg(R11);
            var dispatchCases = new System.Collections.Generic.List<(int Lo, int Hi, int Patch)>();
            int Case(int lo, int hi = -1)
            {
                if (hi < 0)
                {
                    x.Cmp32Imm(RCX, lo);
                    hi = lo;
                    int je = x.JeRel32Placeholder();
                    dispatchCases.Add((lo, hi, je));
                    return je;
                }
                x.Cmp32Imm(RCX, lo);
                int jge = x.JgeRel32Placeholder();
                dispatchCases.Add((lo, hi, jge));
                return jge;
            }
            // Invalid VIFcodes (and the three invalid UNPACK formats) first: their entries win.
            var toInvalid = new System.Collections.Generic.List<int>();
            for (int c = 0; c < 0x80; c++)
                if (!IsValidVifCode(c))
                    toInvalid.Add(Case(c));
            int toUnpack = Case(0x60, 0x7F);
            int toStcycl = Case(0x01);
            int toStmod = Case(0x05);
            int toNop = Case(0x00);
            int toStrow = Case(0x30);
            int toStcol = Case(0x31);
            int toStmask = Case(0x20);
            int toBase = Case(0x03);
            int toOffset = Case(0x02);
            int toItop = Case(0x04);
            int toMark = Case(0x07);
            int toDirect = -1, toDirectHl = -1, toMskpath3 = -1;
            if (id == 1)
            {
                toMskpath3 = Case(0x06);
                toDirect = Case(0x50);
                toDirectHl = Case(0x51);
            }
            var toVuSync = new System.Collections.Generic.List<int>();
            bool vuSync = id == 1 && VuSyncContext.Available
                || id == 0 && VuSyncContext.Vu0Available;
            if (vuSync)
            {
                toVuSync.Add(Case(0x14));   // MSCAL
                toVuSync.Add(Case(0x15));   // MSCALF
                toVuSync.Add(Case(0x17));   // MSCNT
                toVuSync.Add(Case(0x13));   // FLUSHA
                toVuSync.Add(Case(0x11));   // FLUSH
                toVuSync.Add(Case(0x10));   // FLUSHE
            }
            int toMpg = vuSync ? Case(0x4A) : -1;
            int dispatchDefault = x.Position;
            exits.Add(x.JmpRel32Placeholder());
            int vuSyncBlock = -1;
            if (vuSync)
            {
                foreach (int j in toVuSync) x.PatchRel32(j, x.Position);
                vuSyncBlock = x.Position;
                Label(x, "vu sync");
                if (id == 0)
                    EmitVuSyncVu0(x, exits);
                else
                    EmitVuSync(x, exits, (nint)state);
            }
            if (toMpg >= 0)
            {
                x.PatchRel32(toMpg, x.Position);
                Label(x, "mpg");
                if (id == 0)
                    EmitMpgVu0(x, exits);
                else
                    EmitMpg(x, exits);
            }

            // ---- STCYCL ----
            x.PatchRel32(toStcycl, x.Position);
            Label(x, "commands");
            EmitDecode(x);
            x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 0xFFFF);
            x.MovMem32(RBX, St.Cycle, RDX);
            x.Add32Imm(RDI, 1);
            toLoop.Add(x.JmpRel32Placeholder());

            // ---- MSKPATH3 (VIF1): M3P, and an unmask's wake-ups ----
            if (toMskpath3 >= 0)
            {
                x.PatchRel32(toMskpath3, x.Position);
                EmitDecode(x);
                EmitMskpath3(x);
                x.Add32Imm(RDI, 1);
                // An unmask woke DMA (VIF1's own may have run): the caller takes it from here.
                x.Test32RegReg(RAX, RAX);
                exits.Add(x.JnzRel32Placeholder());
                toLoop.Add(x.JmpRel32Placeholder());
            }

            // ---- an invalid VIFcode: ER1 and the force-break stall, unless VIF_ERR.ME1 masks
            // them; never the I bit's stall; the unit as ProcessCommand leaves it ----
            foreach (int j in toInvalid) x.PatchRel32(j, x.Position);
            {
                EmitDecode(x);
                x.MovMem32Imm32(RBP, SpillIBit, -1);
                x.Add32Imm(RDI, 1);
                x.Mov32(RDX, RBX, Off(nameof(VifRuntimeState.Err)));
                x.Test32Imm(RDX, 4);
                toLoop.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.StatErr1)), 1);
                x.MovMem32Imm32(RBX, St.StalledForceBreak, 1);
                // Idle: WAIT while stalled with retained input.
                x.Mov32(RDX, RBX, St.DeferredInputRead);
                x.Cmp32(RDX, RBX, Off(nameof(VifRuntimeState.DeferredInputCount)));
                exits.Add(x.JgeRel32Placeholder());
                x.MovMem32Imm32(RBX, St.Vps, 1);
                exits.Add(x.JmpRel32Placeholder());
            }

            // ---- STMOD ----
            x.PatchRel32(toStmod, x.Position);
            EmitDecode(x);
            x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 3);
            x.MovMem32(RBX, St.Mode, RDX);
            x.Add32Imm(RDI, 1);
            toLoop.Add(x.JmpRel32Placeholder());

            // ---- NOP: runs a queued VU start, which stays managed ----
            x.PatchRel32(toNop, x.Position);
            x.Mov32(RDX, RBX, St.QueuedVuCount);
            x.Cmp32Imm(RDX, 0);
            exits.Add(x.JnzRel32Placeholder());
            // A run of them (padding): each rewrites everything the one before it left, so only
            // the last is decoded. A NOP with the I bit is taken alone: VIF stalls right after it,
            // with the padding still waiting and nothing past it asked of the DMA.
            x.CmpMem32Imm8(RBP, SpillIBit, -1);
            int nopStalls = x.JnzRel32Placeholder();
            int nopRun = x.Position;
            x.MovReg32Reg32(RDX, RDI); x.Add32Imm(RDX, 1);
            x.Cmp32RegReg(RDX, R12);
            int nopLast = x.JgeRel32Placeholder();
            x.Mov32BaseIndexScale4Disp32(R8, RSI, RDX, 0);
            x.Test32Imm(R8, unchecked((int)0xFF000000u));
            int nopNext = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RAX, R8);
            x.MovReg32Reg32(RDI, RDX);
            x.PatchRel32(x.JmpRel32Placeholder(), nopRun);
            x.PatchRel32(nopLast, x.Position);
            x.PatchRel32(nopNext, x.Position);
            x.PatchRel32(nopStalls, x.Position);
            EmitSlot(x, R15, RDI, 0, R10);
            EmitDecode(x);
            x.Add32Imm(RDI, 1);
            toLoop.Add(x.JmpRel32Placeholder());

            // ---- BASE / OFFSET (VIF1 registers; VIF0 decodes them as no-ops) ----
            x.PatchRel32(toBase, x.Position);
            EmitDecode(x);
            if (id == 1)
            {
                x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 0x3FF);
                x.MovMem32(RBX, St.BaseReg, RDX);
            }
            x.Add32Imm(RDI, 1);
            toLoop.Add(x.JmpRel32Placeholder());

            x.PatchRel32(toOffset, x.Position);
            EmitDecode(x);
            if (id == 1)
            {
                x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 0x3FF);
                x.MovMem32(RBX, St.Ofst, RDX);
                x.MovMem32Imm32(RBX, St.DoubleBufferFlag, 0);
                x.Mov32(RDX, RBX, St.BaseReg); x.And32Imm(RDX, 0x3FF);
                x.MovMem32(RBX, St.Tops, RDX);
            }
            x.Add32Imm(RDI, 1);
            toLoop.Add(x.JmpRel32Placeholder());

            // ---- ITOP ----
            x.PatchRel32(toItop, x.Position);
            EmitDecode(x);
            x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 0x3FF);
            x.MovMem32(RBX, St.Itops, RDX);
            x.Add32Imm(RDI, 1);
            toLoop.Add(x.JmpRel32Placeholder());

            // ---- MARK ----
            x.PatchRel32(toMark, x.Position);
            EmitDecode(x);
            x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 0xFFFF);
            x.MovMem32(RBX, St.Mark, RDX);
            x.MovMem32Imm32(RBX, St.MarkDetected, 1);
            x.Add32Imm(RDI, 1);
            toLoop.Add(x.JmpRel32Placeholder());

            // ---- DIRECT / DIRECTHL (VIF1): opened exactly as ProcessCommand opens it, and the
            // parser returns past the command -- the payload is the DIRECT path's. A queued VU
            // start (ExecuteQueuedVu would run it) stays managed. ----
            if (id == 1)
            {
                x.PatchRel32(toDirect, x.Position);
                x.PatchRel32(toDirectHl, x.Position);
                x.Mov32(RDX, RBX, St.QueuedVuCount);
                x.Cmp32Imm(RDX, 0);
                exits.Add(x.JnzRel32Placeholder());
                EmitDecode(x);
                x.MovReg32Reg32(RDX, RAX);
                x.And32Imm(RDX, 0xFFFF);
                x.MovReg32Imm32(R8, 65536);
                x.Cmp32Imm(RDX, 0);
                x.Cmove32RegReg(RDX, R8);                                // QWC, 0 = 65536
                x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingDirectQwc)), RDX);
                x.Xor32RegReg(R8, R8);
                x.Cmp32Imm(RCX, 0x51);
                int notHl = x.JnzRel32Placeholder();
                x.MovReg32Imm32(R8, 1);
                x.PatchRel32(notHl, x.Position);
                x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingDirectHl)), R8);
                x.Mov64(R8, RBX, Off(nameof(VifRuntimeState.DirectCommandCount)));
                x.Add64Imm(R8, 1);
                x.MovMem64(RBX, Off(nameof(VifRuntimeState.DirectCommandCount)), R8);
                x.MovMem32Imm32(RBX, St.PendingDirect, 1);
                x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DirectWordCount)), 0);
                x.MovMem32Imm32(RBX, St.Vps, 3);                         // STAT_VPS_TRANSFER
                x.MovReg32Imm32(R8, 0xFF);
                x.Cmp32Imm(RDX, 0xFF);
                x.Cmovg32RegReg(RDX, R8);                                // NUM = min(QWC, 255)
                x.MovMem32(RBX, St.Num, RDX);
                x.Add32Imm(RDI, 1);
                exits.Add(x.JmpRel32Placeholder());
            }

            // ---- STMASK: one payload word ----
            x.PatchRel32(toStmask, x.Position);
            x.MovReg32Reg32(RDX, RDI); x.Add32Imm(RDX, 2);
            x.Cmp32RegReg(RDX, R12);
            exits.Add(x.JgRel32Placeholder());
            EmitDecode(x);
            x.Mov32BaseIndexScale4Disp32(RDX, RSI, RDI, 4);
            x.MovMem32(RBX, St.Mask, RDX);
            EmitPayloadEnd(x, payloadWords: 1);
            x.Add32Imm(RDI, 2);
            toLoop.Add(x.JmpRel32Placeholder());

            // ---- STROW / STCOL: four payload words ----
            foreach ((int entry, int field) in new[] { (toStrow, St.Row), (toStcol, St.Col) })
            {
                x.PatchRel32(entry, x.Position);
                x.MovReg32Reg32(RDX, RDI); x.Add32Imm(RDX, 5);
                x.Cmp32RegReg(RDX, R12);
                exits.Add(x.JgRel32Placeholder());
                EmitDecode(x);
                for (int i = 0; i < 4; i++)
                {
                    x.Mov32BaseIndexScale4Disp32(RDX, RSI, RDI, 4 + i * 4);
                    x.MovMem32(RBX, field + i * 4, RDX);
                }
                EmitPayloadEnd(x, payloadWords: 4);
                x.Add32Imm(RDI, 5);
                toLoop.Add(x.JmpRel32Placeholder());
            }

            // ---- UNPACK ----
            // Owned whenever its whole payload is inside this transfer and its format is
            // decoded here (everything but V3-16/V3-8, and WL = 0). The fast kinds take
            // what they cover; the generic decoder takes the rest -- masked, fill, skip that
            // would wrap, MODE on the narrow formats, V4-5. Everything is decided before
            // the first state write.
            x.PatchRel32(toUnpack, x.Position);
            int unpackDecide = x.Position;
            Label(x, "unpack decide");
            x.MovMem32(RBP, SpillCommand, RAX);

            // Decided before: the shape comes from the table. Left are the destination, whether
            // the payload is all here and whether a strided run stays inside the ring; failing
            // either, the command is decided in full below. EAX and ECX survive to there.
            x.Movzx32FromMem16(R11, RBX, St.Cycle);                      // CL, WL
            x.Mov32(RDX, RBX, St.Mode);
            x.Shl32Imm(RDX, 16);
            x.Or32RegReg(R11, RDX);
            x.MovReg32Reg32(RDX, R15);
            x.Shl32Imm(RDX, 31);                                         // the start's parity
            x.Or32RegReg(R11, RDX);
            x.MovReg32Reg32(R8, RAX);
            x.And32Imm(R8, 0x7FFF4000);                                  // CMD, NUM, zero-extend
            x.MovReg32Reg32(R9, R11);
            x.Xor32RegReg(R9, R8);
            x.Imul32RegRegImm32(R9, R9, unchecked((int)0x9E3779B1u));
            x.Shr32Imm(R9, 24);
            x.Shl32Imm(R9, 6);
            x.MovReg64Imm64(R10, (long)unpackShapes);
            x.Add64RegReg(R10, R9);                                      // R10 = the entry
            x.Shl64Imm(R11, 32);
            x.Or64RegReg(R11, R8);                                       // R11 = the key
            x.Cmp64(R11, R10, ShapeKeyOffset);
            int shapeUnknown = x.JnzRel32Placeholder();
            x.MovdquLoad(0, R10, 0);
            x.MovdquLoad(1, R10, 16);
            x.MovdquLoad(2, R10, 32);
            x.MovdquStore(RBP, SpillShape, 0);
            x.MovdquStore(RBP, SpillShape + 16, 1);
            x.MovdquStore(RBP, SpillShape + 32, 2);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0x3FF);
            if (id == 1)
            {
                x.Test32Imm(RAX, 0x8000);
                int noTops = x.JeRel32Placeholder();
                x.Mov32(R11, RBX, St.Tops);
                x.Add32RegReg(RDX, R11);
                x.PatchRel32(noTops, x.Position);
            }
            x.And32Imm(RDX, dataQwordMask);
            x.Shl32Imm(RDX, 2);
            x.And32Imm(RDX, dataWordMask);
            x.MovMem32(RBP, SpillWordIndex, RDX);
            x.MovReg32Reg32(R8, RDI);
            x.Add32Imm(R8, 1);
            x.Add32(R8, R10, SpillWords - SpillShape);
            x.Cmp32RegReg(R8, R12);
            int shapePastEnd = x.JgRel32Placeholder();
            x.CmpMem32Imm8(R10, SpillKind - SpillShape, UnpackStrided);
            int shapeTaken = x.JnzRel32Placeholder();
            x.Shr32Imm(RDX, 2);
            x.Add32(RDX, R10, SpillSpan - SpillShape);
            x.Cmp32Imm(RDX, dataWordCount >> 2);
            int shapeStridedTaken = x.JleRel32Placeholder();
            x.PatchRel32(shapePastEnd, x.Position);
            x.Xor32RegReg(R10, R10);                                     // known: nothing to remember
            x.PatchRel32(shapeUnknown, x.Position);
            x.MovMem64(RBP, SpillShapeEntry, R10);
            x.MovMem64(RBP, SpillShapeKey, R11);

            x.MovReg32Reg32(R9, RCX);
            x.And32Imm(R9, 0x0F);                                        // R9D = format
            x.MovMem32(RBP, SpillFormat, R9);
            x.MovReg64Imm64(R10, (long)parserVectorBits);
            x.Mov32BaseIndexScale4Disp32(R11, R10, R9, 0);               // R11D = bits/vector
            x.Cmp32Imm(R11, 0);
            exits.Add(x.JeRel32Placeholder());
            x.MovReg32Reg32(R10, R11);
            x.Shr32Imm(R10, 3);
            x.MovMem32(RBP, SpillSourceBytes, R10);

            // CL / WL (WL = 0 stays managed) and MODE.
            x.Mov32(R10, RBX, St.Cycle);
            x.MovReg32Reg32(R8, R10);
            x.And32Imm(R10, 0xFF);                                       // CL
            x.Shr32Imm(R8, 8);
            x.And32Imm(R8, 0xFF);                                        // WL
            x.Cmp32Imm(R8, 0);
            exits.Add(x.JeRel32Placeholder());
            x.MovMem32(RBP, SpillCl, R10);
            x.MovMem32(RBP, SpillWl, R8);
            x.Mov32(RDX, RBX, St.Mode);
            x.MovMem32(RBP, SpillMode, RDX);

            // Vectors (NUM, 0 = 256); source vectors -- fill mode reads CL of every WL --
            // and the payload words they take.
            x.MovReg32Reg32(RAX, RAX);
            x.Mov32(RAX, RBP, SpillCommand);
            x.Shr32Imm(RAX, 16);
            x.And32Imm(RAX, 0xFF);
            x.MovReg32Imm32(RDX, 256);
            x.Cmp32Imm(RAX, 0);
            x.Cmove32RegReg(RAX, RDX);
            x.MovMem32(RBP, SpillVectors, RAX);
            x.MovMem32(RBP, SpillSourceVectors, RAX);
            x.Cmp32RegReg(R8, R10);
            int notFillCount = x.JbeRel32Placeholder();                  // WL <= CL: all of them
            x.Xor32RegReg(RDX, RDX);
            x.MovReg32Reg32(RCX, R8);
            x.Code.Add(0xF7); x.Code.Add(0xF1);                          // div ecx: EAX groups, EDX rest
            x.Imul32RegReg(RAX, R10);
            x.Cmp32RegReg(RDX, R10);
            x.Cmovg32RegReg(RDX, R10);                                   // min(rest, CL)
            x.Add32RegReg(RAX, RDX);
            x.MovMem32(RBP, SpillSourceVectors, RAX);
            x.PatchRel32(notFillCount, x.Position);
            x.Mov32(RDX, RBP, SpillSourceVectors);
            x.Imul32RegReg(RDX, R11);
            x.Add32Imm(RDX, 31);
            x.Shr32Imm(RDX, 5);
            x.MovMem32(RBP, SpillWords, RDX);

            // Destination: ADDR (+TOPS under the FLG bit on VIF1), wrapped to the unit.
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0x3FF);
            if (id == 1)
            {
                x.Test32Imm(RAX, 0x8000);
                int noTops = x.JeRel32Placeholder();
                x.Mov32(R11, RBX, St.Tops);
                x.Add32RegReg(RDX, R11);
                x.PatchRel32(noTops, x.Position);
            }
            x.And32Imm(RDX, dataQwordMask);
            x.Shl32Imm(RDX, 2);
            x.And32Imm(RDX, dataWordMask);
            x.MovMem32(RBP, SpillWordIndex, RDX);
            x.MovReg32Reg32(RAX, RDI);
            x.Add32Imm(RAX, 1);
            x.Add32(RAX, RBP, SpillWords);
            x.Cmp32RegReg(RAX, R12);
            int payloadPastEnd = x.JgRel32Placeholder();
            x.Mov32(RAX, RBP, SpillCommand);

            // Kernel index: format * 2 + the zero-extend bit (immediate bit 14).
            x.MovReg32Reg32(R11, RAX);
            x.Shr32Imm(R11, 14);
            x.And32Imm(R11, 1);
            x.Add32RegReg(R11, R9);
            x.Add32RegReg(R11, R9);                                      // R11D = kernel index

            var owned = new System.Collections.Generic.List<int>();
            var toGeneric = new System.Collections.Generic.List<int>();
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);                                       // ECX = CMD
            var toWidened = new System.Collections.Generic.List<int>();
            x.Mov32(RDX, RBP, SpillMode);
            x.Test32Imm(RCX, 0x10);
            int unmaskedCmd = x.JzRel32Placeholder();
            // Masked, MODE 0 or 1 (MODE 2/3 write ROW back lane by lane): widened -- 1:1, skip
            // (CL > WL), or fill (CL < WL) of a 32-bit-component format other than V4.
            x.Cmp32Imm(RDX, 2);
            toGeneric.Add(x.JaeRel32Placeholder());
            x.Cmp32RegReg(R10, R8);
            toWidened.Add(x.JaeRel32Placeholder());
            EmitWidenedFillFormatCheck(x, toGeneric, toWidened);
            x.PatchRel32(unmaskedCmd, x.Position);
            x.Cmp32RegReg(R10, R8);
            int notOneToOne = x.JnzRel32Placeholder();

            // -- CL == WL --
            x.Cmp32Imm(RCX, 0x6C);
            int notV4 = x.JnzRel32Placeholder();
            x.Cmp32Imm(RDX, 1);
            int v4Mode1 = x.JeRel32Placeholder();
            x.Cmp32Imm(RDX, 2);
            int v4Mode2 = x.JeRel32Placeholder();
            x.MovMem32Imm32(RBP, SpillKind, UnpackDirect);               // copy (MODE 0/3)
            owned.Add(x.JmpRel32Placeholder());
            x.PatchRel32(v4Mode1, x.Position);
            x.PatchRel32(v4Mode2, x.Position);
            x.MovMem32Imm32(RBP, SpillKind, UnpackMode);
            owned.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notV4, x.Position);
            x.Cmp32Imm(RDX, 0);
            toWidened.Add(x.JnzRel32Placeholder());                      // MODE on a narrow format
            x.Cmp32Imm(RCX, 0x68);
            int notV3 = x.JnzRel32Placeholder();
            x.MovMem32Imm32(RBP, SpillKind, UnpackV3);
            owned.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notV3, x.Position);
            x.Cmp32Imm(RCX, 0x69);
            toWidened.Add(x.JeRel32Placeholder());                       // V3-16: no direct kernel
            x.MovReg64Imm64(R9, (long)parserKernels);
            x.Mov64BaseIndexScale8Disp32(R9, R9, R11, 0);
            x.Cmp32Imm(RCX, 0x64);
            int directNotV2 = x.JnzRel32Placeholder();
            x.Test32Imm(R15, 1);
            int directEvenAlignment = x.JnzRel32Placeholder();
            x.MovReg64Imm64(R9, (long)X86.NativeHelpers.VifUnpackV2_32ZeroW);
            x.PatchRel32(directNotV2, x.Position);
            x.PatchRel32(directEvenAlignment, x.Position);
            x.MovMem64(RBP, SpillKernel, R9);
            x.MovReg64Reg64(RAX, R9);
            x.Shr64Imm(RAX, 32);
            x.Or32RegReg(RAX, R9);
            x.Cmp32Imm(RAX, 0);
            toWidened.Add(x.JeRel32Placeholder());                       // no direct kernel (V3-8, V4-5): widened decides
            x.MovMem32Imm32(RBP, SpillKind, UnpackDirect);
            owned.Add(x.JmpRel32Placeholder());

            // -- CL != WL: fill (CL < WL) is generic; skip uses a strided kernel when it
            //    has one, MODE 0, and the run does not wrap the ring --
            x.PatchRel32(notOneToOne, x.Position);
            x.Cmp32RegReg(R10, R8);
            int notFill = x.JaeRel32Placeholder();
            EmitWidenedFillFormatCheck(x, toGeneric, toWidened);         // fill: widened when it can
            x.PatchRel32(notFill, x.Position);
            x.Cmp32Imm(RDX, 0);
            toWidened.Add(x.JnzRel32Placeholder());                      // skip under MODE: widened
            x.MovReg64Imm64(R9, (long)parserStridedKernels);
            x.Mov64BaseIndexScale8Disp32(R9, R9, R11, 0);
            x.Cmp32Imm(RCX, 0x64);
            int stridedNotV2 = x.JnzRel32Placeholder();
            x.Test32Imm(R15, 1);
            int stridedEvenAlignment = x.JnzRel32Placeholder();
            x.MovReg64Imm64(R9, (long)X86.NativeHelpers.VifUnpackV2_32ZeroWStrided);
            x.PatchRel32(stridedNotV2, x.Position);
            x.PatchRel32(stridedEvenAlignment, x.Position);
            x.MovMem64(RBP, SpillKernel, R9);
            x.MovReg64Reg64(RDX, R9);
            x.Shr64Imm(RDX, 32);
            x.Or32RegReg(RDX, R9);
            x.Cmp32Imm(RDX, 0);
            toWidened.Add(x.JeRel32Placeholder());                       // no strided kernel (V3, V4-5): widened decides
            // The last destination vector: whole groups step CL, a partial group adds its
            // vectors; a run ending on a group boundary does not pay that group's skip.
            x.Mov32(RAX, RBP, SpillVectors);
            x.Xor32RegReg(RDX, RDX);
            x.MovReg32Reg32(RCX, R8);
            x.Code.Add(0xF7); x.Code.Add(0xF1);                          // div ecx: EAX groups, EDX rest
            x.Cmp32Imm(RDX, 0);
            int restZero = x.JeRel32Placeholder();
            x.Imul32RegReg(RAX, R10);
            x.Add32RegReg(RAX, RDX);
            int spanDone = x.JmpRel32Placeholder();
            x.PatchRel32(restZero, x.Position);
            x.Add32Imm(RAX, -1);
            x.Imul32RegReg(RAX, R10);
            x.Add32RegReg(RAX, R8);
            x.PatchRel32(spanDone, x.Position);
            x.MovMem32(RBP, SpillSpan, RAX);
            x.Mov32(RDX, RBP, SpillWordIndex);
            x.Shr32Imm(RDX, 2);
            x.Add32RegReg(RAX, RDX);
            x.Cmp32Imm(RAX, dataWordCount >> 2);
            int stridedFits = x.JleRel32Placeholder();
            // Would wrap the ring: widened (its destination wraps by the mask). Not the shape's
            // doing, so not remembered. ECX was the division's divisor: the command back first.
            x.MovMem64Imm32(RBP, SpillShapeEntry, 0);
            x.Mov32(RCX, RBP, SpillCommand);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            toWidened.Add(x.JmpRel32Placeholder());
            x.PatchRel32(stridedFits, x.Position);
            x.MovMem32Imm32(RBP, SpillKind, UnpackStrided);
            owned.Add(x.JmpRel32Placeholder());

            // -- widened: every format (V4-5 under MODE 0); V3-32, V3-16, V3-8 and V4-5 are
            //    widened inline, V4-32 needs no widening, the rest by their direct kernel --
            foreach (int w in toWidened)
                x.PatchRel32(w, x.Position);
            // EAX = the format with the mask bit off. V4-5 takes no MODE (the generic decoder
            // writes its lanes unmodified): widened under MODE 0 only.
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0x6F);
            x.Cmp32Imm(RAX, 0x6F);
            int widenNotV45 = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(RBP, SpillMode, 0);
            toGeneric.Add(x.JnzRel32Placeholder());
            x.PatchRel32(widenNotV45, x.Position);
            x.MovMem64Imm32(RBP, SpillKernel, 0);
            x.Cmp32Imm(RAX, 0x6F); int widenInline = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x69); int widenInlineV316 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x68); int widenInlineV3 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x6A); int widenInlineV38 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x6C); int widenNone = x.JeRel32Placeholder();
            x.MovReg64Imm64(R9, (long)parserKernels);
            x.Mov64BaseIndexScale8Disp32(R9, R9, R11, 0);
            x.Cmp32Imm(RAX, 0x64);                                       // V2-32, masked or not
            int widenNotV2 = x.JnzRel32Placeholder();
            x.Test32Imm(R15, 1);
            int widenEvenAlignment = x.JnzRel32Placeholder();
            x.MovReg64Imm64(R9, (long)X86.NativeHelpers.VifUnpackV2_32ZeroW);
            x.PatchRel32(widenNotV2, x.Position);
            x.PatchRel32(widenEvenAlignment, x.Position);
            x.MovMem64(RBP, SpillKernel, R9);
            x.MovReg64Reg64(RAX, R9);
            x.Shr64Imm(RAX, 32);
            x.Or32RegReg(RAX, R9);
            x.Cmp32Imm(RAX, 0);
            toGeneric.Add(x.JeRel32Placeholder());
            x.PatchRel32(widenInline, x.Position);
            x.PatchRel32(widenInlineV316, x.Position);
            x.PatchRel32(widenInlineV3, x.Position);
            x.PatchRel32(widenInlineV38, x.Position);
            x.PatchRel32(widenNone, x.Position);
            x.MovMem32Imm32(RBP, SpillKind, UnpackWidened);
            owned.Add(x.JmpRel32Placeholder());

            foreach (int g in toGeneric)
                x.PatchRel32(g, x.Position);
            x.MovMem32Imm32(RBP, SpillKind, UnpackGeneric);

            // ---- owned from here ----
            foreach (int o in owned)
                x.PatchRel32(o, x.Position);
            x.Mov64(R10, RBP, SpillShapeEntry);
            x.Test64RegReg(R10, R10);
            int notRemembered = x.JeRel32Placeholder();
            x.MovdquLoad(0, RBP, SpillShape);
            x.MovdquLoad(1, RBP, SpillShape + 16);
            x.MovdquLoad(2, RBP, SpillShape + 32);
            x.MovdquStore(R10, 0, 0);
            x.MovdquStore(R10, 16, 1);
            x.MovdquStore(R10, 32, 2);
            x.Mov64(R11, RBP, SpillShapeKey);
            x.MovMem64(R10, ShapeKeyOffset, R11);
            x.PatchRel32(notRemembered, x.Position);
            x.PatchRel32(shapeTaken, x.Position);
            x.PatchRel32(shapeStridedTaken, x.Position);
            Label(x, "unpack state");
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            EmitDecode(x);

            // Taken with the command already open: what the managed in-place decode leaves
            // of it -- no command words left, the UNPACK closed, VPS idle.
            x.CmpMem32Imm8(RBP, SpillOpenUnpack, 0);
            int notOpen = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingUnpack)), 0);
            x.MovMem32Imm32(RBX, St.PendingCommandWords, 0);
            x.MovMem32Imm32(RBX, St.Vps, 0);
            x.PatchRel32(notOpen, x.Position);

            // The unit state the managed in-place UNPACK leaves behind.
            x.Mov32(RDX, RBP, SpillWordIndex);
            x.Mov32(R8, RBP, SpillVectors);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackWordIndex)), RDX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackVectorCount)), R8);
            x.Mov32(R10, RBP, SpillSourceVectors);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackSourceVectorCount)), R10);
            x.MovReg32Reg32(R10, RAX);
            x.Shr32Imm(R10, 14);
            x.And32Imm(R10, 1);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackZeroExtend)), R10);
            x.Mov32(R10, RBP, SpillWords);
            x.Shl32Imm(R10, 2);
            x.MovMem32(RBX, St.UnpackPayloadBytes, R10);
            x.MovMem32(RBX, St.UnpackPayloadOffset, R10);
            x.MovReg32Reg32(R10, R15);
            x.Add32Imm(R10, 1);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackStartAligned)), R10);
            x.MovMem32Imm32(RBX, St.UnpackWordsRemaining, 0);
            x.MovMem32Imm32(RBX, St.Num, 0);
            x.MovMem32Imm32(RBX, St.PayloadIndex, 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.MpgWordsRemaining)), 0);
            // Slot of the last payload word.
            x.Mov32(R11, RBP, SpillWords);
            x.Add32RegReg(R11, RDI);
            EmitSlot(x, R10, R11, 0, R8);
            x.MovMem32(RBX, St.ActiveWordInQword, R10);
            x.Add32Imm(R10, 1);
            x.And32Imm(R10, 3);
            x.MovMem32(RBX, St.StreamWordOffset, R10);

            var written = new System.Collections.Generic.List<int>();
            x.Mov32(R10, RBP, SpillKind);
            x.Cmp32Imm(R10, UnpackMode);
            int toModeKind = x.JeRel32Placeholder();
            x.Cmp32Imm(R10, UnpackV3);
            int toV3Kind = x.JeRel32Placeholder();
            x.Cmp32Imm(R10, UnpackStrided);
            int toStridedKind = x.JeRel32Placeholder();
            x.Cmp32Imm(R10, UnpackGeneric);
            int toGenericKind = x.JeRel32Placeholder();
            x.Cmp32Imm(R10, UnpackWidened);
            int toWidenedKind = x.JeRel32Placeholder();

            // -- 1:1 direct kernel / V4-32 copy, split only where the VU data ring wraps --
            Label(x, "direct/copy");
            x.MovMem32Imm32(RBP, SpillDone, 0);
            int chunkLoop = x.Position;
            x.Mov32(RCX, RBP, SpillDone);
            x.Mov32(RDX, RBP, SpillVectors);
            x.Cmp32RegReg(RCX, RDX);
            written.Add(x.JgeRel32Placeholder());
            x.MovReg32Reg32(RDX, RCX);
            x.Shl32Imm(RDX, 2);
            x.Mov32(R8, RBP, SpillWordIndex);
            x.Add32RegReg(RDX, R8);
            x.And32Imm(RDX, dataWordMask);                               // EDX = destination word
            x.Mov32(R8, RBP, SpillVectors);
            x.Sub32RegReg(R8, RCX);                                      // vectors left
            x.MovReg32Imm32(R9, dataWordCount);
            x.Sub32RegReg(R9, RDX);
            x.Shr32Imm(R9, 2);                                           // vectors to the ring's end
            x.Cmp32RegReg(R8, R9);
            x.Cmovg32RegReg(R8, R9);
            x.MovMem32(RBP, SpillRun, R8);
            // RCX = source + (wordIndex + 1) * 4 + done * sourceBytes
            x.Mov32(R9, RBP, SpillSourceBytes);
            x.Imul32RegReg(R9, RCX);
            x.MovReg32Reg32(RCX, RDI);
            x.Shl64Imm(RCX, 2);
            x.Add64RegReg(RCX, RSI);
            x.Add64Imm(RCX, 4);
            x.Add64RegReg(RCX, R9);
            // RDX = VU data + destination word * 4
            x.Shl64Imm(RDX, 2);
            x.Add64RegReg(RDX, R14);
            // V4-32 (16 source bytes a vector) is a straight copy; the rest call their kernel.
            x.Mov32(RAX, RBP, SpillSourceBytes);
            x.Cmp32Imm(RAX, 16);
            int copy = x.JeRel32Placeholder();
            x.Mov64(RAX, RBP, SpillKernel);
            x.CallReg(RAX);
            int afterCall = x.JmpRel32Placeholder();
            x.PatchRel32(copy, x.Position);
            int copyLoop = x.Position;
            x.MovdquLoad(0, RCX, 0);
            x.MovdquStore(RDX, 0, 0);
            x.Add64Imm(RCX, 16);
            x.Add64Imm(RDX, 16);
            x.Add32Imm(R8, -1);
            int copyAgain = x.JnzRel32Placeholder();
            x.PatchRel32(copyAgain, copyLoop);
            x.PatchRel32(afterCall, x.Position);
            x.Mov32(RCX, RBP, SpillDone);
            x.Mov32(RDX, RBP, SpillRun);
            x.Add32RegReg(RCX, RDX);
            x.MovMem32(RBP, SpillDone, RCX);
            int chunkAgain = x.JmpRel32Placeholder();
            x.PatchRel32(chunkAgain, chunkLoop);

            // Per-vector loops below: RCX = source vector, R8D = vector index,
            // R9D = vectors, R10D = destination word base.
            // -- V4-32 under MODE 1 (dst = src + ROW) or MODE 2 (ROW += src, dst = ROW) --
            x.PatchRel32(toModeKind, x.Position);
            Label(x, "V4-32 MODE");
            x.MovdquLoad(1, RBX, St.Row);
            x.MovReg32Reg32(RCX, RDI);
            x.Shl64Imm(RCX, 2);
            x.Add64RegReg(RCX, RSI);
            x.Add64Imm(RCX, 4);
            x.Xor32RegReg(R8, R8);
            x.Mov32(R9, RBP, SpillVectors);
            x.Mov32(R10, RBP, SpillWordIndex);
            x.Mov32(R11, RBP, SpillMode);
            int modeLoop = x.Position;
            x.MovReg32Reg32(RDX, R8);
            x.Shl32Imm(RDX, 2);
            x.Add32RegReg(RDX, R10);
            x.And32Imm(RDX, dataWordMask);
            x.Shl64Imm(RDX, 2);
            x.Add64RegReg(RDX, R14);
            x.MovdquLoad(0, RCX, 0);
            x.Cmp32Imm(R11, 2);
            int mode2 = x.JeRel32Placeholder();
            x.Paddd(0, 1);
            x.MovdquStore(RDX, 0, 0);
            int modeNext = x.JmpRel32Placeholder();
            x.PatchRel32(mode2, x.Position);
            x.Paddd(1, 0);
            x.MovdquStore(RDX, 0, 1);
            x.PatchRel32(modeNext, x.Position);
            x.Add64Imm(RCX, 16);
            x.Add32Imm(R8, 1);
            x.Cmp32RegReg(R8, R9);
            int modeAgain = x.JlRel32Placeholder();
            x.PatchRel32(modeAgain, modeLoop);
            x.Cmp32Imm(R11, 2);
            int noRowBack = x.JnzRel32Placeholder();
            x.MovdquStore(RBX, St.Row, 1);
            x.PatchRel32(noRowBack, x.Position);
            written.Add(x.JmpRel32Placeholder());

            // -- V3-32: XYZ from the payload; W is the next source word on vectors of the
            //    start parity ((slot + 1) & 1), zero on the others and on the last vector --
            x.PatchRel32(toV3Kind, x.Position);
            Label(x, "V3-32");
            x.MovReg32Reg32(RCX, RDI);
            x.Shl64Imm(RCX, 2);
            x.Add64RegReg(RCX, RSI);
            x.Add64Imm(RCX, 4);
            x.Xor32RegReg(R8, R8);
            x.Mov32(R9, RBP, SpillVectors);
            x.Mov32(R10, RBP, SpillWordIndex);
            x.MovReg32Reg32(R11, R15);
            x.Add32Imm(R11, 1);
            x.And32Imm(R11, 1);                                          // R11D = W parity
            int v3Loop = x.Position;
            x.MovReg32Reg32(RDX, R8);
            x.Shl32Imm(RDX, 2);
            x.Add32RegReg(RDX, R10);
            x.And32Imm(RDX, dataWordMask);
            x.Shl64Imm(RDX, 2);
            x.Add64RegReg(RDX, R14);
            x.Mov32(RAX, RCX, 0); x.MovMem32(RDX, 0, RAX);
            x.Mov32(RAX, RCX, 4); x.MovMem32(RDX, 4, RAX);
            x.Mov32(RAX, RCX, 8); x.MovMem32(RDX, 8, RAX);
            x.Xor32RegReg(RAX, RAX);
            x.MovReg32Reg32(R9, R8);
            x.Add32Imm(R9, 1);
            x.Mov32(RBX, RBP, SpillVectors);                              // (RBX restored below)
            x.Cmp32RegReg(R9, RBX);
            int v3Last = x.JgeRel32Placeholder();                        // last vector: W = 0
            x.MovReg32Reg32(R9, R8);
            x.And32Imm(R9, 1);
            x.Cmp32RegReg(R9, R11);
            int v3ZeroW = x.JnzRel32Placeholder();
            x.Mov32(RAX, RCX, 12);
            x.PatchRel32(v3Last, x.Position);
            x.PatchRel32(v3ZeroW, x.Position);
            x.MovMem32(RDX, 12, RAX);
            x.Add64Imm(RCX, 12);
            x.Add32Imm(R8, 1);
            x.Cmp32RegReg(R8, RBX);
            int v3Again = x.JlRel32Placeholder();
            x.PatchRel32(v3Again, v3Loop);
            x.MovReg64Imm64(RBX, (long)state);
            written.Add(x.JmpRel32Placeholder());

            // -- skip mode: one strided call, WL vectors a group, CL - WL skipped --
            x.PatchRel32(toStridedKind, x.Position);
            Label(x, "strided");
            x.MovReg32Reg32(RCX, RDI);
            x.Shl64Imm(RCX, 2);
            x.Add64RegReg(RCX, RSI);
            x.Add64Imm(RCX, 4);
            x.Mov32(RDX, RBP, SpillWordIndex);
            x.Shl64Imm(RDX, 2);
            x.Add64RegReg(RDX, R14);
            x.Mov32(R8, RBP, SpillVectors);
            x.Mov32(R9, RBP, SpillWl);
            x.Mov32(RAX, RBP, SpillCl);
            x.Sub32RegReg(RAX, R9);
            x.Shl32Imm(RAX, 4);
            x.MovMem64(RBP, 0x20, RAX);                                  // fifth argument: skip bytes
            x.Mov64(RAX, RBP, SpillKernel);
            x.CallReg(RAX);
            written.Add(x.JmpRel32Placeholder());

            // -- widened (CL == WL): the payload as four 32-bit lanes a vector, then MODE or the
            //    mask -- the managed narrow-MODE and masked-blend paths, and the generic decoder's
            //    values (V3-16's W rule included) --
            x.PatchRel32(toWidenedKind, x.Position);
            Label(x, "widened");
            EmitWidenedUnpack(x, state, written, dataWordMask);

            // -- the generic decoder --
            x.PatchRel32(toGenericKind, x.Position);
            Label(x, "generic setup");
            EmitGenericUnpack(x, written, dataWordMask, dataQwordMask);

            foreach (int w in written)
                x.PatchRel32(w, x.Position);

            // V4-32 under MODE 3 leaves ROW holding the last vector written.
            x.Mov32(RAX, RBX, Off(nameof(VifRuntimeState.PendingCommandCode)));
            x.Cmp32Imm(RAX, 0x6C);
            int noRow = x.JnzRel32Placeholder();
            x.Mov32(RAX, RBX, St.Mode);
            x.Cmp32Imm(RAX, 3);
            int noRow2 = x.JnzRel32Placeholder();
            x.Mov32(RAX, RBP, SpillCl);
            x.Mov32(RDX, RBP, SpillWl);
            x.Cmp32RegReg(RAX, RDX);
            int noRow3 = x.JnzRel32Placeholder();
            x.Mov32(RCX, RBP, SpillVectors);
            x.Shl32Imm(RCX, 2);                                          // last vector at payload word (n-1)*4
            x.Add32RegReg(RCX, RDI);
            x.Add32Imm(RCX, -3);                                         // + 1 (command) - 4
            for (int i = 0; i < 4; i++)
            {
                x.Mov32BaseIndexScale4Disp32(RDX, RSI, RCX, i * 4);
                x.MovMem32(RBX, St.Row + i * 4, RDX);
            }
            x.PatchRel32(noRow, x.Position);
            x.PatchRel32(noRow2, x.Position);
            x.PatchRel32(noRow3, x.Position);

            x.Mov32(RDX, RBP, SpillWords);
            x.Add32RegReg(RDI, RDX);
            x.Add32Imm(RDI, 1);
            toLoop.Add(x.JmpRel32Placeholder());

            foreach (int j in toLoop)
                x.PatchRel32(j, loop);

            // ---- an UNPACK whose payload runs past the transfer: opened, as ProcessWord and
            // ProcessCommand open it, and the parser returns past its header (the payload is
            // the managed parser's, or a later transfer's). Not for the open-UNPACK entry. ----
            x.PatchRel32(payloadPastEnd, x.Position);
            Label(x, "unpack open");
            x.CmpMem32Imm8(RBP, SpillOpenUnpack, 0);
            exits.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, RBP, SpillCommand);
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            EmitDecode(x);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.PendingUnpack)), 1);
            x.Mov32(RDX, RBP, SpillVectors);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackVectorCount)), RDX);
            x.Mov32(RDX, RBP, SpillSourceVectors);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackSourceVectorCount)), RDX);
            x.MovReg32Reg32(RDX, RAX);
            x.Shr32Imm(RDX, 14);
            x.And32Imm(RDX, 1);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackZeroExtend)), RDX);
            x.Mov32(RDX, RBP, SpillWordIndex);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackWordIndex)), RDX);
            x.Mov32(RDX, RBP, SpillWords);
            x.MovMem32(RBX, St.UnpackWordsRemaining, RDX);
            x.MovMem32(RBX, St.PendingCommandWords, RDX);
            x.Shl32Imm(RDX, 2);
            x.MovMem32(RBX, St.UnpackPayloadBytes, RDX);
            x.MovMem32Imm32(RBX, St.UnpackPayloadOffset, 0);
            x.MovReg32Reg32(RDX, R15);
            x.And32Imm(RDX, 3);
            x.Add32Imm(RDX, 1);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.UnpackStartAligned)), RDX);
            x.MovMem32Imm32(RBX, St.Vps, 1);                            // STAT_VPS_WAIT
            x.Add32Imm(RDI, 1);
            exits.Add(x.JmpRel32Placeholder());

            int exit = x.Position;
            Label(x, "exit");
            foreach (int j in exits)
                x.PatchRel32(j, exit);
            // A command with the I bit that this call took (the index is past it): its tail,
            // as at the transfer's end. One it did not take is the managed parser's, whole.
            {
                x.CmpMem32Imm8(RBP, SpillIBit, -1);
                int none = x.JeRel32Placeholder();
                x.Cmp32(RDI, RBP, SpillIBit);
                int notTaken = x.JleRel32Placeholder();
                x.MovReg32Imm32(RDX, 1);
                iBitTailCalls.Add(x.CallRel32Placeholder());
                int tailDone = x.JmpRel32Placeholder();
                x.PatchRel32(notTaken, x.Position);
                x.MovMem32Imm32(RBP, SpillIBit, -1);
                x.PatchRel32(none, x.Position);
                x.PatchRel32(tailDone, x.Position);
            }
            x.MovReg32Reg32(RAX, RDI);
            x.Add64Imm(X64Reg.RSP, FrameBytes);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            // ---- the I bit: with VIF_ERR.MII clear, the command's index noted and whether it
            // opens a payload; the command then runs as it would without ----
            foreach (int j in iBitSites) x.PatchRel32(j, x.Position);
            {
                x.Mov32(RDX, RBX, Off(nameof(VifRuntimeState.Err)));
                x.Test32Imm(RDX, 1);
                x.PatchRel32(x.JnzRel32Placeholder(), afterIBit);
                x.MovMem32(RBP, SpillIBit, RDI);
                x.MovReg32Reg32(RCX, RAX);
                x.Shr32Imm(RCX, 24);
                x.And32Imm(RCX, 0x7F);
                x.MovReg32Imm32(RDX, 1);
                var payload = new System.Collections.Generic.List<int>();
                foreach (int c in new[] { 0x20, 0x30, 0x31, 0x4A, 0x50, 0x51 })
                {
                    x.Cmp32Imm(RCX, c);
                    payload.Add(x.JeRel32Placeholder());
                }
                x.Cmp32Imm(RCX, 0x60);
                payload.Add(x.JaeRel32Placeholder());
                x.Xor32RegReg(RDX, RDX);
                foreach (int j in payload) x.PatchRel32(j, x.Position);
                x.MovMem32(RBP, SpillIBitPayload, RDX);
                x.PatchRel32(x.JmpRel32Placeholder(), afterIBit);
            }
            int iBitTail = x.Position;
            Label(x, "i bit");
            EmitIBitTail(x, id);
            foreach (int c in iBitTailCalls) x.PatchRel32(c, iBitTail);

            // ---- ParseOpenUnpack: the same routine, entered with an UNPACK the managed parser
            // opened (its header was the last word of an earlier transfer, the TTE words of a
            // DMA tag) and whose whole payload starts at wordIndex. The header is placed one
            // word before the payload, which is also its qword slot, and the UNPACK runs as if
            // parsed here; parsing then goes on. Declined, it returns wordIndex - 1 with the
            // unit untouched. Only for a transfer straight from memory (no slot array). The
            // caller passes a frame starting one word early, so that index is never negative
            // (the copy paths address [source + index * 4] with the full register).
            var openExits = new System.Collections.Generic.List<int>();
            int openUnpackEntry = x.Position;
            Label(x, "open unpack");
            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -FrameBytes);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            x.Mov64(RAX, RBP, FrameBytes + 8 * 8 + 0x28);
            x.MovMem64(RBP, SpillSlots, RAX);
            x.MovReg64Reg64(RSI, RCX);
            x.MovReg32Reg32(R13, RDX);
            x.MovReg32Reg32(R12, R8);
            x.MovReg32Reg32(RDI, R9);
            x.Sub32Imm(RDI, 1);                                           // the header's word
            x.MovReg64Imm64(RBX, (long)state);
            x.MovReg64Imm64(R14, dataBase);
            x.MovMem32Imm32(RBP, SpillOpenUnpack, 1);
            x.MovMem32Imm32(RBP, SpillRetryHeld, 0);
            x.MovMem32Imm32(RBP, SpillIBit, -1);
            x.CmpMem64Imm8(RBP, SpillSlots, 0);
            openExits.Add(x.JnzRel32Placeholder());
            // Exactly the open state DirectLoop's whole-payload branch takes.
            x.Mov32(RAX, RBX, St.PendingDirect);
            x.Or32(RAX, RBX, Off(nameof(VifRuntimeState.PendingMpg)));
            x.Or32(RAX, RBX, St.PendingInterruptStall);
            x.Or32(RAX, RBX, St.StalledStop);
            x.Or32(RAX, RBX, St.StalledForceBreak);
            x.Or32(RAX, RBX, St.StalledInterrupt);
            x.Or32(RAX, RBX, St.WaitingExecCommandValid);
            x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
            x.Or32(RAX, RBX, St.GifWait);
            x.Or32(RAX, RBX, St.UnpackPayloadOffset);
            x.Cmp32Imm(RAX, 0);
            openExits.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RBX, Off(nameof(VifRuntimeState.PendingUnpack)), 0);
            openExits.Add(x.JzRel32Placeholder());
            x.Mov32(RAX, RBX, St.UnpackWordsRemaining);
            x.Cmp32Imm(RAX, 0);
            openExits.Add(x.JzRel32Placeholder());
            x.Cmp32(RAX, RBX, St.PendingCommandWords);
            openExits.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, RBX, Off(nameof(VifRuntimeState.PendingCommand)));
            x.Test32Imm(RAX, unchecked((int)0x80000000u));
            openExits.Add(x.JnzRel32Placeholder());
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 24);
            x.And32Imm(RCX, 0x7F);
            x.Cmp32Imm(RCX, 0x60);
            openExits.Add(x.JlRel32Placeholder());
            EmitSlot(x, R15, RDI, 0, R10);
            x.PatchRel32(x.JmpRel32Placeholder(), unpackDecide);
            foreach (int j in openExits)
                x.PatchRel32(j, exit);

            // ---- RetryHeld(uint command): CheckQueueCore's retry of a held MSCAL / MSCALF /
            // MSCNT / FLUSH / FLUSHA / FLUSHE -- ProcessCommand on it, without ProcessWord's slot writes.
            // Returns 1 when it ran here (taken or latched again), 0 with the unit untouched.
            int retryEntry = x.Position;
            Label(x, "retry held");
            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -FrameBytes);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            x.MovReg64Imm64(RBX, (long)state);
            x.MovReg64Imm64(R14, dataBase);
            x.Xor32RegReg(RDI, RDI);
            x.MovMem32Imm32(RBP, SpillOpenUnpack, 0);
            x.MovMem32Imm32(RBP, SpillRetryHeld, 1);
            x.MovMem32Imm32(RBP, SpillIBit, -1);
            x.MovReg32Reg32(RAX, RCX);
            if (vuSyncBlock >= 0)
            {
                x.Test32Imm(RAX, unchecked((int)0x80000000u));
                int retryDeclined = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RAX);
                x.Shr32Imm(RCX, 24);
                x.And32Imm(RCX, 0x7F);
                var retryOwned = new System.Collections.Generic.List<int>();
                foreach (int cmd in new[] { 0x14, 0x15, 0x17, 0x13, 0x11, 0x10 })
                {
                    x.Cmp32Imm(RCX, cmd);
                    retryOwned.Add(x.JeRel32Placeholder());
                }
                x.PatchRel32(retryDeclined, x.Position);
                x.PatchRel32(x.JmpRel32Placeholder(), exit);
                foreach (int j in retryOwned) x.PatchRel32(j, vuSyncBlock);
            }
            else
                x.PatchRel32(x.JmpRel32Placeholder(), exit);

            byte[] parserCode = x.Code.ToArray();
            System.IntPtr code = JITx86ExecutableMemory.AllocateRaw(parserCode);
            {
                // Each command's handler: where its compare's jump was patched to (the first
                // compare that matches wins, as in the chain), the chain's exit otherwise.
                for (int c = 0; c < 128; c++)
                    dispatchTable[c] = (long)code + dispatchDefault;
                var seen = new bool[128];
                foreach (var (lo, hi, patch) in dispatchCases)
                {
                    long target = (long)code + patch + 4 + System.BitConverter.ToInt32(parserCode, patch);
                    for (int c = lo; c <= hi && c < 128; c++)
                    {
                        if (seen[c]) continue;
                        seen[c] = true;
                        dispatchTable[c] = target;
                    }
                }
            }
            parserLabels.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            JITx86ExecutableMemory.NameRegionLabels(code, $"VIF{id} parser",
                parserLabels.ConvertAll(l => l.Name).ToArray(), parserLabels.ConvertAll(l => l.Offset).ToArray());
            parserLabels = null;
            openUnpack = code + openUnpackEntry;
            retryHeld = code + retryEntry;
            return code;
        }

        // A CL == WL UNPACK of a decoded format under MODE or STMASK (MODE 0/1 when masked), or
        // V3-16 under any MODE: the source widened to 32-bit lanes (V4-32 as it is; V3-16 here,
        // with the generic decoder's W rule; the rest by their direct kernel) into UnpackWiden,
        // then one pass writing VU memory: MODE 1 adds ROW, MODE 2 accumulates into ROW and
        // writes it, MODE 3 writes the value and leaves it in ROW; masked, each lane takes its
        // value (+ ROW under MODE 1), ROW, COL or nothing by the mask row of its write cycle
        // (rows past three reuse row three). XMM0-XMM4 only.
        // Fill (CL < WL) through the widened path: formats whose components are whole words
        // (S-32, V2-32, V3-32), so a fill slot past the payload reads a zero vector; V4-32 reads
        // its payload in place and is left to the generic decoder. ECX = the command.
        // Gif.SetVifPath3Masked(IMM bit 15), EAX the command (EAX on return: 1 when an unmask
        // woke DMA): M3P and the STAT commit; an
        // unmask starts the waiting PATH3 DMA (under the GIF's inline-drain guard), drains one
        // qword when the GIF is idle and no drain is running, and resumes VIF1's DMA.
        // SchedulerNative[5] is clear across those, as across every call out of the walk.
        private static void EmitMskpath3(X64Emitter x)
        {
            int g(string n) => (int)System.Runtime.InteropServices.Marshal.OffsetOf<GifRuntimeState>(n);
            int m3p = g(nameof(GifRuntimeState.Path3MaskedByVif));
            int inline = g(nameof(GifRuntimeState.InlineDrainInProgress));
            int active = g(nameof(GifRuntimeState.ActivePath));
            long sched = (long)Vif.SchedulerNative;
            var done = new System.Collections.Generic.List<int>();
            x.MovReg64Imm64(R10, (long)GIFx86.CurrentState);
            x.Mov64(R10, R10, 0);
            x.Test64RegReg(R10, R10); done.Add(x.JzRel32Placeholder());
            x.Xor32RegReg(R9, R9);
            x.Test32Imm(RAX, 0x8000);
            int unmasking = x.JzRel32Placeholder();
            x.MovReg32Imm32(R9, 1);
            x.PatchRel32(unmasking, x.Position);
            x.Mov32(R8, R10, m3p);                                   // was masked
            x.MovMem32(R10, m3p, R9);
            x.Xor32RegReg(RAX, RAX);
            x.Test32RegReg(R9, R9);
            int noUnmask = x.JnzRel32Placeholder();
            x.Test32RegReg(R8, R8);
            int noUnmask2 = x.JzRel32Placeholder();
            x.MovReg32Imm32(RAX, 1);
            x.PatchRel32(noUnmask, x.Position);
            x.PatchRel32(noUnmask2, x.Position);
            x.Push(RAX);                                             // [rsp+40]: an unmask
            x.Push(RAX);                                             // [rsp+32]: the drain guard
            x.SubRspImm32(32);
            x.MovReg64Imm64(RAX, (long)(GIFx86.Path3Cells + 6));     // CommitStat
            x.Mov64(RAX, RAX, 0);
            x.CallReg(RAX);
            x.CmpMem32Imm8(X64Reg.RSP, 40, 0);
            int noWake = x.JzRel32Placeholder();
            x.MovReg64Imm64(R11, sched);
            x.Mov32(RAX, R11, 20);
            x.MovMem32(X64Reg.RSP, 44, RAX);                         // SchedulerNative[5]
            x.MovMem32Imm32(R11, 20, 0);
            x.MovReg64Imm64(R10, (long)GIFx86.CurrentState);
            x.Mov64(R10, R10, 0);
            x.Mov32(RAX, R10, inline);
            x.MovMem32(X64Reg.RSP, 32, RAX);
            x.MovMem32Imm32(R10, inline, 1);
            x.MovReg32Imm32(RCX, 2);
            x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);
            x.CallReg(RAX);
            x.MovReg64Imm64(R10, (long)GIFx86.CurrentState);
            x.Mov64(R10, R10, 0);
            x.Mov32(RAX, X64Reg.RSP, 32);
            x.MovMem32(R10, inline, RAX);
            x.Test32RegReg(RAX, RAX);
            int noDrain = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R10, active, 0);
            int noDrain2 = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RCX, 1);
            x.MovReg64Imm64(RAX, (long)(GIFx86.Path3Cells + 5));     // DrainInline(1)
            x.Mov64(RAX, RAX, 0);
            x.CallReg(RAX);
            x.PatchRel32(noDrain, x.Position);
            x.PatchRel32(noDrain2, x.Position);
            x.MovReg32Imm32(RCX, 1);
            x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);
            x.CallReg(RAX);
            x.Mov32(RAX, X64Reg.RSP, 44);
            x.MovReg64Imm64(R11, sched);
            x.MovMem32(R11, 20, RAX);
            x.PatchRel32(noWake, x.Position);
            x.Mov32(RAX, X64Reg.RSP, 40);                             // EAX: an unmask woke DMA
            x.AddRspImm32(48);
            int out1 = x.JmpRel32Placeholder();
            foreach (int j in done) x.PatchRel32(j, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(out1, x.Position);
        }

        // ProcessCommand's command set: the decoded commands and the UNPACK formats.
        private static bool IsValidVifCode(int c) =>
            c <= 0x07 || c == 0x10 || c == 0x11 || c == 0x13 || c == 0x14 || c == 0x15 || c == 0x17 ||
            c == 0x20 || c == 0x30 || c == 0x31 || c == 0x4A || c == 0x50 || c == 0x51 ||
            (c >= 0x60 && c != 0x67 && c != 0x77 && c != 0x7B);

        // ProcessCommand's tail for a command with the I bit this parser took (EDX 1: at the
        // transfer's end, or leaving): PendingInterruptStall, unless the command latched as
        // waiting (it returns first); a command with no payload latches it now, and the VPS
        // rule for an idle unit follows; a payload command latches when the next word comes
        // (the loop top: ProcessWord's latch for it), or keeps it pending at the end.
        // EAX = a stall now holds. RBP the frame, RBX the unit; volatile registers.
        private static void EmitIBitTail(X64Emitter x, int id)
        {
            var ret0 = new System.Collections.Generic.List<int>();
            x.SubRspImm32(40);
            x.MovMem32Imm32(RBP, SpillIBit, -1);
            x.CmpMem32Imm8(RBX, St.WaitingExecCommandValid, 0); ret0.Add(x.JnzRel32Placeholder());
            x.MovMem32Imm32(RBX, St.PendingInterruptStall, 1);
            x.CmpMem32Imm8(RBP, SpillIBitPayload, 0);
            int noPayload = x.JzRel32Placeholder();
            x.Test32RegReg(RDX, RDX); ret0.Add(x.JnzRel32Placeholder());   // at the end: pending
            EmitLatchInterrupt(x, id);
            int stalledOut = x.JmpRel32Placeholder();
            x.PatchRel32(noPayload, x.Position);
            x.CmpMem32Imm8(RBX, St.PendingCommandWords, 0); ret0.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RBX, St.PendingDirect, 0); ret0.Add(x.JnzRel32Placeholder());
            EmitLatchInterrupt(x, id);
            // Idle: WAIT while stalled with retained input, else IDLE.
            x.Xor32RegReg(RCX, RCX);
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Cmp32(RAX, RBX, Off(nameof(VifRuntimeState.DeferredInputCount)));
            int noRetained = x.JgeRel32Placeholder();
            x.Mov32(RAX, RBX, St.StalledStop);
            x.Or32(RAX, RBX, St.StalledForceBreak);
            x.Or32(RAX, RBX, St.StalledInterrupt);
            x.Test32RegReg(RAX, RAX);
            int notStalled = x.JzRel32Placeholder();
            x.MovReg32Imm32(RCX, 1);
            x.PatchRel32(noRetained, x.Position);
            x.PatchRel32(notStalled, x.Position);
            x.MovMem32(RBX, St.Vps, RCX);
            x.PatchRel32(stalledOut, x.Position);
            x.Mov32(RAX, RBX, St.StalledStop);
            x.Or32(RAX, RBX, St.StalledForceBreak);
            x.Or32(RAX, RBX, St.StalledInterrupt);
            int done = x.JmpRel32Placeholder();
            foreach (int j in ret0) x.PatchRel32(j, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(done, x.Position);
            x.AddRspImm32(40);
            x.Ret();
        }

        // LatchPendingInterrupt: INT and its latch; MARK's I bit raises the VIF interrupt
        // without stalling, any other command's stalls the unit (VIS, the DMA held, VPS WAIT).
        private static void EmitLatchInterrupt(X64Emitter x, int id)
        {
            x.MovMem32Imm32(RBX, St.PendingInterruptStall, 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.InterruptDetected)), 1);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.InterruptLatchedThisInput)), 1);
            x.Mov32(RAX, RBX, St.Code);
            x.Shr32Imm(RAX, 24);
            x.And32Imm(RAX, 0x7F);
            x.Cmp32Imm(RAX, 7);
            int mark = x.JeRel32Placeholder();
            x.MovMem32Imm32(RBX, St.StalledInterrupt, 1);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DmaCompletionPendingFlag)), 1);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DmaSourceChainPause)), 1);
            x.MovMem32Imm32(RBX, St.Vps, 1);
            x.PatchRel32(mark, x.Position);
            x.MovReg32Imm32(RCX, 1 << (id == 0 ? 4 : 5));
            x.MovReg64Imm64(RAX, IntcNative.RaiseEntry);
            x.CallReg(RAX);
        }

        private static void EmitWidenedFillFormatCheck(X64Emitter x, System.Collections.Generic.List<int> toGeneric,
            System.Collections.Generic.List<int> toWidened)
        {
            x.MovReg32Reg32(R9, RCX);
            x.And32Imm(R9, 3);
            toGeneric.Add(x.JnzRel32Placeholder());
            x.MovReg32Reg32(R9, RCX);
            x.And32Imm(R9, 0x0C);
            x.Cmp32Imm(R9, 0x0C);
            toGeneric.Add(x.JeRel32Placeholder());
            toWidened.Add(x.JmpRel32Placeholder());
        }

        private static void EmitWidenedUnpack(X64Emitter x, VifRuntimeState* state,
            System.Collections.Generic.List<int> written, int dataWordMask)
        {
            int widenOff = Off(nameof(VifRuntimeState.UnpackWiden));
            int rowsOff = Off(nameof(VifRuntimeState.NativeMaskRows));
            int keyOff = Off(nameof(VifRuntimeState.NativeMaskKey));
            int alignedOff = Off(nameof(VifRuntimeState.UnpackStartAligned));

            // RCX = the payload.
            x.MovReg32Reg32(RCX, RDI);
            x.Shl64Imm(RCX, 2);
            x.Add64RegReg(RCX, RSI);
            x.Add64Imm(RCX, 4);
            x.Mov32(RAX, RBP, SpillCommand);
            x.Shr32Imm(RAX, 24);
            x.And32Imm(RAX, 0x6F);                                       // the format, mask bit off
            x.Cmp32Imm(RAX, 0x6C);
            int sourceReady = x.JeRel32Placeholder();
            x.MovReg64Reg64(RDX, RBX);
            x.Add64Imm(RDX, widenOff);
            x.Cmp32Imm(RAX, 0x69);
            int v316 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x68);
            int v332 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x6A);
            int v38 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x6F);
            int v45 = x.JeRel32Placeholder();
            x.Mov32(R8, RBP, SpillSourceVectors);
            x.Mov64(RAX, RBP, SpillKernel);
            x.CallReg(RAX);
            int widenedDone = x.JmpRel32Placeholder();

            // V3-32: X Y Z the vector's three payload words, W the next word (3n + 3) -- zero
            // when n's parity differs from the start alignment's (aligned clamped to 1..4,
            // else 4) or that word is past the payload: the generic decoder's ShouldZeroV3W
            // and PeekBits, and the unmasked fast path's rule (Unit/Commands/Unpack.cs).
            x.PatchRel32(v332, x.Position);
            x.Mov32(R9, RBP, SpillSourceVectors);
            x.Mov32(R11, RBX, alignedOff);
            x.MovReg32Reg32(RAX, R11);
            x.Add32Imm(RAX, -1);
            x.Cmp32Imm(RAX, 3);
            int alignedOut = x.JaRel32Placeholder();
            x.And32Imm(R11, 1);
            int parityDone = x.JmpRel32Placeholder();
            x.PatchRel32(alignedOut, x.Position);
            x.Xor32RegReg(R11, R11);
            x.PatchRel32(parityDone, x.Position);
            x.Cmp32Imm(R9, 0);
            int v332None = x.JeRel32Placeholder();                       // CL = 0 fill: nothing read
            // XMM2 / XMM3: the lanes kept of this vector and of the next, W on the one whose
            // parity has it. Only the last vector has no word after it (3n + 3 words in all).
            x.Pcmpeqd(2, 2);
            x.Pcmpeqd(3, 3);
            x.Test32RegReg(R11, R11);
            int wOnOdd = x.JnzRel32Placeholder();
            x.Psrldq(3, 4);
            int lanesReady = x.JmpRel32Placeholder();
            x.PatchRel32(wOnOdd, x.Position);
            x.Psrldq(2, 4);
            x.PatchRel32(lanesReady, x.Position);
            x.Sub32Imm(R9, 1);
            int v332Last = x.JzRel32Placeholder();
            int v332Top = x.Position;
            x.MovdquLoad(0, RCX, 0);
            x.PandXmm(0, 2);
            x.MovdquStore(RDX, 0, 0);
            x.Add64Imm(RCX, 12);
            x.Add64Imm(RDX, 16);
            x.Sub32Imm(R9, 1);
            int v332Last2 = x.JzRel32Placeholder();
            x.MovdquLoad(0, RCX, 0);
            x.PandXmm(0, 3);
            x.MovdquStore(RDX, 0, 0);
            x.Add64Imm(RCX, 12);
            x.Add64Imm(RDX, 16);
            x.Sub32Imm(R9, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), v332Top);
            x.PatchRel32(v332Last, x.Position);
            x.PatchRel32(v332Last2, x.Position);
            x.MovqLoad(0, RCX, 0);
            x.Mov32(RAX, RCX, 8);
            x.Pinsrd(0, RAX, 2);
            x.MovdquStore(RDX, 0, 0);
            int v332Done = x.JmpRel32Placeholder();

            // V3-8: X Y Z the vector's three payload bytes, extended; W zero except on the first
            // vector under an odd start alignment (aligned clamped to 1..4, else 4), where it is
            // the payload's fourth byte (always inside the word-rounded payload): the generic
            // decoder's ShouldZeroV3W (consumed + 1 == aligned & 1) and PeekBits. The last
            // vector's three bytes are read without the byte past them.
            x.PatchRel32(v38, x.Position);
            x.Mov32(R9, RBP, SpillSourceVectors);
            x.Mov32(R10, RBP, SpillWords);
            x.Shl32Imm(R10, 2);                                          // payload bytes
            x.Xor32RegReg(R8, R8);
            x.Mov32(RAX, RBP, SpillCommand);
            x.Test32Imm(RAX, 0x4000);
            int v38Zx = x.JnzRel32Placeholder();
            var v38Done = new System.Collections.Generic.List<int>();
            for (int zx = 0; zx < 2; zx++)
            {
                if (zx == 1) x.PatchRel32(v38Zx, x.Position);
                int top = x.Position;
                x.Imul32RegRegImm32(RAX, R8, 3);
                x.Add32Imm(RAX, 4);
                x.Cmp32RegReg(RAX, R10);
                int shortLoad = x.JaRel32Placeholder();
                x.MovdXmmFromMem32(0, RCX, 0);
                int loaded = x.JmpRel32Placeholder();
                x.PatchRel32(shortLoad, x.Position);
                x.Movzx32FromMem16(RAX, RCX, 0);
                x.Movzx32FromMem8(R11, RCX, 2);
                x.Shl32Imm(R11, 16);
                x.Or32RegReg(RAX, R11);
                x.MovdXmmFromReg32(0, RAX);
                x.PatchRel32(loaded, x.Position);
                if (zx == 1) x.Pmovzxbd(0, 0); else x.Pmovsxbd(0, 0);
                x.Xor32RegReg(RAX, RAX);
                x.Pinsrd(0, RAX, 3);
                x.MovdquStore(RDX, 0, 0);
                x.Add64Imm(RCX, 3);
                x.Add64Imm(RDX, 16);
                x.Add32Imm(R8, 1);
                x.Cmp32RegReg(R8, R9);
                x.PatchRel32(x.JbRel32Placeholder(), top);
                v38Done.Add(x.JmpRel32Placeholder());
            }
            foreach (int j in v38Done) x.PatchRel32(j, x.Position);
            // The first vector's W.
            x.Mov32(RAX, RBX, alignedOff);
            x.Add32Imm(RAX, -1);
            x.Cmp32Imm(RAX, 3);
            int v38Even = x.JaRel32Placeholder();                        // out of range: 4
            x.Test32Imm(RAX, 1);
            int v38KeepNone = x.JnzRel32Placeholder();                   // aligned even
            x.MovReg32Reg32(RCX, RDI);
            x.Shl64Imm(RCX, 2);
            x.Add64RegReg(RCX, RSI);
            x.Movsx64FromMem8(RAX, RCX, 7);                              // payload byte 3
            x.Mov32(RDX, RBP, SpillCommand);
            x.Test32Imm(RDX, 0x4000);
            int v38WSigned = x.JzRel32Placeholder();
            x.Movzx32FromMem8(RAX, RCX, 7);
            x.PatchRel32(v38WSigned, x.Position);
            x.MovMem32(RBX, widenOff + 12, RAX);
            x.PatchRel32(v38Even, x.Position);
            x.PatchRel32(v38KeepNone, x.Position);
            int v38Out = x.JmpRel32Placeholder();

            // V4-5: one halfword a vector, X Y Z the 5-bit fields << 3, W bit 15 >> 8.
            x.PatchRel32(v45, x.Position);
            x.Mov32(R9, RBP, SpillSourceVectors);
            x.Xor32RegReg(R8, R8);
            int v45Top = x.Position;
            x.Movzx32FromMem16(RAX, RCX, 0);
            x.MovReg32Reg32(R10, RAX); x.And32Imm(R10, 0x001F); x.Shl32Imm(R10, 3); x.MovMem32(RDX, 0, R10);
            x.MovReg32Reg32(R10, RAX); x.And32Imm(R10, 0x03E0); x.Shr32Imm(R10, 2); x.MovMem32(RDX, 4, R10);
            x.MovReg32Reg32(R10, RAX); x.And32Imm(R10, 0x7C00); x.Shr32Imm(R10, 7); x.MovMem32(RDX, 8, R10);
            x.And32Imm(RAX, 0x8000); x.Shr32Imm(RAX, 8); x.MovMem32(RDX, 12, RAX);
            x.Add64Imm(RCX, 2);
            x.Add64Imm(RDX, 16);
            x.Add32Imm(R8, 1);
            x.Cmp32RegReg(R8, R9);
            x.PatchRel32(x.JbRel32Placeholder(), v45Top);
            int v45Out = x.JmpRel32Placeholder();

            // V3-16: X Y Z from the payload, W the next component on the vectors the rule keeps
            // (odd n = i + 1; even n unless ((n >> 2) + 5 - aligned) & 3 == 0), zero past the payload.
            x.PatchRel32(v316, x.Position);
            x.Mov32(R9, RBP, SpillSourceVectors);
            x.Mov32(R10, RBP, SpillWords);
            x.Shl32Imm(R10, 2);
            x.Mov32(R11, RBX, alignedOff);
            x.Xor32RegReg(R8, R8);
            x.Mov32(RAX, RBP, SpillCommand);
            x.Test32Imm(RAX, 0x4000);
            int zxLoop = x.JnzRel32Placeholder();
            var v3Done = new System.Collections.Generic.List<int>();
            for (int zx = 0; zx < 2; zx++)
            {
                if (zx == 1) x.PatchRel32(zxLoop, x.Position);
                int top = x.Position;
                x.Imul32RegRegImm32(RAX, R8, 6);
                x.Add32Imm(RAX, 8);
                x.Cmp32RegReg(RAX, R10);
                int shortLoad = x.JaRel32Placeholder();
                x.MovqLoad(0, RCX, 0);
                int loaded = x.JmpRel32Placeholder();
                x.PatchRel32(shortLoad, x.Position);
                x.Mov32(RAX, RCX, 0);
                x.Movzx32FromMem16(R9, RCX, 4);
                x.Shl64Imm(R9, 32);
                x.Or64RegReg(RAX, R9);
                x.MovqXmmFromReg64(0, RAX);
                x.Mov32(R9, RBP, SpillSourceVectors);
                x.PatchRel32(loaded, x.Position);
                if (zx == 1) x.Pmovzxwd(0, 0); else x.Pmovsxwd(0, 0);
                x.MovReg32Reg32(RAX, R8);
                x.Add32Imm(RAX, 1);
                x.Test32Imm(RAX, 1);
                int keepOdd = x.JnzRel32Placeholder();
                x.Shr32Imm(RAX, 2);
                x.Add32Imm(RAX, 5);
                x.Sub32RegReg(RAX, R11);
                x.Test32Imm(RAX, 3);
                int keep = x.JnzRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);
                x.Pinsrd(0, RAX, 3);
                x.PatchRel32(keepOdd, x.Position);
                x.PatchRel32(keep, x.Position);
                x.MovdquStore(RDX, 0, 0);
                x.Add64Imm(RCX, 6);
                x.Add64Imm(RDX, 16);
                x.Add32Imm(R8, 1);
                x.Cmp32RegReg(R8, R9);
                x.PatchRel32(x.JbRel32Placeholder(), top);
                if (zx == 0) v3Done.Add(x.JmpRel32Placeholder());
            }
            foreach (int j in v3Done) x.PatchRel32(j, x.Position);
            x.PatchRel32(v332Done, x.Position);
            x.PatchRel32(v332None, x.Position);
            x.PatchRel32(v38Out, x.Position);
            x.PatchRel32(v45Out, x.Position);
            x.PatchRel32(widenedDone, x.Position);
            x.MovReg64Reg64(RCX, RBX);
            x.Add64Imm(RCX, widenOff);
            x.PatchRel32(sourceReady, x.Position);

            // SpillSkip = CL - WL in skip mode, else 0.
            x.Mov32(RAX, RBP, SpillCl);
            x.Sub32(RAX, RBP, SpillWl);
            int skipSet = x.JgRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(skipSet, x.Position);
            x.MovMem32(RBP, SpillSkip, RAX);

            // Fill (CL < WL): the widened source vectors in output order, in place from the
            // last output down (each reads a source index at or below its own). Output n of
            // group g = n / WL, phase p = n % WL takes source g * CL + min(p, CL): a fill slot
            // the NEXT unread vector, which past the payload is the zero vector (whole-word
            // formats only reach here). The 1:1 stores below then write them contiguously.
            x.Mov32(RAX, RBP, SpillCl);
            x.Cmp32(RAX, RBP, SpillWl);
            int noFill = x.JaeRel32Placeholder();
            x.Mov32(R9, RBP, SpillSourceVectors);
            x.Cmp32(R9, RBP, SpillVectors);
            int noZeroVector = x.JaeRel32Placeholder();
            x.MovReg32Reg32(RAX, R9);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RAX, RBX);
            x.PxorXmm(0, 0);
            x.MovdquStore(RAX, widenOff, 0);
            x.PatchRel32(noZeroVector, x.Position);
            // CL = 0: no source vector is read, so every output takes source 0 -- the zero
            // vector just placed there (XMM0). The rest of the outputs get it directly.
            x.Cmp32Imm(R9, 0);
            int someSource = x.JnzRel32Placeholder();
            x.Mov32(R8, RBP, SpillVectors);
            x.MovReg64Reg64(RAX, RBX);
            int zeroTop = x.Position;
            x.Add32Imm(R8, -1);
            x.Cmp32Imm(R8, 0);
            int zeroFilled = x.JeRel32Placeholder();
            x.Add64Imm(RAX, 16);
            x.MovdquStore(RAX, widenOff, 0);
            x.PatchRel32(x.JmpRel32Placeholder(), zeroTop);
            x.PatchRel32(someSource, x.Position);
            // R8D output, R9D its group, R10D its phase, R11D CL.
            x.Mov32(R8, RBP, SpillVectors);
            x.Add32Imm(R8, -1);
            x.MovReg32Reg32(RAX, R8);
            x.Xor32RegReg(RDX, RDX);
            x.Mov32(RCX, RBP, SpillWl);
            x.Code.Add(0xF7); x.Code.Add(0xF1);                          // div ecx: EAX group, EDX phase
            x.MovReg32Reg32(R9, RAX);
            x.MovReg32Reg32(R10, RDX);
            x.Mov32(R11, RBP, SpillCl);
            int fillTop = x.Position;
            x.MovReg32Reg32(RAX, R10);
            x.Cmp32RegReg(RAX, R11);
            x.Cmovg32RegReg(RAX, R11);                                   // min(phase, CL)
            x.MovReg32Reg32(RDX, R9);
            x.Imul32RegReg(RDX, R11);
            x.Add32RegReg(RAX, RDX);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RAX, RBX);
            x.MovdquLoad(0, RAX, widenOff);
            x.MovReg32Reg32(RAX, R8);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RAX, RBX);
            x.MovdquStore(RAX, widenOff, 0);
            x.Cmp32Imm(R8, 0);
            int fillDone = x.JeRel32Placeholder();
            x.Add32Imm(R8, -1);
            x.Add32Imm(R10, -1);
            x.Cmp32Imm(R10, 0);
            x.PatchRel32(x.JgeRel32Placeholder(), fillTop);
            x.Mov32(R10, RBP, SpillWl);
            x.Add32Imm(R10, -1);
            x.Add32Imm(R9, -1);
            x.PatchRel32(x.JmpRel32Placeholder(), fillTop);
            x.PatchRel32(fillDone, x.Position);
            x.PatchRel32(zeroFilled, x.Position);
            x.MovReg64Reg64(RCX, RBX);
            x.Add64Imm(RCX, widenOff);
            x.PatchRel32(noFill, x.Position);

            // RCX = the widened vectors. R8D vector, R9D vectors, R10D destination word base.
            // Skip mode (CL > WL): the destination vector steps by one a vector and by CL - WL
            // more after every WL. R11D is the write cycle, and each wrap moves the word base
            // R10D on by (CL - WL) * 4: the destination stays R8D * 4 + R10D, all in registers.
            bool skip = false;
            void SkipWrap()
            {
                x.Mov32(RAX, RBP, SpillSkip);
                x.Shl32Imm(RAX, 2);
                x.Add32RegReg(R10, RAX);
            }
            void Destination()
            {
                x.MovReg32Reg32(RDX, R8);
                x.Shl32Imm(RDX, 2);
                x.Add32RegReg(RDX, R10);
                x.And32Imm(RDX, dataWordMask);
                x.Shl64Imm(RDX, 2);
                x.Add64RegReg(RDX, R14);
            }
            void StartSkip()
            {
                if (!skip)
                    return;
                x.Xor32RegReg(R11, R11);
            }
            // masked: the loop body keeps the write cycle itself (and wraps the base there).
            void Next(int top, bool masked = false)
            {
                if (skip && !masked)
                {
                    x.Add32Imm(R11, 1);
                    x.Cmp32(R11, RBP, SpillWl);
                    int inCycle = x.JbRel32Placeholder();
                    x.Xor32RegReg(R11, R11);
                    SkipWrap();
                    x.PatchRel32(inCycle, x.Position);
                }
                x.Add64Imm(RCX, 16);
                x.Add32Imm(R8, 1);
                x.Cmp32RegReg(R8, R9);
                x.PatchRel32(x.JbRel32Placeholder(), top);
            }

            x.CmpMem32Imm8(RBP, SpillSkip, 0);
            int skipStores = x.JnzRel32Placeholder();
            for (int pass = 0; pass < 2; pass++)
            {
                skip = pass == 1;
                if (skip)
                    x.PatchRel32(skipStores, x.Position);
                x.Mov32(RAX, RBP, SpillCommand);
                x.Test32Imm(RAX, 0x10000000);                               // CMD bit 4: masked
                int masked = x.JnzRel32Placeholder();

                x.MovdquLoad(1, RBX, St.Row);
                x.Xor32RegReg(R8, R8);
                x.Mov32(R9, RBP, SpillVectors);
                x.Mov32(R10, RBP, SpillWordIndex);
                StartSkip();
                x.Mov32(RAX, RBP, SpillMode);
                var modeLoops = new int[4];
                x.Cmp32Imm(RAX, 1); int m1 = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 2); int m2 = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 3); int m3 = x.JeRel32Placeholder();
                for (int mode = 0; mode < 4; mode++)
                {
                    if (mode == 1) x.PatchRel32(m1, x.Position);
                    if (mode == 2) x.PatchRel32(m2, x.Position);
                    if (mode == 3) x.PatchRel32(m3, x.Position);
                    if (mode < 2)
                    {
                        // R8D vectors left, R10D the destination byte, R9D WL and R11D what is
                        // left of the write cycle, EAX the bytes a cycle's end skips.
                        x.MovReg32Reg32(R8, R9);
                        x.Shl32Imm(R10, 2);
                        if (skip)
                        {
                            x.Mov32(R9, RBP, SpillWl);
                            x.MovReg32Reg32(R11, R9);
                            x.Mov32(RAX, RBP, SpillSkip);
                            x.Shl32Imm(RAX, 4);
                        }
                        int plainTop = x.Position;
                        x.MovdquLoad(0, RCX, 0);
                        x.Add64Imm(RCX, 16);
                        if (mode == 1) x.Paddd(0, 1);
                        x.MovdquStoreBaseIndex(R14, R10, 0);
                        x.Add32Imm(R10, 16);
                        if (skip)
                        {
                            x.Sub32Imm(R11, 1);
                            int inCycle = x.JnzRel32Placeholder();
                            x.MovReg32Reg32(R11, R9);
                            x.Add32RegReg(R10, RAX);
                            x.PatchRel32(inCycle, x.Position);
                        }
                        x.And32Imm(R10, dataWordMask * 4 + 3);
                        x.Sub32Imm(R8, 1);
                        x.PatchRel32(x.JnzRel32Placeholder(), plainTop);
                        written.Add(x.JmpRel32Placeholder());
                        continue;
                    }
                    int top = x.Position;
                    Destination();
                    x.MovdquLoad(0, RCX, 0);
                    if (mode == 2) { x.Paddd(1, 0); x.MovdquStore(RDX, 0, 1); }
                    else { x.MovdquStore(RDX, 0, 0); x.MovdquReg(1, 0); }
                    Next(top);
                    x.MovdquStore(RBX, St.Row, 1);
                    written.Add(x.JmpRel32Placeholder());
                }

                // Masked: the four mask rows' lane tables, then the blend. The tables are a
                // function of MASK, ROW and COL alone: kept while those match the copy they
                // were built from (NativeMaskKey), rebuilt otherwise.
                x.PatchRel32(masked, x.Position);
                var rebuild = new System.Collections.Generic.List<int>();
                for (int k = 0; k < 4; k++)
                {
                    x.Mov32(RAX, RBX, St.Row + k * 4);
                    x.Cmp32(RAX, RBX, keyOff + k * 4);
                    rebuild.Add(x.JnzRel32Placeholder());
                    x.Mov32(RAX, RBX, St.Col + k * 4);
                    x.Cmp32(RAX, RBX, keyOff + 16 + k * 4);
                    rebuild.Add(x.JnzRel32Placeholder());
                }
                x.Mov32(RAX, RBX, St.Mask);
                x.Cmp32(RAX, RBX, keyOff + 32);
                rebuild.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(RBX, keyOff + 36, 0);
                rebuild.Add(x.JeRel32Placeholder());
                int tablesBuilt = x.JmpRel32Placeholder();
                foreach (int r in rebuild) x.PatchRel32(r, x.Position);
                for (int row = 0; row < 4; row++)
                {
                    for (int lane = 0; lane < 4; lane++)
                    {
                        int t = rowsOff + row * 48 + lane * 4;
                        x.Mov32(RAX, RBX, St.Mask);
                        int shift = row * 8 + lane * 2;
                        if (shift != 0) x.Shr32Imm(RAX, (byte)shift);
                        x.And32Imm(RAX, 3);
                        x.Xor32RegReg(RDX, RDX);
                        x.Cmp32Imm(RAX, 0);
                        x.SetccReg8(0x94, RDX);                              // value lane
                        x.Neg32(RDX);
                        x.MovMem32(RBX, t, RDX);
                        x.Xor32RegReg(RDX, RDX);
                        x.Mov32(R8, RBX, St.Row + lane * 4);
                        x.Cmp32Imm(RAX, 1);
                        x.Cmove32RegReg(RDX, R8);                            // ROW
                        x.Mov32(R8, RBX, St.Col + row * 4);
                        x.Cmp32Imm(RAX, 2);
                        x.Cmove32RegReg(RDX, R8);                            // COL
                        x.MovMem32(RBX, t + 16, RDX);
                        x.Xor32RegReg(RDX, RDX);
                        x.Cmp32Imm(RAX, 3);
                        x.SetccReg8(0x95, RDX);                              // written
                        x.Neg32(RDX);
                        x.MovMem32(RBX, t + 32, RDX);
                    }
                }
                x.MovdquLoad(0, RBX, St.Row);
                x.MovdquStore(RBX, keyOff, 0);
                x.MovdquLoad(0, RBX, St.Col);
                x.MovdquStore(RBX, keyOff + 16, 0);
                x.Mov32(RAX, RBX, St.Mask);
                x.MovMem32(RBX, keyOff + 32, RAX);
                x.MovMem32Imm32(RBX, keyOff + 36, 1);
                x.PatchRel32(tablesBuilt, x.Position);
                // XMM1 = what MODE adds to a value lane: ROW under MODE 1, else nothing.
                x.PxorXmm(1, 1);
                x.CmpMem32Imm8(RBP, SpillMode, 1);
                int noAdd = x.JnzRel32Placeholder();
                x.MovdquLoad(1, RBX, St.Row);
                x.PatchRel32(noAdd, x.Position);
                x.Xor32RegReg(R8, R8);
                x.Mov32(R9, RBP, SpillVectors);
                x.Mov32(R10, RBP, SpillWordIndex);
                x.Xor32RegReg(R11, R11);                                     // write cycle
                StartSkip();
                int maskTop = x.Position;
                Destination();
                x.MovReg32Reg32(RAX, R11);
                x.Cmp32Imm(RAX, 3);
                int rowInRange = x.JbeRel32Placeholder();
                x.MovReg32Imm32(RAX, 3);
                x.PatchRel32(rowInRange, x.Position);
                x.Imul32RegRegImm32(RAX, RAX, 48);
                x.Add64RegReg(RAX, RBX);
                x.MovdquLoad(0, RCX, 0);
                x.Paddd(0, 1);
                x.MovdquLoad(2, RAX, rowsOff);
                x.PandXmm(0, 2);
                x.MovdquLoad(2, RAX, rowsOff + 16);
                x.PorXmm(0, 2);
                x.MovdquLoad(2, RAX, rowsOff + 32);
                x.PandXmm(0, 2);
                x.MovdquLoad(3, RDX, 0);
                x.PandnXmm(2, 3);
                x.PorXmm(0, 2);
                x.MovdquStore(RDX, 0, 0);
                x.Add32Imm(R11, 1);
                x.Cmp32(R11, RBP, SpillWl);
                int cycleOn = x.JbRel32Placeholder();
                x.Xor32RegReg(R11, R11);
                if (skip) SkipWrap();
                x.PatchRel32(cycleOn, x.Position);
                Next(maskTop, true);
                written.Add(x.JmpRel32Placeholder());
            }
        }

        // The managed generic UNPACK decoder (DecodeAndWriteUnpack's last loop), as native
        // code: per output vector, the write cycle picks the mask row; fill writes (CL < WL,
        // past CL in the cycle) read the next unread source vector without advancing; a
        // component past the payload reads as zero; each lane takes its value, ROW, COL or
        // nothing by STMASK, then MODE (V4-5 suppresses it); skip mode steps the
        // destination by CL - WL after every WL. One loop per format and sign.
        //
        // In the loop: R12D output vector, R13D write cycle, R15D destination vectors
        // advanced, R9D source bytes consumed, R11D source vectors consumed, R10 the
        // payload, R8D the payload bytes (then the row's lane codes). R12/R13/R15 are
        // borrowed and restored.
        private static void EmitGenericUnpack(X64Emitter x, System.Collections.Generic.List<int> written,
            int dataWordMask, int dataQwordMask)
        {
            // Per-command values.
            x.MovReg32Reg32(RAX, RDI);
            x.Add32Imm(RAX, 1);
            x.Shl64Imm(RAX, 2);
            x.Add64RegReg(RAX, RSI);
            x.MovMem64(RBP, SpillPayloadPtr, RAX);
            x.Mov32(RAX, RBP, SpillWords);
            x.Shl32Imm(RAX, 2);
            x.MovMem32(RBP, SpillPayloadBytes, RAX);
            x.Mov32(RAX, RBP, SpillCl);
            x.Mov32(RDX, RBP, SpillWl);
            x.MovMem32Imm32(RBP, SpillSkip, 0);
            x.MovMem32Imm32(RBP, SpillIsFill, 0);
            x.Cmp32RegReg(RAX, RDX);
            int notSkip = x.JbeRel32Placeholder();
            x.Sub32RegReg(RAX, RDX);
            x.MovMem32(RBP, SpillSkip, RAX);
            x.PatchRel32(notSkip, x.Position);
            x.Mov32(RAX, RBP, SpillCl);
            x.Cmp32RegReg(RAX, RDX);
            int notFill = x.JaeRel32Placeholder();
            x.MovMem32Imm32(RBP, SpillIsFill, 1);
            x.PatchRel32(notFill, x.Position);

            // STMASK decoded once: per mask row, lane l's code in byte l (0 when unmasked).
            x.Mov32(RAX, RBP, SpillCommand);
            x.Test32Imm(RAX, 0x10000000);                                // CMD bit 4
            int unmasked = x.JeRel32Placeholder();
            for (int row = 0; row < 4; row++)
            {
                x.Xor32RegReg(RAX, RAX);
                for (int lane = 0; lane < 4; lane++)
                {
                    x.Mov32(RCX, RBX, St.Mask);
                    int shift = row * 8 + lane * 2;
                    if (shift != 0) x.Shr32Imm(RCX, (byte)shift);
                    x.And32Imm(RCX, 3);
                    if (lane != 0) x.Shl32Imm(RCX, (byte)(lane * 8));
                    x.Or32RegReg(RAX, RCX);
                }
                x.MovMem32(RBP, SpillCodes + row * 4, RAX);
            }
            int codesDone = x.JmpRel32Placeholder();
            x.PatchRel32(unmasked, x.Position);
            for (int row = 0; row < 4; row++)
                x.MovMem32Imm32(RBP, SpillCodes + row * 4, 0);
            x.PatchRel32(codesDone, x.Position);
            // Plain: no lane of any row masked (code 0 everywhere) and MODE 0 -- every lane
            // is written as its value, decided here once rather than per lane per vector.
            x.Mov32(RAX, RBP, SpillCodes);
            x.Or32(RAX, RBP, SpillCodes + 4);
            x.Or32(RAX, RBP, SpillCodes + 8);
            x.Or32(RAX, RBP, SpillCodes + 12);
            x.Or32(RAX, RBP, SpillMode);
            x.MovReg32Imm32(RCX, 0);
            x.MovReg32Imm32(RDX, 1);
            x.Cmp32Imm(RAX, 0);
            x.Cmove32RegReg(RCX, RDX);
            x.MovMem32(RBP, SpillPlain, RCX);

            x.MovMem32(RBP, SpillSaveR12, R12);
            x.MovMem32(RBP, SpillSaveR13, R13);
            x.MovMem32(RBP, SpillSaveR15, R15);
            x.Xor32RegReg(R12, R12);
            x.Xor32RegReg(R13, R13);
            x.Xor32RegReg(R15, R15);
            x.Xor32RegReg(R9, R9);
            x.Xor32RegReg(R11, R11);
            x.Mov64(R10, RBP, SpillPayloadPtr);

            // Dispatch on format and the zero-extend bit (immediate bit 14).
            int[] formats = { 0x0, 0x1, 0x2, 0x4, 0x5, 0x6, 0x8, 0x9, 0xA, 0xC, 0xD, 0xE, 0xF };
            var bodies = new System.Collections.Generic.List<(int Format, bool Zx, int Jump)>();
            var done = new System.Collections.Generic.List<int>();
            x.Mov32(RAX, RBP, SpillFormat);
            x.Mov32(RDX, RBP, SpillCommand);
            x.Shr32Imm(RDX, 14);
            x.And32Imm(RDX, 1);
            foreach (int f in formats)
            {
                int cbf = 4 >> (f & 3);
                bool narrow = cbf < 4 && f != 0xF;
                x.Cmp32Imm(RAX, f);
                int notThis = x.JnzRel32Placeholder();
                if (narrow)
                {
                    x.Cmp32Imm(RDX, 0);
                    bodies.Add((f, false, x.JeRel32Placeholder()));
                    bodies.Add((f, true, x.JmpRel32Placeholder()));
                }
                else
                {
                    bodies.Add((f, false, x.JmpRel32Placeholder()));
                }
                x.PatchRel32(notThis, x.Position);
            }
            done.Add(x.JmpRel32Placeholder());                           // unreachable

            foreach ((int f, bool zx, int jump) in bodies)
            {
                x.PatchRel32(jump, x.Position);
                Label(x, $"generic fmt {f:X}{(zx ? " zx" : "")}");
                bool v45 = f == 0xF;
                int vn = (f >> 2) & 3;
                int comps = v45 ? 1 : vn + 1;
                int cb = v45 ? 2 : 4 >> (f & 3);
                int vectorBytes = comps * cb;

                int top = x.Position;
                x.Mov32(RAX, RBP, SpillVectors);
                x.Cmp32RegReg(R12, RAX);
                done.Add(x.JgeRel32Placeholder());

                // Components of the vector at R10 + R9; past the payload they read zero.
                x.Mov32(R8, RBP, SpillPayloadBytes);
                x.MovReg64Reg64(RAX, R10);
                x.Add64RegReg(RAX, R9);
                int readComps = vn == 2 ? 4 : comps;                      // V3 peeks a fourth
                // The whole vector (with V3's peeked fourth) inside the payload, as nearly
                // every vector is: read straight. Only the payload's last vectors test each
                // component against its end.
                void EmitComponents(bool bounded)
                {
                for (int k = 0; k < readComps; k++)
                {
                    x.Xor32RegReg(RDX, RDX);
                    if (vn == 2 && k == 3 && cb != 4)
                    {
                        // V3-16 / V3-8 W (ShouldZeroV3W), with the start alignment clamped to
                        // 1..4 (4 otherwise); not zeroed, the next component, or zero past
                        // the payload.
                        var zeroNarrowW = new System.Collections.Generic.List<int>();
                        x.Mov32(RCX, RBX, Off(nameof(VifRuntimeState.UnpackStartAligned)));
                        x.MovReg32Reg32(RDX, RCX);
                        x.Sub32Imm(RDX, 1);
                        x.Cmp32Imm(RDX, 3);
                        int alignedInRange = x.JbeRel32Placeholder();
                        x.MovReg32Imm32(RCX, 4);
                        x.PatchRel32(alignedInRange, x.Position);
                        x.MovReg32Reg32(RDX, R11);
                        x.Add32Imm(RDX, 1);                                     // consumed + 1
                        if (cb == 2)
                        {
                            // zero when (((c + 1) / 4) + 1 + (4 - aligned)) % 4 == 0 and c + 1 even
                            x.Test32Imm(RDX, 1);
                            int odd = x.JnzRel32Placeholder();
                            x.Shr32Imm(RDX, 2);
                            x.Add32Imm(RDX, 5);
                            x.Sub32RegReg(RDX, RCX);
                            x.Test32Imm(RDX, 3);
                            zeroNarrowW.Add(x.JzRel32Placeholder());
                            x.PatchRel32(odd, x.Position);
                        }
                        else
                        {
                            // zero when c + 1 != (aligned & 1)
                            x.And32Imm(RCX, 1);
                            x.Cmp32RegReg(RDX, RCX);
                            zeroNarrowW.Add(x.JnzRel32Placeholder());
                        }
                        x.Xor32RegReg(RDX, RDX);
                        int pastNarrowW = -1;
                        if (bounded)
                        {
                            x.MovReg32Reg32(RCX, R9);
                            x.Add32Imm(RCX, 4 * cb);
                            x.Cmp32RegReg(RCX, R8);
                            pastNarrowW = x.JaRel32Placeholder();
                        }
                        if (cb == 2 && zx) x.Movzx32FromMem16(RDX, RAX, 6);
                        else if (cb == 2) x.Movsx32FromMem16(RDX, RAX, 6);
                        else if (zx) x.Movzx32FromMem8(RDX, RAX, 3);
                        else { x.Movsx64FromMem8(RDX, RAX, 3); x.MovReg32Reg32(RDX, RDX); }
                        int narrowWDone = x.JmpRel32Placeholder();
                        foreach (int j in zeroNarrowW) x.PatchRel32(j, x.Position);
                        x.Xor32RegReg(RDX, RDX);
                        if (bounded) x.PatchRel32(pastNarrowW, x.Position);
                        x.PatchRel32(narrowWDone, x.Position);
                        x.MovMem32(RBP, SpillLanes + 12, RDX);
                        continue;
                    }
                    if (vn == 2 && k == 3)
                    {
                        // W: zero when the consumed count's parity differs from the start
                        // alignment's (UnpackStartAligned & 1); else the next word.
                        x.MovReg32Reg32(RCX, R11);
                        x.Xor32(RCX, RBX, Off(nameof(VifRuntimeState.UnpackStartAligned)));
                        x.And32Imm(RCX, 1);
                        int zeroW = x.JnzRel32Placeholder();
                        int pastW = -1;
                        if (bounded)
                        {
                            x.MovReg32Reg32(RCX, R9);
                            x.Add32Imm(RCX, 16);
                            x.Cmp32RegReg(RCX, R8);
                            pastW = x.JaRel32Placeholder();
                        }
                        x.Mov32(RDX, RAX, 12);
                        x.PatchRel32(zeroW, x.Position);
                        if (bounded) x.PatchRel32(pastW, x.Position);
                        x.MovMem32(RBP, SpillLanes + 12, RDX);
                        continue;
                    }
                    int past = -1;
                    if (bounded)
                    {
                        x.MovReg32Reg32(RCX, R9);
                        x.Add32Imm(RCX, (k + 1) * cb);
                        x.Cmp32RegReg(RCX, R8);
                        past = x.JaRel32Placeholder();
                    }
                    if (cb == 4) x.Mov32(RDX, RAX, k * 4);
                    else if (cb == 2 && (zx || v45)) x.Movzx32FromMem16(RDX, RAX, k * 2);
                    else if (cb == 2) x.Movsx32FromMem16(RDX, RAX, k * 2);
                    else if (zx) x.Movzx32FromMem8(RDX, RAX, k);
                    else { x.Movsx64FromMem8(RDX, RAX, k); x.MovReg32Reg32(RDX, RDX); }
                    if (bounded) x.PatchRel32(past, x.Position);
                    x.MovMem32(RBP, SpillLanes + k * 4, RDX);
                }
                }
                void EmitLaneFixups()
                {
                    if (v45)
                    {
                        // 5/5/5/1: x = R << 3, y = G << 3, z = B << 3, w = A << 7.
                        x.Mov32(RAX, RBP, SpillLanes);
                        x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 0x001F); x.Shl32Imm(RDX, 3);
                        x.MovMem32(RBP, SpillLanes, RDX);
                        x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 0x03E0); x.Shr32Imm(RDX, 2);
                        x.MovMem32(RBP, SpillLanes + 4, RDX);
                        x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 0x7C00); x.Shr32Imm(RDX, 7);
                        x.MovMem32(RBP, SpillLanes + 8, RDX);
                        x.MovReg32Reg32(RDX, RAX); x.And32Imm(RDX, 0x8000); x.Shr32Imm(RDX, 8);
                        x.MovMem32(RBP, SpillLanes + 12, RDX);
                    }
                    else if (vn == 0)
                    {
                        x.Mov32(RAX, RBP, SpillLanes);
                        x.MovMem32(RBP, SpillLanes + 4, RAX);
                        x.MovMem32(RBP, SpillLanes + 8, RAX);
                        x.MovMem32(RBP, SpillLanes + 12, RAX);
                    }
                    else if (vn == 1)
                    {
                        x.Mov32(RAX, RBP, SpillLanes);
                        x.MovMem32(RBP, SpillLanes + 8, RAX);
                        x.Mov32(RAX, RBP, SpillLanes + 4);
                        if (f == 4)
                        {
                            x.Mov32(RCX, RBX, Off(nameof(VifRuntimeState.UnpackStartAligned)));
                            x.Test32Imm(RCX, 1);
                            int keepW = x.JeRel32Placeholder();
                            x.Xor32RegReg(RAX, RAX);
                            x.PatchRel32(keepW, x.Position);
                        }
                        x.MovMem32(RBP, SpillLanes + 12, RAX);
                    }
                }

                // The lanes in XMM0 from SpillLanes: 4-byte loads, as the component reads
                // stored them (a 16-byte load across those stores would miss forwarding).
                void EmitGather()
                {
                    x.Mov32(RAX, RBP, SpillLanes);
                    x.MovdXmmFromReg32(0, RAX);
                    for (int lane = 1; lane < 4; lane++)
                    {
                        x.Mov32(RAX, RBP, SpillLanes + lane * 4);
                        x.Pinsrd(0, RAX, (byte)lane);
                    }
                }

                // A vector wholly inside the payload, straight into XMM0: one load of its
                // components (with V3's peeked fourth), widened in place, laid out as the
                // scalar reads and lane fix-ups lay out SpillLanes. Only the V2-32 and V3
                // W lane rules are decided in general registers.
                void EmitSimdComponents()
                {
                    int bytes = readComps * cb;
                    if (bytes == 16) x.MovdquLoad(0, RAX, 0);
                    else if (bytes == 8) x.MovqLoad(0, RAX, 0);
                    else if (bytes == 4) x.MovdXmmFromMem32(0, RAX, 0);
                    else
                    {
                        if (bytes == 2) x.Movzx32FromMem16(RDX, RAX, 0);
                        else x.Movzx32FromMem8(RDX, RAX, 0);
                        x.MovdXmmFromReg32(0, RDX);
                    }
                    if (cb == 2) { if (zx) x.Pmovzxwd(0, 0); else x.Pmovsxwd(0, 0); }
                    else if (cb == 1) { if (zx) x.Pmovzxbd(0, 0); else x.Pmovsxbd(0, 0); }
                    var zeroW = new System.Collections.Generic.List<int>();
                    if (vn == 0)
                        x.Pshufd(0, 0, 0x00);
                    else if (vn == 1)
                    {
                        x.Pshufd(0, 0, 0x44);                              // x y x y
                        if (f == 4)
                        {
                            x.Mov32(RCX, RBX, Off(nameof(VifRuntimeState.UnpackStartAligned)));
                            x.Test32Imm(RCX, 1);
                            zeroW.Add(x.JnzRel32Placeholder());
                        }
                    }
                    else if (vn == 2 && cb == 4)
                    {
                        // W: zero when the consumed count's parity differs from the start
                        // alignment's; else the next word (already lane 3).
                        x.MovReg32Reg32(RCX, R11);
                        x.Xor32(RCX, RBX, Off(nameof(VifRuntimeState.UnpackStartAligned)));
                        x.And32Imm(RCX, 1);
                        zeroW.Add(x.JnzRel32Placeholder());
                    }
                    else if (vn == 2)
                    {
                        // V3-16 / V3-8 W (ShouldZeroV3W), the start alignment clamped to 1..4.
                        x.Mov32(RCX, RBX, Off(nameof(VifRuntimeState.UnpackStartAligned)));
                        x.MovReg32Reg32(RDX, RCX);
                        x.Sub32Imm(RDX, 1);
                        x.Cmp32Imm(RDX, 3);
                        int alignedInRange = x.JbeRel32Placeholder();
                        x.MovReg32Imm32(RCX, 4);
                        x.PatchRel32(alignedInRange, x.Position);
                        x.MovReg32Reg32(RDX, R11);
                        x.Add32Imm(RDX, 1);                                 // consumed + 1
                        if (cb == 2)
                        {
                            x.Test32Imm(RDX, 1);
                            int odd = x.JnzRel32Placeholder();
                            x.Shr32Imm(RDX, 2);
                            x.Add32Imm(RDX, 5);
                            x.Sub32RegReg(RDX, RCX);
                            x.Test32Imm(RDX, 3);
                            zeroW.Add(x.JzRel32Placeholder());
                            x.PatchRel32(odd, x.Position);
                        }
                        else
                        {
                            x.And32Imm(RCX, 1);
                            x.Cmp32RegReg(RDX, RCX);
                            zeroW.Add(x.JnzRel32Placeholder());
                        }
                    }
                    if (zeroW.Count != 0)
                    {
                        int keepW = x.JmpRel32Placeholder();
                        foreach (int j in zeroW) x.PatchRel32(j, x.Position);
                        x.Xor32RegReg(RDX, RDX);
                        x.Pinsrd(0, RDX, 3);
                        x.PatchRel32(keepW, x.Position);
                    }
                }

                x.MovReg32Reg32(RCX, R9);
                x.Add32Imm(RCX, readComps * cb);
                x.Cmp32RegReg(RCX, R8);
                int vectorAtEnd = x.JaRel32Placeholder();
                if (!v45)
                    EmitSimdComponents();
                else
                {
                    EmitComponents(false);
                    EmitLaneFixups();
                    EmitGather();
                }
                int haveVector = x.JmpRel32Placeholder();
                x.PatchRel32(vectorAtEnd, x.Position);
                EmitComponents(true);
                EmitLaneFixups();
                EmitGather();
                x.PatchRel32(haveVector, x.Position);

                // Consume the source unless this is a fill write (CL <= cycle, fill mode).
                x.Mov32(RAX, RBP, SpillIsFill);
                x.Cmp32Imm(RAX, 0);
                int consume = x.JeRel32Placeholder();
                x.Mov32(RAX, RBP, SpillCl);
                x.Cmp32RegReg(R13, RAX);
                int held = x.JaeRel32Placeholder();
                x.PatchRel32(consume, x.Position);
                x.Add32Imm(R9, vectorBytes);
                x.Add32Imm(R11, 1);
                x.PatchRel32(held, x.Position);

                // RCX = the destination vector's first word; R8D = this cycle's lane codes.
                x.Mov32(RCX, RBP, SpillWordIndex);
                x.Shr32Imm(RCX, 2);
                x.Add32RegReg(RCX, R15);
                x.And32Imm(RCX, dataQwordMask);
                x.Shl32Imm(RCX, 2);
                x.MovReg32Reg32(RDX, R13);
                x.MovReg32Imm32(RAX, 3);
                x.Cmp32RegReg(RDX, RAX);
                x.Cmovg32RegReg(RDX, RAX);
                x.MovMem32(RBP, SpillMaskRow, RDX);
                x.Mov32BaseIndexScale4Disp32(R8, RBP, RDX, SpillCodes);

                // Plain stores: the four values as they are.
                x.CmpMem32Imm8(RBP, SpillPlain, 0);
                int laneChain = x.JeRel32Placeholder();
                x.MovReg32Reg32(RAX, RCX);
                x.Shl32Imm(RAX, 2);
                x.MovdquStoreBaseIndex(R14, RAX, 0);
                int lanesStored = x.JmpRel32Placeholder();
                x.PatchRel32(laneChain, x.Position);

                // The four lanes at once: each lane's code (R8D, a byte per lane: 0 the value
                // after MODE, 1 ROW, 2 COL[row], 3 the old word) to a lane mask, MODE applied
                // to the value and ROW once per vector (V4-5-5-5-1 ignores it). Lanes are
                // independent -- a lane updates ROW only where its own code is 0 -- so this
                // writes the same words and the same ROW as the per-lane chain. The value
                // (v) is XMM0 already.
                x.MovdXmmFromReg32(1, R8);
                x.Pmovzxbd(1, 1);                                        // codes
                x.MovdquLoad(2, RBX, St.Row);                            // ROW
                x.PxorXmm(3, 3);
                x.Pcmpeqd(3, 1);                                         // m0
                if (!v45)
                {
                    var mEntries = new int[4];
                    var mDone = new System.Collections.Generic.List<int>();
                    x.Mov32(RDX, RBP, SpillMode);
                    x.Cmp32Imm(RDX, 0); mEntries[0] = x.JeRel32Placeholder();
                    x.Cmp32Imm(RDX, 1); mEntries[1] = x.JeRel32Placeholder();
                    x.Cmp32Imm(RDX, 3); mEntries[3] = x.JeRel32Placeholder();
                    // MODE 2: ROW += value where the value is written; the word is the sum.
                    x.Paddd(0, 2);
                    x.MovdquReg(4, 3); x.PandXmm(4, 0);
                    x.MovdquReg(5, 3); x.PandnXmm(5, 2);
                    x.PorXmm(4, 5);
                    x.MovdquStore(RBX, St.Row, 4);
                    mDone.Add(x.JmpRel32Placeholder());
                    // MODE 1: the word is value + ROW.
                    x.PatchRel32(mEntries[1], x.Position);
                    x.Paddd(0, 2);
                    mDone.Add(x.JmpRel32Placeholder());
                    // MODE 3: ROW = value where the value is written.
                    x.PatchRel32(mEntries[3], x.Position);
                    x.MovdquReg(4, 3); x.PandXmm(4, 0);
                    x.MovdquReg(5, 3); x.PandnXmm(5, 2);
                    x.PorXmm(4, 5);
                    x.MovdquStore(RBX, St.Row, 4);
                    x.PatchRel32(mEntries[0], x.Position);
                    foreach (int dn in mDone) x.PatchRel32(dn, x.Position);
                }
                // r = (v & m0) | (ROW & m1) | (COL[row] & m2) | (old & m3); ROW is the value
                // before this vector's update, which only m0 lanes changed.
                x.PandXmm(0, 3);
                x.MovReg32Imm32(RAX, 1);
                x.MovdXmmFromReg32(4, RAX); x.Pshufd(4, 4, 0);
                x.Pcmpeqd(4, 1);                                         // m1
                x.PandXmm(4, 2);
                x.PorXmm(0, 4);
                x.Mov32(RDX, RBP, SpillMaskRow);
                x.Mov32BaseIndexScale4Disp32(RAX, RBX, RDX, St.Col);
                x.MovdXmmFromReg32(4, RAX); x.Pshufd(4, 4, 0);           // COL[row]
                x.MovReg32Imm32(RAX, 2);
                x.MovdXmmFromReg32(5, RAX); x.Pshufd(5, 5, 0);
                x.Pcmpeqd(5, 1);                                         // m2
                x.PandXmm(4, 5);
                x.PorXmm(0, 4);
                x.MovReg32Reg32(RAX, RCX);
                x.Shl32Imm(RAX, 2);                                      // the vector's byte offset
                x.MovdquLoadBaseIndex(4, R14, RAX);                      // old
                x.MovReg32Imm32(RDX, 3);
                x.MovdXmmFromReg32(5, RDX); x.Pshufd(5, 5, 0);
                x.Pcmpeqd(5, 1);                                         // m3
                x.PandXmm(4, 5);
                x.PorXmm(0, 4);
                x.MovdquStoreBaseIndex(R14, RAX, 0);

                x.PatchRel32(lanesStored, x.Position);

                // Next destination and write cycle; skip mode steps past CL - WL.
                x.Add32Imm(R15, 1);
                x.Add32Imm(R13, 1);
                x.Mov32(RAX, RBP, SpillWl);
                x.Cmp32RegReg(R13, RAX);
                int cycleOn = x.JnzRel32Placeholder();
                x.Xor32RegReg(R13, R13);
                x.Mov32(RAX, RBP, SpillSkip);
                x.Add32RegReg(R15, RAX);
                x.PatchRel32(cycleOn, x.Position);
                x.Add32Imm(R12, 1);
                int again = x.JmpRel32Placeholder();
                x.PatchRel32(again, top);
            }

            foreach (int d in done)
                x.PatchRel32(d, x.Position);
            x.Mov32(R12, RBP, SpillSaveR12);
            x.Mov32(R13, RBP, SpillSaveR13);
            x.Mov32(R15, RBP, SpillSaveR15);
            written.Add(x.JmpRel32Placeholder());
        }

        // What ProcessWord and ProcessCommand write for every command they decode.
        // EAX = command, ECX = CMD, R15D = its qword slot. Clobbers EDX.
        private static void EmitDecode(X64Emitter x)
        {
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommand)), RAX);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0xFFFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingImmediate)), RDX);
            x.MovReg32Reg32(RDX, RAX);
            x.Shr32Imm(RDX, 16);
            x.And32Imm(RDX, 0xFF);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingNum)), RDX);
            x.MovMem32(RBX, St.Num, RDX);
            x.MovMem32(RBX, Off(nameof(VifRuntimeState.PendingCommandCode)), RCX);
            x.MovMem32(RBX, St.Code, RAX);
            x.MovMem32Imm32(RBX, St.GifWait, 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.DirectGifWait)), 0);
            x.MovMem32(RBX, St.ActiveWordInQword, R15);
            x.MovReg32Reg32(RDX, R15);
            x.Add32Imm(RDX, 1);
            x.And32Imm(RDX, 3);
            x.MovMem32(RBX, St.StreamWordOffset, RDX);
            x.MovMem32Imm32(RBX, St.Vps, 0);
        }

        // What ProcessPayloadWord leaves after a command's last payload word.
        private static void EmitPayloadEnd(X64Emitter x, int payloadWords)
        {
            x.MovMem32Imm32(RBX, St.Num, 0);
            x.MovMem32Imm32(RBX, St.PayloadIndex, 0);
            x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.MpgWordsRemaining)), 0);
            x.MovMem32Imm32(RBX, St.UnpackWordsRemaining, 0);
            // The last payload word's slot.
            EmitSlot(x, RDX, RDI, payloadWords, R10);
            x.MovMem32(RBX, St.ActiveWordInQword, RDX);
            x.Add32Imm(RDX, 1);
            x.And32Imm(RDX, 3);
            x.MovMem32(RBX, St.StreamWordOffset, RDX);
        }

        // dst = the qword slot of word (index + add): its own slot byte when the caller
        // passed them, else the transfer's pattern from startSlot. Clobbers scratch.
        private static void EmitSlot(X64Emitter x, X64Reg dst, X64Reg index, int add, X64Reg scratch)
        {
            x.Mov64(scratch, RBP, SpillSlots);
            x.Test64RegReg(scratch, scratch);
            int pattern = x.JeRel32Placeholder();
            x.MovReg32Reg32(dst, index);
            if (add != 0)
                x.Add32Imm(dst, add);
            x.Add64RegReg(scratch, dst);
            x.Movzx32FromMem8(dst, scratch, 0);
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(pattern, x.Position);
            x.MovReg32Reg32(dst, R13);
            x.Add32RegReg(dst, index);
            if (add != 0)
                x.Add32Imm(dst, add);
            x.PatchRel32(done, x.Position);
            x.And32Imm(dst, 3);
        }

        private static int Off(string field) =>
            (int)System.Runtime.InteropServices.Marshal.OffsetOf<VifRuntimeState>(field);
    }
}
