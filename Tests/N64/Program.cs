using PX86.N64Emulator;
using PX86.N64Emulator.HWController;
using PX86.N64Emulator.Memory;

// Windows x64. Uses short IMEM programs, no ROM, Vulkan or audio.
internal static unsafe class Program
{
    private const uint Break = 0x0000000d;
    private const uint Add = 0x24210001; // addiu r1,r1,1
    private const uint Load = 0x8c010000; // lw r1,0(r0)
    private const uint Store = 0xac000000; // sw r0,0(r0)
    private static uint Xor(int d, int s, int t) =>
        0x4a00002cu | (uint)(d << 6 | s << 11 | t << 16);

    private static readonly bool memory = AllocateMemory();
    private static bool AllocateMemory()
    {
        PX86.UnifiedMemory.Require(MemoryLayout.TOTAL);
        PX86.UnifiedMemory.Allocate();
        return true;
    }

    private static readonly SP sp = new(new MI(), new DPC());
    private static readonly RSP rsp = sp.Processor;

    private static void Start(uint[] words)
    {
        sp.Reset();
        new Span<uint>(RAM.SP_DMEM, 1024).Clear();
        new Span<uint>(RAM.SP_IMEM, 1024).Fill(Break);
        words.CopyTo(new Span<uint>(RAM.SP_IMEM, 1024));
        rsp.State->Status = 0;
    }

    // Expected times include the terminal BREAK instruction.
    private static void Check(string name, int expected, params uint[] words)
    {
        Start(words);
        int interpreted = rsp.RunX(4096);
        uint scalar = rsp.State->Gpr[1];
        RSP.Pipeline stages = rsp.State->Stages;
        Start(words);
        long compiled = rsp.RunX86Chain(4096);
        if (compiled != interpreted || (expected != 0 && compiled != expected) ||
            scalar != rsp.State->Gpr[1] || !stages.Equals(rsp.State->Stages) ||
            (rsp.State->Status & 3) != 3)
            throw new Exception($"{name} expected {expected}, interpreter {interpreted}, JIT {compiled}");
    }

    private static void CheckRestore()
    {
        Start([Xor(3, 1, 2), Xor(4, 3, 2)]);
        rsp.Exec1();
        using var bytes = new MemoryStream();
        sp.WriteState(new BinaryWriter(bytes));
        foreach (int version in new[] { 24, 23 })
        {
            bytes.Position = 0;
            sp.ReadState(new BinaryReader(bytes), version);
            if (bytes.Position != bytes.Length - (version == 23 ? 13 : 0) ||
                rsp.RunX86Chain(64) != (version == 23 ? 2 : 5))
                throw new Exception($"RSP pipeline restore v{version}");
        }
    }

    private static void CheckVideoDeadlines()
    {
        var mi = new MI();
        var vi = new VI(mi);
        vi.Registers[VI.HSync] = 3093;
        vi.Registers[VI.Leap] = 3000;
        vi.Registers[VI.VSync] = 525;
        vi.Registers[VI.Interrupt] = 2;
        vi.Registers[VI.Current] = 524;
        vi.RunX(2091);
        // 1003 video clocks remain. A fractional clock carried across CPU
        // slices can move the next deadline one CPU cycle earlier.
        if (vi.LimitCpuSlice(2040, 0) != 1932 || vi.LimitCpuSlice(2040, 45000000) != 1931 ||
            vi.LimitCpuSlice(512, 0) != 512)
            throw new Exception("VI retrace deadline");
        vi.RunX(1003);
        vi.RunX(3091);
        if (vi.Frames != 1 || vi.LimitCpuSlice(2040, 0) != 6 || (mi.Pending & MI.VI) != 0)
            throw new Exception("VI interrupt deadline");
        vi.RunX(3);
        if ((mi.Pending & MI.VI) == 0)
            throw new Exception("VI interrupt missing");
        vi.Registers[VI.Interrupt] = 4;
        vi.RunX(2997);
        if (vi.LimitCpuSlice(2040, 0) != 6)
            throw new Exception("VI leap line deadline");

        vi.Reset();
        vi.Registers[VI.HSync] = 3093;
        vi.Registers[VI.VSync] = 524;
        vi.Registers[VI.Interrupt] = 4;
        vi.Registers[VI.Current] = 1;
        vi.RunX(3091);
        if (vi.LimitCpuSlice(2040, 0) != 6)
            throw new Exception("Odd field VI interrupt deadline");
        vi.RunX(3);
        if ((mi.Pending & MI.VI) == 0)
            throw new Exception("Odd field VI interrupt missing");
    }

