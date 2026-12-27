using System;
using System.IO;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.GS
{
    internal partial class PS2Vulkan
    {
        // Load-owned backing for an in-flight GPU download; no host pointer is serialized.
        private byte[] savedDownloadBacking;

        internal void WaitForStateBoundary()
        {
            FinishDownloads();
            SyncFront();
            downloadCounted = false;
            vkRenderer?.WaitForGpuJobsIdle();
            vkRenderer?.WaitForDownload();
        }

        private unsafe byte[] DumpRuntimeState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            video.WriteState(writer);
            writer.Write(csrFieldBit);
            writer.Write(signalPending);
            writer.Write(stallSigId);
            writer.Write(stallSigMask);
            writer.Write(gsFinishPending);
            writer.Write(gsFinishFired);
            writer.Write(pendingVulkanVblankPresent);
            writer.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref pendingVulkanDisplay, 1)));
            writer.Write(frameDirty);
            writer.Write(displaySelectionDirty);
            writer.Write(usesDisplayFlipBoundaries);
            writer.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref primitiveStream, 1)));
            writer.Write(trxReadX);
            writer.Write(trxReadY);
            writer.Write(trxReadBitBuf);
            writer.Write(trxReadBitCount);
            writer.Write(trxReadActive);
            byte downloadKind = trxDownloadStream != null ? (byte)1 : trxDownloadImage != null ? (byte)2 : (byte)0;
            writer.Write(downloadKind);
            writer.Write(trxDownloadWords);
            writer.Write(trxDownloadPos);
            writer.Write(trxDownloadImageWidth);
            if (downloadKind != 0)
                writer.Write(new ReadOnlySpan<byte>(downloadKind == 1 ? trxDownloadStream : trxDownloadImage,
                    checked((int)trxDownloadWords * sizeof(uint))));
            return stream.ToArray();
        }

        private unsafe void LoadRuntimeState(byte[] data)
        {
            int size = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(data.Length - 4));
            using var stream = new MemoryStream(data, data.Length - 4 - size, size, false);
            using var reader = new BinaryReader(stream);
            video.ReadState(reader);
            csrFieldBit = reader.ReadInt32();
            signalPending = reader.ReadBoolean();
            stallSigId = reader.ReadUInt32();
            stallSigMask = reader.ReadUInt32();
            gsFinishPending = reader.ReadBoolean();
            gsFinishFired = reader.ReadBoolean();
            pendingVulkanVblankPresent = reader.ReadBoolean();
            stream.ReadExactly(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref pendingVulkanDisplay, 1)));
            frameDirty = reader.ReadBoolean();
            displaySelectionDirty = reader.ReadBoolean();
            usesDisplayFlipBoundaries = reader.ReadBoolean();
            stream.ReadExactly(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref primitiveStream, 1)));
            primitiveStream.restartHostIndexedCarry = true;
            trxReadX = reader.ReadUInt32();
            trxReadY = reader.ReadUInt32();
            trxReadBitBuf = reader.ReadUInt64();
            trxReadBitCount = reader.ReadInt32();
            trxReadActive = reader.ReadBoolean();
            byte downloadKind = reader.ReadByte();
            trxDownloadWords = reader.ReadUInt32();
            trxDownloadPos = reader.ReadUInt32();
            trxDownloadImageWidth = reader.ReadUInt32();
            trxDownloadStream = null;
            trxDownloadImage = null;
            savedDownloadBacking = null;
            if (downloadKind != 0)
            {
                savedDownloadBacking = GC.AllocateUninitializedArray<byte>(checked((int)trxDownloadWords * sizeof(uint)), pinned: true);
                stream.ReadExactly(savedDownloadBacking);
                fixed (byte* buffer = savedDownloadBacking)
                {
                    if (downloadKind == 1) trxDownloadStream = (uint*)buffer;
                    else trxDownloadImage = (uint*)buffer;
                }
            }
        }
    }
}
