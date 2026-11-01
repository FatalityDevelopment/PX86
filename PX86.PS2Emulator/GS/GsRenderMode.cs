using System;

namespace PX86.PS2Emulator.GS
{
    // Vulkan is the only GS renderer supported by PX86.
    public enum GsRenderMode
    {
        Vulkan
    }

    public static class GsRenderModeExtensions
    {
        public static GsRenderMode ParseGsRenderMode(string value, GsRenderMode defaultMode)
        {
            if (string.IsNullOrWhiteSpace(value))
                return GsRenderMode.Vulkan;

            switch (value.Trim().ToLowerInvariant())
            {
                case "vk":
                case "vulkan":
                    return GsRenderMode.Vulkan;

                default:
                    throw new NotSupportedException($"GS renderer '{value}' is unavailable. PX86 supports Vulkan only.");
            }
        }
    }
}
