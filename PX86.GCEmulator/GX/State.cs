using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // Serialize VI scanout data; Vulkan handles are recreated on load.
        public const int SavedStateSize = 16 + NativeWidth * NativeHeight * 2;

        public byte[] DumpState()
        {
            lock (renderSync)
            {
                // Rows still awaiting a deferred copy land in pendingWords first.
                int resolved = ResolvePendingCopy();
                if (resolved < 0) throw new InvalidOperationException("GX copy resolution failed: " + ErrorContext);
                byte[] data = new byte[SavedStateSize];
                BinaryPrimitives.WriteInt32LittleEndian(data, pendingWidth);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), pendingHeight);
                data[8] = assembledInterlaced ? (byte)1 : (byte)0;
                data[9] = frameQueued ? (byte)1 : (byte)0;
                MemoryMarshal.AsBytes(pendingWords.AsSpan()).CopyTo(data.AsSpan(16));
                return data;
            }
        }

        public bool ValidateState(ReadOnlySpan<byte> data)
        {
            if (data.Length != SavedStateSize || data[8] > 1 || data[9] > 1)
                return false;
            int imageWidth = BinaryPrimitives.ReadInt32LittleEndian(data);
            int imageHeight = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
            if (imageWidth < 0 || imageWidth > NativeWidth || (imageWidth & 1) != 0 ||
                imageHeight < 0 || imageHeight > NativeHeight ||
                (imageWidth == 0) != (imageHeight == 0))
                return false;
            return true;
        }

        public void LoadState(byte[] data)
        {
            if (!ValidateState(data))
                throw new InvalidDataException("Invalid GameCube VI scanout state.");
            lock (renderSync)
            {
                pendingWidth = BinaryPrimitives.ReadInt32LittleEndian(data);
                pendingHeight = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
                assembledInterlaced = data[8] != 0;
                data.AsSpan(16).CopyTo(MemoryMarshal.AsBytes(pendingWords.AsSpan()));
                presentRegions.Clear();
                if (pendingHeight != 0) displayHeight = pendingHeight;
                // Redraw the restored field independently of the next guest field.
                frameQueued = pendingWidth != 0 && pendingHeight != 0;
            }
        }
    }
}
