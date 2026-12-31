using System.Diagnostics;
using System.Threading;
using Vortice.Vulkan;

namespace PX86
{
    // The driver's own waits put the thread to sleep.
    public static unsafe class GraphicsWait
    {
        public static VkResult Fence(VkDeviceApi api, VkFence fence)
        {
            VkResult result;
            while ((result = api.vkGetFenceStatus(fence)) == VkResult.NotReady)
                Thread.SpinWait(8);
            return result;
        }

        public static VkResult Semaphore(VkDeviceApi api, VkSemaphore semaphore, ulong value)
        {
            ulong reached;
            VkResult result;
            while ((result = api.vkGetSemaphoreCounterValue(semaphore, &reached)) == VkResult.Success && reached < value)
                Thread.SpinWait(8);
            return result;
        }

        public static VkResult Semaphore(VkDeviceApi api, VkSemaphore semaphore, ulong value, int milliseconds)
        {
            long end = Stopwatch.GetTimestamp() + Stopwatch.Frequency * milliseconds / 1000;
            ulong reached;
            VkResult result;
            while ((result = api.vkGetSemaphoreCounterValue(semaphore, &reached)) == VkResult.Success && reached < value)
            {
                if (Stopwatch.GetTimestamp() >= end) return VkResult.Timeout;
                Thread.SpinWait(8);
            }
            return result;
        }

        public static VkResult Image(VkDeviceApi api, VkSwapchainKHR swapchain, VkSemaphore semaphore, int milliseconds, out uint image)
        {
            long end = Stopwatch.GetTimestamp() + Stopwatch.Frequency * milliseconds / 1000;
            VkResult result;
            while ((result = api.vkAcquireNextImageKHR(swapchain, 0, semaphore, VkFence.Null, out image)) is VkResult.NotReady or VkResult.Timeout &&
                Stopwatch.GetTimestamp() < end)
                Thread.SpinWait(64);
            return result;
        }
    }
}
