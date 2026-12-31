using System;
using System.IO;
using Vortice.Vulkan;

namespace PX86
{
    // The files the renderers keep the driver's compiled pipelines in:
    // pipelines-<vendor>-<device>-<driver>-<cache id>.bin, in each console's folder.
    public static class PipelineCacheFile
    {
        private const int GpuNameLength = 28; // "pipelines-", vendor and device

        // Before the file is read: what no run reads again goes -- this GPU's files from other
        // drivers, and copies whose save never finished. The newest list of pipelines to build
        // (.draw) suits any driver, and moves to the current one.
        public static void Clean(string path)
        {
            string current = Path.GetFileNameWithoutExtension(path);
            string folder = Path.GetDirectoryName(path)!;
            if (current.Length <= GpuNameLength || !Directory.Exists(folder)) return;
            try
            {
                string[] files = Directory.GetFiles(folder, current[..GpuNameLength] + "*");
                Array.Sort(files, (a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
                string list = Path.ChangeExtension(path, ".draw");
                foreach (string file in files)
                {
                    if (Path.GetFileNameWithoutExtension(file) == current) continue;
                    if (file.EndsWith(".draw", StringComparison.OrdinalIgnoreCase) && !File.Exists(list)) File.Move(file, list);
                    else Delete(file);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        // For a console whose pipelines are all built at once: opened before the first and closed after the last.
        // Not every driver keeps them by itself.
        public static unsafe VkPipelineCache Open(VkInstanceApi instance, VkPhysicalDevice device, VkDeviceApi api, string console, out string path, out nuint size)
        {
            var properties = instance.vkGetPhysicalDeviceProperties(device);
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PX86", "Pipelines", console,
                $"pipelines-{properties.vendorID:X8}-{properties.deviceID:X8}-{properties.driverVersion:X8}-{Convert.ToHexString(new ReadOnlySpan<byte>(properties.pipelineCacheUUID, 16))}.bin");
            Clean(path);
            byte[] saved = [];
            try { if (File.Exists(path)) saved = File.ReadAllBytes(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            size = (nuint)saved.Length;
            VkPipelineCache cache;
            fixed (byte* data = saved)
            {
                var info = new VkPipelineCacheCreateInfo { initialDataSize = size, pInitialData = data };
                if (api.vkCreatePipelineCache(in info, out cache) == VkResult.Success) return cache;
            }
            size = 0;
            return api.vkCreatePipelineCache(new VkPipelineCacheCreateInfo(), out cache) == VkResult.Success ? cache : VkPipelineCache.Null;
        }

        // At the size it was opened with, no pipeline was missing.
        public static unsafe void Close(VkDeviceApi api, VkPipelineCache cache, string path, nuint opened)
        {
            if (cache == VkPipelineCache.Null) return;
            nuint size = 0;
            if (api.vkGetPipelineCacheData(cache, &size, null) == VkResult.Success && size != 0 && size != opened)
            {
                byte[] built = new byte[(int)size];
                fixed (byte* data = built)
                    if (api.vkGetPipelineCacheData(cache, &size, data) == VkResult.Success) Save(path, built.AsSpan(0, (int)size));
            }
            api.vkDestroyPipelineCache(cache);
        }

        // A cache that cannot be written only costs the build again next time.
        public static void Save(string path, ReadOnlySpan<byte> data)
        {
            string temporary = path + "." + Environment.ProcessId + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var file = File.OpenHandle(temporary, FileMode.Create, FileAccess.Write))
                    RandomAccess.Write(file, data, 0);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Delete(temporary); }
        }

        // One in use stays: whoever comes after deletes it.
        public static void Delete(string path)
        {
            try { File.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
