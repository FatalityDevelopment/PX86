using System;
using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace PX86
{
    public static class VulkanSurface
    {
        public const string Extension = "VK_KHR_win32_surface";
        public const VkFormat Format = VkFormat.B8G8R8A8Unorm;
        public const VkCompositeAlphaFlagsKHR Alpha = VkCompositeAlphaFlagsKHR.Opaque;

        public static VkResult Create(VkInstanceApi api, IntPtr window, out VkSurfaceKHR surface)
        {
            var info = new VkWin32SurfaceCreateInfoKHR
            {
                hinstance = GetModuleHandle(null),
                hwnd = window,
            };
            return api.vkCreateWin32SurfaceKHR(in info, out surface);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? moduleName);
    }
}
