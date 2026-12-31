using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PX86
{
    public static partial class ShaderCompiler
    {
        private const uint TargetVersion = (1u << 22) | (3u << 12); // Vulkan 1.3
        // Raise with every new shaderc library or target: cached shaders with another stamp are built again.
        private const uint CompilerStamp = 1;

        private static IEnumerable<string> Candidates()
        {
            const string File = "shaderc_shared.dll";
            yield return Path.Combine(ProgramFolder.Files, File);
            yield return Path.Combine(ProgramFolder.Files, "runtimes", "win-x64", "native", File);
            var sdks = new List<string?>
            {
                Environment.GetEnvironmentVariable("VULKAN_SDK"),
                Environment.GetEnvironmentVariable("VULKAN_SDK", EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable("VULKAN_SDK", EnvironmentVariableTarget.Machine)
            };
            foreach (string root in new[]
            {
                @"C:\VulkanSDK",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VulkanSDK"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "VulkanSDK")
            })
            {
                try
                {
                    if (Directory.Exists(root))
                        sdks.AddRange(Directory.GetDirectories(root).OrderByDescending(static sdk => sdk, StringComparer.OrdinalIgnoreCase));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            foreach (string? sdk in sdks)
                if (!string.IsNullOrWhiteSpace(sdk))
                    yield return Path.Combine(sdk, "Bin", File);
            yield return File;
        }
    }
}
