using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class PE
    {
        public const int TextureStateOffset = 0x40 + 0x400 + 4;
        public const int ColorStateOffset = TextureStateOffset + (int)RAM.SIZE_GX_TMEM;
        public const int DepthStateOffset = ColorStateOffset + (int)RAM.SIZE_EFB_PLANE;
        public const int TevStateOffset = DepthStateOffset + (int)RAM.SIZE_EFB_PLANE;
        public const int SavedStateSize = TevStateOffset + 64;

        public static byte[] DumpState()
        {
            if (HWController.gx != null)
            {
                if (HWController.gx.DrainEfbWrites() < 0 || HWController.gx.FlushDraws(true) < 0)
                    throw new IOException(HWController.gx.ErrorContext);
            }
            byte[] data = new byte[SavedStateSize];
            MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, 0x40 / 4)).CopyTo(data);
            MemoryMarshal.AsBytes(RAM.GX_BP_REGS.AsSpan()).CopyTo(data.AsSpan(0x40));
            data[0x440] = PendingInterrupts;
            data[0x441] = BoundingBoxEnabled;
            new Span<byte>(RAM.GX_TMEM, (int)RAM.SIZE_GX_TMEM).CopyTo(data.AsSpan(TextureStateOffset));
            new Span<byte>(RAM.EFB_COLOR, RAM.SIZE_EFB_PLANE).CopyTo(data.AsSpan(ColorStateOffset));
            new Span<byte>(RAM.EFB_DEPTH, RAM.SIZE_EFB_PLANE).CopyTo(data.AsSpan(DepthStateOffset));
            MemoryMarshal.AsBytes(RAM.GX_TEV_REGS.AsSpan()).CopyTo(data.AsSpan(TevStateOffset));
            return data;
        }

        public static void LoadState(byte[] data)
        {
            if (data.Length != SavedStateSize)
                throw new InvalidDataException("Invalid PE state size.");
            ReadOnlySpan<uint> registers = MemoryMarshal.Cast<byte, uint>(data.AsSpan(0, 0x40));
            if ((registers[2] & 0xFFFC) != 0 || data[0x440] > 3 || data[0x441] > 1 ||
                ((registers[4] | registers[5]) & ~0x03FF03FFu) != 0)
                throw new InvalidDataException("Invalid PE register state.");
            foreach (uint value in MemoryMarshal.Cast<byte, uint>(data.AsSpan(0x40, 0x400)))
                if (value > 0x00FFFFFF)
                    throw new InvalidDataException("Invalid BP register state.");
            foreach (uint value in MemoryMarshal.Cast<byte, uint>(data.AsSpan(TevStateOffset, 64)))
                if ((value & ~0x7FF7FFu) != 0)
                    throw new InvalidDataException("Invalid TEV register state.");
            foreach (uint value in MemoryMarshal.Cast<byte, uint>(data.AsSpan(ColorStateOffset, RAM.SIZE_EFB_PLANE * 2)))
                if (value > 0xFFFFFF)
                    throw new InvalidDataException("Invalid EFB plane state.");
            HWController.gx?.Reset();
            data.AsSpan(0, 0x40).CopyTo(MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, 0x40 / 4)));
            data.AsSpan(0x40, 0x400).CopyTo(MemoryMarshal.AsBytes(RAM.GX_BP_REGS.AsSpan()));
            PendingInterrupts = data[0x440];
            BoundingBoxEnabled = data[0x441];
            EfbReadPending = false;
            EfbReadReady = false;
            data.AsSpan(TextureStateOffset, (int)RAM.SIZE_GX_TMEM).CopyTo(new Span<byte>(RAM.GX_TMEM, (int)RAM.SIZE_GX_TMEM));
            RenderStateRevision++;
            TextureStateRevision++;
            TextureSourceRevision++;
            data.AsSpan(ColorStateOffset, (int)RAM.SIZE_EFB_PLANE).CopyTo(new Span<byte>(RAM.EFB_COLOR, RAM.SIZE_EFB_PLANE));
            data.AsSpan(DepthStateOffset, (int)RAM.SIZE_EFB_PLANE).CopyTo(new Span<byte>(RAM.EFB_DEPTH, RAM.SIZE_EFB_PLANE));
            data.AsSpan(TevStateOffset, 64).CopyTo(MemoryMarshal.AsBytes(RAM.GX_TEV_REGS.AsSpan()));
            LastError = string.Empty;
            WriteControl((ushort)RAM.HW_REGS[CONTROL]);
        }
    }
}
