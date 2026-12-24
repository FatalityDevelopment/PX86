using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        // The same vendor/device/driver/UUID cache convention used by GX.
        // All I/O and pipeline creation happen during initialization only.
        private const int MaxKelvinPipelineCacheBytes = 256 * 1024 * 1024;
        private int InitializeKelvinPipelineCache(out string path, out nuint initialSize)
        {
            var properties = instanceApi.vkGetPhysicalDeviceProperties(physicalDevice);
            Span<byte> header = stackalloc byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 32);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(header[8..], properties.vendorID);
            BinaryPrimitives.WriteUInt32LittleEndian(header[12..], properties.deviceID);
            new ReadOnlySpan<byte>(properties.pipelineCacheUUID, 16).CopyTo(header[16..]);
            string key = $"{properties.vendorID:X8}-{properties.deviceID:X8}-{properties.driverVersion:X8}-" +
                Convert.ToHexString(header[16..]);
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "XboxEmulator", "Vulkan", "pipelines-" + key + ".bin");
            initialSize = 0;
            PipelineCacheFile.Clean(path);
            // Native memory: every launch reads the file, and a managed copy would stay in the
            // heap while the game runs.
            byte* data = null;
            try
            {
                using var file = File.OpenHandle(path);
                long length = RandomAccess.GetLength(file);
                if (length >= 32 && length <= MaxKelvinPipelineCacheBytes)
                {
                    data = (byte*)NativeMemory.Alloc((nuint)length);
                    int read = 0;
                    while (read < length)
                    {
                        int count = RandomAccess.Read(file, new Span<byte>(data + read, (int)length - read), read);
                        if (count <= 0) break;
                        read += count;
                    }
                    if (read == length && new ReadOnlySpan<byte>(data, 32).SequenceEqual(header)) initialSize = (nuint)length;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var info = new VkPipelineCacheCreateInfo { initialDataSize = initialSize, pInitialData = initialSize != 0 ? data : null };
            VkResult result = api.vkCreatePipelineCache(in info, out kelvinPipelineCache);
            NativeMemory.Free(data);
            if (result != VkResult.Success && result != VkResult.ErrorDeviceLost && initialSize != 0)
            {
                initialSize = 0;
                result = api.vkCreatePipelineCache(new VkPipelineCacheCreateInfo(), out kelvinPipelineCache);
            }
            if (result != VkResult.Success)
            { ErrorContext = $"Kelvin pipeline cache: {result}."; return -2; }
            return 0;
        }

        private void SaveKelvinPipelineCache(string path, nuint initialSize)
        {
            // Persist immediately after successful pipeline initialization,
            // not on Stop. No runtime shader or pipeline creation is permitted.
            nuint size = 0;
            if (api.vkGetPipelineCacheData(kelvinPipelineCache, &size, null) != VkResult.Success) return;
            // A cache only grows: at the size it was loaded with, no pipeline was missing.
            if (size == initialSize) return;
            // Every pipeline is built here, so one was missing because the shaders changed. The
            // old ones cannot be taken out of the cache: the next start makes a new file.
            if (initialSize != 0) { PipelineCacheFile.Delete(path); return; }
            if (size < 32 || size > MaxKelvinPipelineCacheBytes) return;
            byte[] cache = new byte[(int)size];
            fixed (byte* data = cache)
                if (api.vkGetPipelineCacheData(kelvinPipelineCache, &size, data) != VkResult.Success) return;
            if (size < 32 || size > (nuint)cache.Length) return;
            PipelineCacheFile.Save(path, cache.AsSpan(0, (int)size));
        }
    }
}
