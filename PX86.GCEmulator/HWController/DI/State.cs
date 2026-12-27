using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class DI
    {
        // Registers (40), command state (40), media length (8), header SHA256 (32), music.
        public static readonly int SavedStateSize = OldStateSize + Unsafe.SizeOf<StreamState>();
        public const int OldStateSize = 120;

        public static byte[] DumpState()
        {
            byte[] data = new byte[SavedStateSize];
            MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(STATUS, 10)).CopyTo(data);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(40), DriveError);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(44), DriveStatus);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(48), RemainingCycles);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(56), PendingCommand);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(60), PendingAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64), PendingLength);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(68), PendingReadLength);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(72), PendingOffset);
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(80), Disc?.Length ?? 0);
            if (Disc != null)
                SHA256.HashData(Disc.Header).CopyTo(data, 88);
            MemoryMarshal.Write(data.AsSpan(OldStateSize), in stream);
            return data;
        }

        public static void LoadState(byte[] data)
        {
            if ((data.Length != SavedStateSize && data.Length != OldStateSize) ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(44)) > 5 ||
                (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(60)) & ~0x03FFFFE0u) != 0 ||
                (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(64)) & ~0x03FFFFE0u) != 0 ||
                BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(80)) != (Disc?.Length ?? 0))
                throw new InvalidDataException("Invalid DI state or different mounted disc.");
            if (Disc != null && !SHA256.HashData(Disc.Header).AsSpan().SequenceEqual(data.AsSpan(88, 32)))
                throw new InvalidDataException("DI state belongs to a different disc header.");
            ulong remaining = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(48));
            uint control = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28));
            if ((remaining != 0) != ((control & 1) != 0) || remaining > 4860UL + 0x03FFFFE0UL * 162)
                throw new InvalidDataException("Invalid DI command timing state.");
            ResetStream(Disc != null && Disc.Header[8] != 0);
            if (data.Length == SavedStateSize)
            {
                StreamState music = MemoryMarshal.Read<StreamState>(data.AsSpan(OldStateSize));
                if (music.Sample > StreamBlockSamples) throw new InvalidDataException("Invalid DI music state.");
                stream = music;
            }
            data.AsSpan(0, 40).CopyTo(MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(STATUS, 10)));
            DriveError = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(40));
            DriveStatus = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(44));
            RemainingCycles = remaining;
            PendingCommand = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(56));
            PendingAddress = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(60));
            PendingLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(64));
            PendingReadLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(68));
            PendingOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(72));
            if (((RAM.HW_REGS[STATUS] >> 1) & RAM.HW_REGS[STATUS] & 0x2A) != 0 ||
                ((RAM.HW_REGS[COVER] >> 1) & RAM.HW_REGS[COVER] & 2) != 0)
                PI.SetInterrupt(PI.IRQ.DI);
            else
                PI.ClearInterrupt(PI.IRQ.DI);
        }
    }
}
