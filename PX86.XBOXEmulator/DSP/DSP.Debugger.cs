using System.Runtime.InteropServices;
using System.Text;
using static PX86.DSP56300;

namespace PX86.XBOXEmulator.DSP
{
    public sealed unsafe partial class DSP
    {
        internal byte[] ReadDebugMemory(int space, uint offset, int length, bool truncate = false)
        {
            uint[] backing = space switch { 0 => x, 1 => y, _ => p };
            int size = backing.Length * 4;
            if (offset >= size || length < 1) return [];
            if ((ulong)offset + (uint)length > (uint)size)
            {
                if (!truncate) return [];
                length = size - (int)offset;
            }
            return MemoryMarshal.AsBytes(backing.AsSpan()).Slice((int)offset, length).ToArray();
        }

        internal bool WriteDebugMemory(int space, uint offset, byte[] data)
        {
            uint[] backing = space switch { 0 => x, 1 => y, _ => p };
            if ((ulong)offset + (uint)data.Length > (uint)(backing.Length * 4)) return false;
            // Use the actual DSP write path; P writes invalidate both native and decoded code.
            int end = (int)offset + data.Length;
            for (int at = (int)offset & ~3; at < end; at += 4)
            {
                uint value = backing[at >> 2];
                for (int b = Math.Max(at, (int)offset); b < Math.Min(at + 4, end); b++)
                {
                    int shift = (b - at) * 8;
                    value = (value & ~(255u << shift)) | ((uint)data[b - (int)offset] << shift);
                }
                if (Write(space, (uint)(at >> 2), value) < 0) return false;
            }
            return true;
        }

        internal string ReadDebugRegisters()
        {
            StringBuilder text = new();
            text.AppendLine($"pc={GlobalIndex * 4:X8}"); // shared byte-address debugger
            text.AppendLine($"p.word={GlobalIndex:X6}");
            for (uint i = 0; i < R.Length; i++)
            {
                if (!IsRegister(i) || i is A or B or SSH or SSL) continue;
                text.AppendLine($"{RegisterName(i)}={R[i]:X6}");
            }
            text.AppendLine($"accA={(ulong)Accumulator(0) & 0xFFFFFFFFFFFFFFUL:X14}");
            text.AppendLine($"accB={(ulong)Accumulator(1) & 0xFFFFFFFFFFFFFFUL:X14}");
            // Read the real stack without the side effects of an SSH instruction.
            text.AppendLine($"SSH={stackPC[runState.StackDepth]:X6}");
            text.AppendLine($"SSL={stackSR[runState.StackDepth]:X6}");
            text.AppendLine($"repeat.address={runState.RepeatAddress:X6}");
            text.AppendLine($"repeat.count={runState.RepeatRemaining:X6}");
            text.AppendLine($"frame.status={runState.FrameStatus:X6}");
            return text.ToString();
        }

        internal bool WriteDebugRegister(string name, uint value)
        {
            if (name.Equals("pc", StringComparison.OrdinalIgnoreCase))
            {
                if ((value & 3) != 0 || value / 4 >= p.Length || runState.RepeatRemaining != 0 || (R[SR] & 0x8000) != 0) return false;
                runState.GlobalIndex = value / 4;
                return true;
            }
            for (uint i = 0; i < R.Length; i++)
            {
                if (!IsRegister(i) || i is A or B or SP or SC or SSH or SSL or SR or OMR or LA or LC) continue;
                if (name.Equals(RegisterName(i), StringComparison.OrdinalIgnoreCase)) return WriteRegister(i, value) == 0;
            }
            return false;
        }
    }
}
