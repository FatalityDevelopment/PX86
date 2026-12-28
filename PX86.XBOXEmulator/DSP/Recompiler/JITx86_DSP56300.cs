using System.Runtime.InteropServices;
using static PX86.DSP56300;

namespace PX86.XBOXEmulator.DSP;

public sealed unsafe partial class DSP
{
    public delegate* unmanaged<int, int> RunX86Chain;
    public bool NativeMode { get; private set; }
    private NativeContext* nativeContext;
    private nint arena, unwindTable;
    private int used, firstBlock, committed, dispatch, tail, exit, miss;
    private nint* entries;
    private Owner** owners;
    private Owner* ownerNodes, freeOwner;
    private int usedOwners;
    private JITx86_DSP56300.Compiler? compiler;
    internal bool NativeDMARequested => nativeContext->DMARequested != 0;
    internal void CompleteNativeDMA() => nativeContext->DMARequested = 0;

    public int SetNativeMode(bool enabled)
    {
        if (enabled && RunX86Chain == null)
        {
            int result = JITx86_DSP56300.InitializeX86Chain(this);
            if (result < 0) { JITx86_DSP56300.Dispose(this); return result; }
        }
        if (NativeMode != enabled) Array.Clear(cache);
        NativeMode = enabled;
        return 0;
    }
    internal void DisposeNative() { JITx86_DSP56300.Dispose(this); NativeMode = false; }
    private void InvalidateNative(uint address)
    {
        if (owners == null) return;
        for (Owner* node = owners[address]; node != null; node = node->Next)
            if (*node->Entry == node->Code) *node->Entry = 0;
    }
    private void ResetNative()
    {
        if (entries == null) return;
        NativeMemory.Clear(entries, 4096 * (nuint)sizeof(nint));
        NativeMemory.Clear(owners, 4096 * (nuint)sizeof(nint));
        freeOwner = null; usedOwners = 0; nativeContext->DMARequested = 0; nativeContext->ProgramVersion++; used = firstBlock;
        programReplaced = true;
        Array.Clear(modeMisses);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeContext
    {
        public RuntimeState* State;
        public uint* Registers, X, Y, P, Mix, StackPC, StackSR;
        public nint* Entries;
        public Owner** Owners;
        public nint Recompile, DMARegisters;
        public int DMARequested;
        public uint FaultDetail;
        public int Reason, Event, Unit;
        public uint FaultAddress;
        public long ProgramVersion; // advanced by every P memory change (flag liveness)
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Owner { public Owner* Next; public nint* Entry; public nint Code; }

    // More than every block of a program needs; reused as blocks go.
    private const int OwnerCount = 1 << 17;
    private void AddOwner(uint word, nint* entry, nint code)
    {
        for (Owner** link = &owners[word]; *link != null;)
        {
            Owner* old = *link;
            if (*old->Entry == old->Code && old->Entry != entry) { link = &old->Next; continue; }
            *link = old->Next; old->Next = freeOwner; freeOwner = old;
        }
        Owner* node = freeOwner;
        if (node != null) freeOwner = node->Next; else node = ownerNodes + usedOwners++;
        node->Next = owners[word]; node->Entry = entry; node->Code = code;
        owners[word] = node;
    }

    // Static compiler; the processor owns its executable arena, cache and entry point.
    private static partial class JITx86_DSP56300
    {
        private static DSP? gp, ep;
        private const int ArenaSize = 64 * 1024 * 1024, CommitSize = 1024 * 1024;
        private const int CodeLimit = ArenaSize - 4096;
        [DllImport("kernel32.dll")] private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protection);
        [DllImport("kernel32.dll")] private static extern int VirtualFree(nint address, nuint size, uint type);
        [DllImport("kernel32.dll")] private static extern int FlushInstructionCache(nint process, nint address, nuint size);
        [DllImport("kernel32.dll")] private static extern byte RtlAddFunctionTable(nint table, uint count, ulong baseAddress);
        [DllImport("kernel32.dll")] private static extern byte RtlDeleteFunctionTable(nint table);

        private static int Error(DSP dsp, string message)
        { dsp.LastError = $"Xbox {dsp.Name} DSP native: {message}"; return -2; }

        internal static int InitializeX86Chain(DSP dsp)
        {
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return Error(dsp, "Windows x64 required.");
            RuntimeState state = default; RuntimeState* p = &state;
            NativeContext context = default; NativeContext* c = &context;
            if ((byte*)&p->GlobalIndex-(byte*)p != 0 || (byte*)&p->RepeatAddress-(byte*)p != 4 ||
                (byte*)&p->RepeatRemaining-(byte*)p != 8 || (byte*)&p->RepeatSavedLC-(byte*)p != 12 ||
                (byte*)&p->TotalCycles-(byte*)p != 16 || (byte*)&p->RetiredInstructions-(byte*)p != 24 ||
                (byte*)&p->StackDepth-(byte*)p != 32 || (byte*)&p->FrameActive-(byte*)p != 40 ||
                (byte*)&p->FrameStatus-(byte*)p != 44 ||
                (byte*)&p->Waiting-(byte*)p != 48 || (byte*)&p->Stopped-(byte*)p != 49 ||
                (byte*)&p->ResetHeld-(byte*)p != 50 || (byte*)&p->PollingCycles-(byte*)p != 56 ||
                sizeof(RuntimeState) != 64 || sizeof(NativeContext) != 128 ||
                (byte*)&c->ProgramVersion-(byte*)c != 120 ||
                (byte*)&c->DMARequested-(byte*)c != 96 || (byte*)&c->Reason-(byte*)c != 104 || (byte*)&c->Event-(byte*)c != 108 ||
                (byte*)&c->Unit-(byte*)c != 112 || (byte*)&c->FaultDetail-(byte*)c != 100 ||
                (byte*)&c->FaultAddress-(byte*)c != 116)
                return Error(dsp, "native state layout mismatch.");
            dsp.used = dsp.committed = 0;
            dsp.arena = VirtualAlloc(0, ArenaSize, 0x2000, 0x01);
            if (dsp.arena == 0 || VirtualAlloc(dsp.arena + CodeLimit, 4096, 0x1000, 0x40) == 0)
                return Error(dsp, "executable arena allocation failed.");
            dsp.entries = (nint*)NativeMemory.AllocZeroed(4096, (nuint)sizeof(nint));
            dsp.owners = (Owner**)NativeMemory.AllocZeroed(4096, (nuint)sizeof(nint));
            dsp.ownerNodes = (Owner*)NativeMemory.AllocZeroed(OwnerCount, (nuint)sizeof(Owner));
            dsp.freeOwner = null; dsp.usedOwners = 0;
            dsp.compiler = new(dsp);
            dsp.nativeContext = (NativeContext*)NativeMemory.AllocZeroed((nuint)sizeof(NativeContext));
            fixed (RuntimeState* runtime = dsp.runtime)
            fixed (uint* pcStack = dsp.stackPC, srStack = dsp.stackSR)
            {
                *dsp.nativeContext = new NativeContext { State = runtime, Registers = dsp.Reg, X = dsp.xp,
                    Y = dsp.yp, P = dsp.pp, Mix = dsp.mp, StackPC = pcStack, StackSR = srStack,
                    Entries = dsp.entries, Owners = dsp.owners,
                    Recompile = (nint)(delegate* unmanaged<int, int>)&Recompile,
                    DMARegisters = dsp.apu.DSPDMARegisters(dsp),
                    Unit = dsp.Global ? 0 : 1 };
            }
            X64DSPEmitter e = dsp.compiler.Emitter;
            e.Restart(0);
            e.Enter((long)(nint)dsp.nativeContext);
            dsp.dispatch = e.Here; e.Dispatch(-1, -2, -3);
            dsp.tail = e.Here; e.Tail(dsp.dispatch, -2);
            dsp.miss = e.Here; e.Resolve(-1, dsp.miss); e.Recompile(dsp.dispatch, -3);
            e.Resolve(-2, e.Here); e.Reason(-2);
            dsp.exit = e.Here; e.Resolve(-3, dsp.exit); e.Exit();
            if (!Publish(dsp, e)) return Error(dsp, "chain publication failed.");
            dsp.firstBlock = dsp.used;
            byte[] unwind = [1,16,9,0,16,0xC2,12,0xF0,10,0xE0,8,0xD0,6,0xC0,4,0x70,3,0x60,2,0x50,1,0x30,0,0];
            Marshal.Copy(unwind, 0, dsp.arena + CodeLimit, unwind.Length);
            uint* table = (uint*)(dsp.arena + CodeLimit + 32); table[0] = 0; table[1] = CodeLimit; table[2] = CodeLimit;
            if (RtlAddFunctionTable((nint)table, 1, (ulong)(nuint)dsp.arena) == 0)
                return Error(dsp, "unwind registration failed.");
            dsp.unwindTable = (nint)table;
            if (dsp.Global) gp = dsp; else ep = dsp;
            dsp.RunX86Chain = (delegate* unmanaged<int, int>)dsp.arena;
            return 0;
        }
        private static bool Publish(DSP dsp, X64DSPEmitter e)
        {
            if (!e.Resolved || e.Base != dsp.used || e.Length > CodeLimit-dsp.used) return false;
            int end = dsp.used+e.Length;
            if (end>dsp.committed)
            {
                int next=Math.Min(CodeLimit,(end+CommitSize-1)&-CommitSize);
                if (VirtualAlloc(dsp.arena+dsp.committed,(nuint)(next-dsp.committed),0x1000,0x40)==0) return false;
                dsp.committed=next;
            }
            fixed(byte* source=e.Code) Buffer.MemoryCopy(source,(void*)(dsp.arena+dsp.used),e.Length,e.Length);
            if (FlushInstructionCache((nint)(-1),dsp.arena+dsp.used,(nuint)e.Length)==0) return false;
            dsp.used=(end+15)&-16;
            return true;
        }
        internal static void Dispose(DSP dsp)
        {
            dsp.RunX86Chain = null;
            if (dsp.unwindTable != 0) RtlDeleteFunctionTable(dsp.unwindTable);
            if (dsp.arena != 0) VirtualFree(dsp.arena, 0, 0x8000);
            if (dsp.entries != null) NativeMemory.Free(dsp.entries);
            if (dsp.owners != null) NativeMemory.Free(dsp.owners);
            if (dsp.nativeContext != null) NativeMemory.Free(dsp.nativeContext);
            if (dsp.ownerNodes != null) NativeMemory.Free(dsp.ownerNodes);
            dsp.ownerNodes = dsp.freeOwner = null; dsp.compiler = null;
            if (dsp.Global && ReferenceEquals(gp, dsp)) gp = null;
            if (!dsp.Global && ReferenceEquals(ep, dsp)) ep = null;
            dsp.arena = dsp.unwindTable = 0; dsp.entries = null; dsp.owners = null; dsp.nativeContext = null;
        }
        private static int ErrorAtPC(DSP dsp, string detail)
        {
            uint pc = dsp.GlobalIndex;
            return Error(dsp, $"{detail}: PC={pc:X6} opcode={(pc < 4096 ? dsp.pp[pc] : 0):X6}.");
        }

    }
}