    private static void CheckScanout()
    {
        // Model the two command orders with a single image. Each letter is
        // a distinct picture. A held image must survive an immediate next flip.
        static void Replay(string input, string expected, double[] completions, bool progressive = true)
        {
            var pacer = new ScanoutPacer();
            char image = '?';
            int sync = 0;
            for (int i = 0; i < input.Length; i++)
            {
                while (sync < completions.Length && completions[sync] <= i + 1)
                    pacer.FullSync(completions[sync++]);
                bool previous = pacer.PresentPrevious((ulong)i + 1, input[i], 0, progressive);
                char displayed = previous ? image : input[i];
                if (displayed != expected[i])
                    throw new Exception($"VI {i + 1} of {input}: expected {expected[i]}, got {displayed}");
                image = input[i];
            }
        }

        Replay("ABCCDDDEFF", "ABBCCDDEEF", [0.1, 2.0, 4.0, 6.1, 8.0]);
        Replay("ABCDEE", "ABBCDE", [0.1, 2.0, 3.1, 4.1]);
        Replay("ABCDEF", "ABCDEF", [0.9, 1.9, 2.9, 3.9, 4.9]);
        Replay("ABABAB", "ABABAB", [0.1, 2.0, 4.0], false);
        Replay("AAABBBCCC", "AAABBBCCC", [2.9, 5.9, 8.9]);

        var direct = new ScanoutPacer();
        direct.FullSync(0.1);
        direct.PresentPrevious(1, 0, 0, true);
        direct.FullSync(2.0);
        direct.PresentPrevious(2, 1, 0, true);
        if (direct.PresentPrevious(3, 2, 1, true))
            throw new Exception("Front buffer drawing must not start a hold");
    }

    public static void Main()
    {
        uint vector = Xor(3, 1, 2);
        Check("scalar then vector", 2, Add, vector);
        Check("vector then scalar", 2, vector, Add);
        Check("two scalar slots", 3, Add, Add);
        Check("two vector slots", 3, vector, Xor(4, 1, 2));
        Check("vector dependency", 6, vector, Xor(4, 3, 2));
        Check("scalar dependency", 5, Load, Add);
        Check("load to store bubble", 5, Load, 0, Store);
        Check("load and dependent vector", 6, 0xc8012000, vector);
        Check("load and independent vector", 2, 0xc8052000, vector);
        Check("taken branch and aligned target", 5, 0x10000003, vector, Break, Break, Add, vector);
        Check("unaligned branch target", 6, 0x10000002, vector, Break, Add, vector);
        Check("odd fallthrough after untaken BEQ", 5, Add, 0x10200005, 0, Add, vector, Break, Break, Break);
        Check("odd target after taken BNE", 7, Add, 0x14200003, 0, Break, Break, Add, vector, Break);
        Check("even target after taken BNE", 6, Add, 0x14200002, 0, Break, Add, vector, Break);
        Check("branch paired with preceding vector", 4, vector, 0x10000002, Add, Break);
        CheckRestore();
        CheckVideoDeadlines();
        CheckScanout();

        var random = new Random(64);
        uint[] ops = [Add, Load, Store, 0, vector, Xor(2, 3, 1), Xor(1, 2, 3), Xor(31, 1, 2), Xor(5, 31, 1)];
        for (int n = 0; n < 128; ++n)
            Check($"linear stream {n}", 0, random.GetItems(ops, 32));
        Console.WriteLine("RSP timing, interpreter/JIT comparison, state restore and VI pacing passed.");
    }
}
