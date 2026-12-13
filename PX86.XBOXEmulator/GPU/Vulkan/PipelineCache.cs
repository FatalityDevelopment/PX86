using System.Buffers.Binary;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        // The same vendor/device/driver/UUID cache convention used by GX.
        // All I/O and pipeline creation happen during initialization only.
        private const int MaxKelvinPipelineCacheBytes = 256 * 1024 * 1024;
        private int InitializeKelvinPipelineCache(out string path, out byte[] initialCache)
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
            initialCache = Array.Empty<byte>();
            try
            {
                var file = new FileInfo(path);
                if (file.Exists && file.Length >= 32 && file.Length <= MaxKelvinPipelineCacheBytes)
                    initialCache = File.ReadAllBytes(file.FullName);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (initialCache.Length < 32 || !initialCache.AsSpan(0, 32).SequenceEqual(header))
                initialCache = Array.Empty<byte>();
            VkResult result;
            fixed (byte* data = initialCache)
            {
                var info = new VkPipelineCacheCreateInfo { initialDataSize = (nuint)initialCache.Length, pInitialData = data };
                result = api.vkCreatePipelineCache(in info, out kelvinPipelineCache);
            }
            if (result != VkResult.Success && result != VkResult.ErrorDeviceLost && initialCache.Length != 0)
            {
                initialCache = Array.Empty<byte>();
                result = api.vkCreatePipelineCache(new VkPipelineCacheCreateInfo(), out kelvinPipelineCache);
            }
            if (result != VkResult.Success)
            { ErrorContext = $"Kelvin pipeline cache: {result}."; return -2; }
            return 0;
        }

        private void SaveKelvinPipelineCache(string path, byte[] initialCache)
        {
            // Persist immediately after successful pipeline initialization,
            // not on Stop. No runtime shader or pipeline creation is permitted.
            nuint size = 0;
            if (api.vkGetPipelineCacheData(kelvinPipelineCache, &size, null) != VkResult.Success ||
                size < 32 || size > MaxKelvinPipelineCacheBytes) return;
            byte[] cache = new byte[(int)size];
            fixed (byte* data = cache)
                if (api.vkGetPipelineCacheData(kelvinPipelineCache, &size, data) != VkResult.Success) return;
            if (size < 32 || size > (nuint)cache.Length || cache.AsSpan(0, (int)size).SequenceEqual(initialCache)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temporary = path + "." + Environment.ProcessId + ".tmp";
                File.WriteAllBytes(temporary, cache.AsSpan(0, (int)size));
                File.Move(temporary, path, overwrite: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
