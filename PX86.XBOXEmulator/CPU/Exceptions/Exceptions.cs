using System.Text;

namespace PX86.XBOXEmulator.CPU;

public sealed unsafe partial class CPU
{
    // External test/debug entry; the live chain enters the native exception
    // section directly, without this or any other managed CPU execution method.
    internal int Exception(int vector, bool software = false, int error = -1) =>
        ((delegate* unmanaged<RuntimeState*, uint, int, int, int>)NativeCold.Exception)(runState, (uint)vector, software ? 1 : 0, error);

    internal string ReadPageFaults()
    {
        StringBuilder output = new();
        ulong count = runState->NativePageFaultCount;
        output.AppendLine($"Page faults: {count}; last exception={LastExceptionVector:X2} at {LastExceptionPC:X8}");
        for (ulong i = 0; i < Math.Min(count, 8UL); i++) Append((int)i, i);
        ulong start = Math.Max(Math.Min(count, 8UL), count > 16 ? count - 16 : 0);
        if (start > 8) output.AppendLine("...");
        for (ulong i = start; i < count; i++) Append(8 + (int)(i % 16), i);
        return output.ToString();

        void Append(int slot, ulong index)
        {
            uint* r = (uint*)(runState->NativePageFaults + slot * 72);
            output.AppendLine($"#{index + 1} PC={r[0]:X8} CR2={r[1]:X8} ERR={r[14]:X} ESP={r[2]:X8} EBP={r[3]:X8} CR3={r[4]:X8} FLAGS={r[5]:X8} PDE={r[6]:X8} PTE={r[7]:X8} delivery={(int)r[15]} retired={*(ulong*)(r + 16)}");
            output.AppendLine($"   EAX={r[8]:X8} ECX={r[9]:X8} EDX={r[10]:X8} EBX={r[11]:X8} ESI={r[12]:X8} EDI={r[13]:X8}");
            // Read the fault site, not the later kernel HLT loop. This is a
            // paused/error-path inspection of current memory, never a JIT callback.
            byte* code = stackalloc byte[15];
            int length = 0;
            while (length < 15 && memory.ReadDebug(unchecked(r[0] + (uint)length), out code[length]) == 0) length++;
            if (length != 0)
            {
                string instruction = x86ia32.Disassemble(code, length, r[0], Code32, Code32, out int width);
                output.AppendLine($"   Fault-site current bytes: {Convert.ToHexString(new ReadOnlySpan<byte>(code, length))}  {instruction}");
            }
            else output.AppendLine("   Fault-site current bytes unavailable");
            output.Append("   Fault stack (current memory):");
            for (uint i = 0; i < 12; i++)
            {
                uint address = unchecked(r[2] + i * 4), word = 0;
                bool valid = true;
                for (int b = 0; b < 4; b++)
                {
                    if (memory.ReadDebug(unchecked(address + (uint)b), out byte value) != 0) { valid = false; break; }
                    word |= (uint)value << (8 * b);
                }
                output.Append(valid ? $" {word:X8}" : " ????????");
            }
            output.AppendLine();
        }
    }
}
