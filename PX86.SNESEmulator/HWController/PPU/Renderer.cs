using System;
using System.Collections.Generic;
using System.Threading;
using System.Diagnostics;
using PX86.SNESEmulator.Memory;
using MainCPU = PX86.SNESEmulator.SCPU.SCPU;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.SNESEmulator.HWController
{
    // PPU timing, native-resolution rendering and Vulkan presentation belong here.
    public sealed unsafe partial class PPUVulkan : IDisposable
    {
        private readonly PX86.VulkanCapture gameplayCapture = new();
        private const int FrameCount = 2;
        private const int NativeWidth = 512;
        private const int NativeHeight = 239;
        private const int ScanlineCycles = 1364;
        public const int ScanlineCyclesTotal = ScanlineCycles;
        public const int ScanlinesTotal = ScanlinesPerFrame;
        private const int ScanlinesPerFrame = 262;
        private const int HDMAStartCycles = 1104;
        private const int VisibleLines = 224;
        private const int OverscanLines = 239;
        public const long FrameCycles = (long)ScanlineCycles * ScanlinesPerFrame;
        public long NominalFrameCycles => (long)ScanlineCycles * bus.cartridge.Scanlines;

        private readonly Bus bus;
        private readonly MainCPU cpu;
        private readonly AutoResetEvent frameSignal = new(false);
        private readonly object renderSync = new();
        private readonly ManualResetEventSlim readySignal = new(false);
        private Thread renderThread = null!;
        private volatile bool renderRunning;
        private int frameQueued;
        private bool stopped;
        private bool advancing;
        public ulong VBlankStartCount;
        private int renderError;
        public int Result => Volatile.Read(ref renderError);
        private long videoCount;
        private long lineStart;
        private long nextLine;
        private int frameLines;
        private bool frameInterlace;
        private long nextHDMA;

        private long lastIRQTimestamp;
        private int scanline;
        private long joypadEndCount;
        private long nextJoypadClock;
        private int joypadBits;
        private long nextRefresh;
        private bool field;
        private readonly byte[] lineColorState = new byte[NativeHeight * 4];
        private readonly byte[] lineBGState = new byte[NativeHeight * 20];
        private readonly byte[] lineWindowState = new byte[NativeHeight * 16];
        private readonly byte[] lineExtraState = new byte[NativeHeight * 24];
        public string ErrorContext = string.Empty;

        private readonly GraphicsSystem graphics;
        private readonly PPU ppu;
        private VkInstance instance;
        private VkInstanceApi instanceApi = null!;
        private VkPhysicalDevice physicalDevice;
        private VkSurfaceKHR surface;
        private VkDevice device;
        private VkDeviceApi api = null!;
        private VkQueue queue;
        private uint queueFamily;
        private VkSwapchainKHR swapchain;
        private VkImage[] images = Array.Empty<VkImage>();
        private VkSemaphore[] presentSemaphores = Array.Empty<VkSemaphore>();
        private readonly VkCommandPool[] commandPools = new VkCommandPool[FrameCount];
        private readonly VkCommandBuffer[] commands = new VkCommandBuffer[FrameCount];
        private readonly VkSemaphore[] acquireSemaphores = new VkSemaphore[FrameCount];
        private VkSemaphore timeline;
        private ulong submittedFrames;
        private int width;
        private int height;
        private volatile bool dirty;
        // The window has no surface to present to. Frames go undrawn until it is resized.
        private bool minimized;
        // Presentation size is independent of emulated video resolution.
        private int graphicsMode;
        private int outputHalfScale;

        public void SetGraphicsMode(string? value)
        {
            int mode = value switch
            {
                "Bilinear" or "Smooth" => 1,
                "Sharp Bilinear" => 2,
                "Bicubic (Mitchell)" => 3,
                "Bicubic (Catmull-Rom)" => 4,
                "Lanczos 2" => 5,
                "Lanczos 3" => 6,
                "Edge-Aware" => 7,
                "Adaptive Sharpen" => 8,
                _ => 0
            };
            Volatile.Write(ref graphicsMode, mode);
        }

        public void SetOutputSize(string? value)
        {
            int halfScale = 0;
            if (!string.IsNullOrEmpty(value) && value != "Fit to Window")
            {
                halfScale = 2;
                int start = value.LastIndexOf('(');
                int end = value.LastIndexOf('x');
                if (start >= 0 && end > start)
                {
                    if (float.TryParse(value.AsSpan(start + 1, end - start - 1),
                        System.Globalization.NumberStyles.AllowDecimalPoint,
                        System.Globalization.CultureInfo.InvariantCulture, out float factor) &&
                        factor >= 1f && factor <= 40f && factor * 2 == (int)(factor * 2))
                        halfScale = (int)(factor * 2);
                    else
                        halfScale = 0;
                }
            }
            Volatile.Write(ref outputHalfScale, halfScale);
        }



        public PPUVulkan(GraphicsSystem graphics, PPU ppu, Bus bus, MainCPU cpu)
        {
            this.graphics = graphics;
            this.ppu = ppu;
            this.bus = bus;
            this.cpu = cpu;
        }

        public int Init()
        {
            if (graphics == null || ppu == null)
                return -2;

            renderRunning = true;
            renderThread = new Thread(RenderLoop)
            {
                Name = "SNES Vulkan",
                IsBackground = true
            };
            renderThread.Start();
            readySignal.Wait();
            return Volatile.Read(ref renderError);
        }

        private int InitializeVulkan()
        {
            if (vkInitialize() != VkResult.Success)
            {
                ErrorContext = "Vulkan loader initialization failed.";
                return -2;
            }

            int result = CreateInstance();
            if (result < 0)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = "Vulkan instance creation failed.";
                return result;
            }

            result = CreateDevice();
            if (result < 0)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = "Vulkan device creation failed.";
                return result;
            }

            result = CreateFrames();
            if (result < 0)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = "Vulkan frame synchronization initialization failed.";
                return result;
            }

            result = InitializeGPU();
            if (result < 0 && ErrorContext.Length == 0)
                ErrorContext = "Vulkan GPU pipeline initialization failed.";

            return result;
        }

        // All backends initialize against the same host window. Only the
        // running console may acquire its presentation swapchain.
        public int Activate()
        {
            lock (renderSync)
            {
                if (device == VkDevice.Null)
                {
                    ErrorContext = "SNES Vulkan device has not been initialized.";
                    return -2;
                }

                if (swapchain == VkSwapchainKHR.Null)
                {
                    int result = CreateSwapchain();
                    if (result < 0)
                    {
                        ErrorContext = "SNES Vulkan swapchain creation failed.";
                        return result;
                    }
                }

                stopped = false;
                if (minimized) dirty = true;
                return 0;
            }
        }

        // The initialized GPU and render thread persist across game sessions.
        // Clear pending snapshots so old graphics cannot appear after Start().
        public void Stop()
        {
            bus.SynchronizeVideo = null;
            lock (renderSync)
            {
                stopped = true;
                Interlocked.Exchange(ref frameQueued, 0);
                lock (gpuSnapshotLock)
                {
                    Array.Clear(gpuSnapshot);
                    Array.Clear(gpuUpload);
                    gpuSnapshotNew = false;
                }

                Array.Clear(lineColorState);
                Array.Clear(lineBGState);
                Array.Clear(lineWindowState);
                Array.Clear(lineExtraState);
                Array.Clear(lineMemoryState);
                Array.Clear(lineVRAMState);
                vramCopyCount = 0;
                videoCount = 0;
                lineStart = nextLine = 0;
                nextHDMA = 0;

                lastIRQTimestamp = -1;
                scanline = 0;
                VBlankStartCount = 0;
                joypadEndCount = 0;
                field = false;

                // Release the shared window before another console starts.
                if (device != VkDevice.Null)
                {
                    api.vkDeviceWaitIdle();
                    DestroySwapchain();
                }
            }
        }

        public int Reset()
        {
            bus.SynchronizeVideo = null;
            lock (renderSync)
            {
                stopped = false;
                Interlocked.Exchange(ref frameQueued, 0);
                Array.Clear(lineColorState);
                Array.Clear(lineBGState);
                Array.Clear(lineWindowState);
                Array.Clear(lineExtraState);
                Array.Clear(lineMemoryState);
                Array.Clear(lineVRAMState);
                vramCopyCount = 0;
                lock (gpuSnapshotLock)
                {
                    Array.Clear(gpuSnapshot);
                    Array.Clear(gpuUpload);
                    gpuSnapshotNew = false;
                }
            }

            ErrorContext = string.Empty;
            ppu.PAL = bus.cartridge.PAL;
            videoCount = cpu.runState->Count;
            lineStart = videoCount;
            scanline = 0;
            frameLines = bus.cartridge.Scanlines;
            frameInterlace = false;
            field = false;
            nextLine = lineStart + ScanlineCycles;
            nextHDMA = lineStart + HDMAStartCycles;
            nextRefresh = lineStart + 538;
            lastIRQTimestamp = -1;
            nextJoypadClock = long.MaxValue;
            VBlankStartCount = 0;
            joypadEndCount = 0;
            Interlocked.Exchange(ref frameQueued, 0);
            int result = bus.dmac.InitializeHDMA(cpu);
            if (result == 0)
                RecordLineColor(scanline);
            bus.SynchronizeVideo = () => Advance(0);
            return result;
        }

        private static readonly int[] SpriteSmallWidth = { 8, 8, 8, 16, 16, 32, 16, 16 };
        private static readonly int[] SpriteSmallHeight = { 8, 8, 8, 16, 16, 32, 32, 32 };
        private static readonly int[] SpriteLargeWidth = { 16, 32, 64, 32, 64, 64, 32, 32 };
        private static readonly int[] SpriteLargeHeight = { 16, 32, 64, 32, 64, 64, 64, 32 };

        private void EvaluateSpriteOverflow(int line)
        {
            if ((uint)line >= NativeHeight || (ppu.Registers[0] & 0x80) != 0)
                return;

            int size = (ppu.Registers[1] >> 5) & 7;
            int start = ppu.FirstSprite;
            int sprites = 0;
            int tiles = 0;
            Span<int> selected = stackalloc int[32];

            for (int order = 0; order < 128; order++)
            {
                int i = (start + order) & 127;
                int address = i * 4;
                int flags = RAM.OAM[0x200 + (i >> 2)] >> ((i & 3) * 2) & 3;
                int x = RAM.OAM[address] | ((flags & 1) << 8);
                if (x >= 256)
                    x -= 512;

                int w = (flags & 2) != 0 ? SpriteLargeWidth[size] : SpriteSmallWidth[size];
                int h = (flags & 2) != 0 ? SpriteLargeHeight[size] : SpriteSmallHeight[size];
                if ((ppu.Registers[0x33] & 2) != 0) h >>= 1;
                if (((line - RAM.OAM[address + 1]) & 255) >= h || (x <= -w || x >= 256) && x != -256)
                    continue;

                if (sprites == 32)
                {
                    ppu.SetSpriteOverflow(0x40);
                    break;
                }

                selected[sprites++] = i;
            }

            // Tile fetching runs after range evaluation, so both flags can latch.
            for (int order = sprites - 1; order >= 0; order--)
            {
                int i = selected[order];
                int flags = RAM.OAM[0x200 + (i >> 2)] >> ((i & 3) * 2) & 3;
                int x = RAM.OAM[i * 4] | ((flags & 1) << 8);
                if (x >= 256) x -= 512;
                int w = (flags & 2) != 0 ? SpriteLargeWidth[size] : SpriteSmallWidth[size];
                for (int tile = 0; tile < w / 8; tile++)
                {
                    int left = x + tile * 8;
                    if ((left <= -8 || left >= 256) && x != -256)
                        continue;
                    if (++tiles > 34)
                    {
                        ppu.SetSpriteOverflow(0x80);
                        return;
                    }
                }
            }
        }

        private void StoreLineMemory(int line, ReadOnlySpan<byte> vram, ReadOnlySpan<byte> cgram, ReadOnlySpan<byte> oam)
        {
            int memory = line * LineMemoryStride;
            cgram.CopyTo(lineMemoryState.AsSpan(memory));
            oam.CopyTo(lineMemoryState.AsSpan(memory + 512));

            if (line == 0)
                vramCopyCount = 0;
            else if (vram.SequenceEqual(vramCopies.AsSpan(lineVRAMState[line - 1] * VRAMBytes, VRAMBytes)))
            {
                lineVRAMState[line] = lineVRAMState[line - 1];
                return;
            }

            vram.CopyTo(vramCopies.AsSpan(vramCopyCount * VRAMBytes));
            lineVRAMState[line] = vramCopyCount++;
        }

        private void RecordLineColor(int line)
        {
            if ((uint)line >= NativeHeight)
                return;

            // Keep each row's memory with its registers. VBlank uploads and
            // raster palette changes must not rewrite already displayed rows.
            StoreLineMemory(line, new ReadOnlySpan<byte>(RAM.VRAM, VRAMBytes), new ReadOnlySpan<byte>(RAM.CGRAM, 512), new ReadOnlySpan<byte>(RAM.OAM, 544));

            int offset = line * 4;
            lineColorState[offset] = ppu.Registers[0x30];
            lineColorState[offset + 1] = ppu.Registers[0x31];
            lineColorState[offset + 2] = (byte)ppu.FixedColor;
            lineColorState[offset + 3] = (byte)(ppu.FixedColor >> 8);

            // Preserve the register state at each scanline instead of using
            // the post-VBlank state for every line of the completed frame.
            // HDMA can change screen masks and scroll registers each line.
            int bg = line * 20;
            lineBGState[bg] = ppu.Registers[5];
            lineBGState[bg + 1] = ppu.Registers[0x2C];
            lineBGState[bg + 2] = ppu.Registers[0x2D];
            lineBGState[bg + 3] = ppu.Registers[0x33];
            for (int layer = 0; layer < 4; layer++)
            {
                int entry = bg + 4 + layer * 4;
                ushort x = ppu.BGScrollX[layer];
                ushort y = ppu.BGScrollY[layer];
                lineBGState[entry] = (byte)x;
                lineBGState[entry + 1] = (byte)(x >> 8);
                lineBGState[entry + 2] = (byte)y;
                lineBGState[entry + 3] = (byte)(y >> 8);
            }

            int window = line * 16;
            lineWindowState[window] = ppu.Registers[0];
            lineWindowState[window + 1] = ppu.Registers[6];
            for (int register = 0x23; register <= 0x2B; register++)
                lineWindowState[window + 2 + register - 0x23] = ppu.Registers[register];

            lineWindowState[window + 11] = ppu.Registers[0x2E];
            lineWindowState[window + 12] = ppu.Registers[0x2F];
            lineWindowState[window + 13] = ppu.Registers[1];
            lineWindowState[window + 14] = (byte)ppu.FirstSprite;
            lineWindowState[window + 15] = ppu.Registers[3];

            int extra = line * 24;
            for (int register = 7; register <= 12; register++)
                lineExtraState[extra + register - 7] = ppu.Registers[register];

            for (int component = 0; component < 6; component++)
            {
                ushort matrix = ppu.Mode7Matrix[component];
                lineExtraState[extra + 6 + component * 2] = (byte)matrix;
                lineExtraState[extra + 7 + component * 2] = (byte)(matrix >> 8);
            }

            lineExtraState[extra + 18] = (byte)ppu.Mode7ScrollX;
            lineExtraState[extra + 19] = (byte)(ppu.Mode7ScrollX >> 8);
            lineExtraState[extra + 20] = (byte)ppu.Mode7ScrollY;
            lineExtraState[extra + 21] = (byte)(ppu.Mode7ScrollY >> 8);
            lineExtraState[extra + 22] = ppu.Registers[0x1A];
            lineExtraState[extra + 23] = ppu.Registers[0x33];
        }

        // Called by the emulator loop after each S-CPU execution slice.
        // All video timing and hardware events are handled here.
        public int Advance(long cycles)
        {
            if (advancing) return 0;
            advancing = true;
            try { return AdvanceCore(); }
            finally { advancing = false; }
        }

        private int LineClocks()
        {
            if (!bus.cartridge.PAL && !frameInterlace && field && scanline == 240) return 1360;
            if (bus.cartridge.PAL && frameInterlace && field && scanline == 311) return 1368;
            return ScanlineCycles;
        }

        private int HorizontalDot()
        {
            int clock = (int)(videoCount - lineStart);
            if (LineClocks() != 1360)
                clock -= (clock > 1292 ? 2 : 0) + (clock > 1310 ? 2 : 0);
            return clock >> 2;
        }

        private long IRQEdge()
        {
            int mode = bus.cpuio.NMITIMEN & 0x30;
            if (mode == 0 || ((mode & 0x20) != 0 && scanline != bus.cpuio.VTIME))
                return long.MaxValue;
            int h = (mode & 0x10) != 0 ? bus.cpuio.HTIME : 0;
            if (h > 339) return long.MaxValue;
            int clocks = h * 4;
            if (LineClocks() != 1360) clocks += (h > 323 ? 2 : 0) + (h > 327 ? 2 : 0);
            long edge = lineStart + clocks;
            return edge < videoCount || edge == lastIRQTimestamp ? long.MaxValue : edge;
        }

        private int AdvanceCore()
        {
            int failure = Volatile.Read(ref renderError);
            if (failure < 0) return failure;
            while (true)
            {
                long irq = IRQEdge();
                long edge = Math.Min(Math.Min(nextLine, nextHDMA), Math.Min(nextRefresh, irq));
                if (bus.cpuio.JoyBusy) edge = Math.Min(edge, nextJoypadClock);
                if (edge > cpu.runState->Count) break;
                videoCount = edge;
                if (edge == irq)
                {
                    lastIRQTimestamp = edge;
                    bus.cpuio.TIMEUP = 0x80;
                    cpu.runState->IRQ = true;
                    continue;
                }
                if (edge == nextRefresh)
                {
                    nextRefresh = long.MaxValue;
                    cpu.runState->Count += 40;
                    continue;
                }
                if (bus.cpuio.JoyBusy && edge == nextJoypadClock)
                {
                    if (joypadBits < 0)
                    {
                        bus.controllers.BeginAutoRead();
                        joypadBits = 0;
                        nextJoypadClock += 128;
                    }
                    else if (joypadBits < 16)
                    {
                        if (joypadBits == 0) bus.controllers.Write4016(0);
                        bus.controllers.ClockAutoRead();
                        joypadBits++;
                        nextJoypadClock = joypadBits == 16 ? joypadEndCount : nextJoypadClock + 256;
                    }
                    else
                    {
                        bus.cpuio.JoyBusy = false;
                        nextJoypadClock = long.MaxValue;
                    }
                    continue;
                }
                if (edge == nextHDMA)
                {
                    nextHDMA = long.MaxValue;
                    if (scanline < (ppu.Overscan ? OverscanLines : VisibleLines))
                    {
                        int result = bus.dmac.RunHDMALine(cpu);
                        if (result < 0) { ErrorContext = bus.dmac.ErrorContext; return result; }
                    }
                    EvaluateSpriteOverflow(scanline);
                    // The blank scanline zero prepares displayed row zero.
                    RecordLineColor(scanline);
                    continue;
                }

                lineStart = nextLine;
                scanline++;
                if (scanline == 128)
                {
                    frameInterlace = (ppu.Registers[0x33] & 1) != 0;
                    frameLines = bus.cartridge.Scanlines + (frameInterlace && !field ? 1 : 0);
                }
                if (scanline == frameLines)
                {
                    scanline = 0;
                    frameLines = bus.cartridge.Scanlines;
                    field = !field;
                    ppu.SetField(field);
                    bus.cpuio.VBlank = false;
                    bus.cpuio.RDNMI &= 0x7F;
                    int result = bus.dmac.InitializeHDMA(cpu);
                    if (result < 0) { ErrorContext = bus.dmac.ErrorContext; return result; }
                }
                if (scanline == (ppu.Overscan ? OverscanLines : VisibleLines) + 1)
                {
                    QueueFrame();
                    if (!ppu.ForcedBlank) ppu.ResetOAMAddress();
                    VBlankStartCount++;
                    bus.cpuio.VBlank = true;
                    bus.cpuio.RDNMI |= 0x80;
                    if ((bus.cpuio.NMITIMEN & 0x80) != 0) cpu.runState->NMI = true;
                    if (bus.AutoJoypadEnabled)
                    {
                        bus.cpuio.JoyBusy = true;
                        joypadBits = -1;
                        nextJoypadClock = lineStart + 128;
                        joypadEndCount = lineStart + 4224;
                    }
                }
                nextLine = lineStart + LineClocks();
                nextHDMA = lineStart + HDMAStartCycles;
                nextRefresh = lineStart + 538;
            }
            videoCount = cpu.runState->Count;
            long horizontal = videoCount - lineStart;
            bus.cpuio.HBlank = horizontal < 4 || horizontal >= 1096;
            ppu.ActiveDisplay = !bus.cpuio.VBlank;
            ppu.BeamHorizontal = HorizontalDot();
            ppu.BeamVertical = scanline;
            return 0;
        }
        private void QueueFrame()
        {
            if (stopped)
                return;

            SnapshotGPU();

            if (Interlocked.Exchange(ref frameQueued, 1) == 0)
                frameSignal.Set();
        }

        private void RenderLoop()
        {
            int result = InitializeVulkan();
            Volatile.Write(ref renderError, result);
            readySignal.Set();

            if (result == 0)
            {
                long rateTimestamp = Stopwatch.GetTimestamp();
                ulong rateVBlanks = VBlankStartCount;
                ulong rateFrames = submittedFrames;
                long rateNow;
                long elapsed;
                ulong vblankCount;
                double seconds;

                while (renderRunning)
                {
                    frameSignal.WaitOne();
                    if (!renderRunning)
                        break;

                    lock (renderSync)
                    {
                        if (Interlocked.Exchange(ref frameQueued, 0) == 0)
                            continue;

                        result = Present();
                    }
                    if (result < 0)
                    {
                        if (ErrorContext.Length == 0)
                            ErrorContext = "Vulkan frame presentation failed.";
                        Volatile.Write(ref renderError, result);
                        break;
                    }

                    rateNow = Stopwatch.GetTimestamp();
                    elapsed = rateNow - rateTimestamp;
                    if (elapsed >= Stopwatch.Frequency)
                    {
                        vblankCount = VBlankStartCount;
                        seconds = (double)elapsed / Stopwatch.Frequency;
                        Program.instance?.MeasureSpeeds(seconds);
                        if (vblankCount >= rateVBlanks && submittedFrames >= rateFrames)
                        {
                            graphics.SetCaptionRates($"{(submittedFrames - rateFrames) / seconds:0.0} FPS | {(vblankCount - rateVBlanks) / seconds:0.0} VBS");
                            Program.instance?.UpdateMetrics((submittedFrames - rateFrames) / seconds, (vblankCount - rateVBlanks) / seconds, vblankCount);
                            if (Program.instance != null)
                            {
                                Program.instance.RateFps = (submittedFrames - rateFrames) / seconds;
                                Program.instance.RateVbs = (vblankCount - rateVBlanks) / seconds;
                            }
                        }
                        rateTimestamp = rateNow;
                        rateVBlanks = vblankCount;
                        rateFrames = submittedFrames;
                    }
                }
            }

            ReleaseVulkan();
        }

        private int CreateInstance()
        {
            using var extensions = new VkStringArray(new List<string> { "VK_KHR_surface", "VK_KHR_win32_surface" });
            fixed (byte* name = "PX86 SNES\0"u8)
            {
                var application = new VkApplicationInfo
                {
                    pApplicationName = name,
                    pEngineName = name,
                    apiVersion = VkVersion.Version_1_3,
                };
                var info = new VkInstanceCreateInfo
                {
                    pApplicationInfo = &application,
                    enabledExtensionCount = extensions.Length,
                    ppEnabledExtensionNames = extensions,
                };
                if (vkCreateInstance(in info, out instance) != VkResult.Success)
                    return -2;
                instanceApi = new VkInstanceApi(instance);
            }

            var surfaceInfo = new VkWin32SurfaceCreateInfoKHR
            {
                hinstance = graphics.HInstance,
                hwnd = graphics.WindowHandle,
            };
            if (instanceApi.vkCreateWin32SurfaceKHR(in surfaceInfo, out surface) != VkResult.Success)
                return -2;

            return 0;
        }

        private int CreateDevice()
        {
            instanceApi.vkEnumeratePhysicalDevices(out uint count);
            if (count == 0)
                return -2;

            var candidates = new VkPhysicalDevice[count];
            instanceApi.vkEnumeratePhysicalDevices(candidates);
            int bestScore = -1;

            foreach (VkPhysicalDevice candidate in candidates)
            {
                var properties = instanceApi.vkGetPhysicalDeviceProperties(candidate);
                if (properties.apiVersion < VkVersion.Version_1_3)
                    continue;

                var enabled13 = new VkPhysicalDeviceVulkan13Features();
                var enabled12 = new VkPhysicalDeviceVulkan12Features { pNext = &enabled13 };
                var available = new VkPhysicalDeviceFeatures2 { pNext = &enabled12 };
                instanceApi.vkGetPhysicalDeviceFeatures2(candidate, &available);

                if (!enabled12.timelineSemaphore || !enabled13.dynamicRendering || !enabled13.synchronization2)
                    continue;

                instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, out uint familyCount);
                var families = new VkQueueFamilyProperties[familyCount];
                instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, families);

                for (uint family = 0; family < familyCount; family++)
                {
                    if ((families[family].queueFlags & (VkQueueFlags.Graphics | VkQueueFlags.Compute)) != (VkQueueFlags.Graphics | VkQueueFlags.Compute))
                        continue;

                    instanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(candidate, family, surface, out VkBool32 present);
                    if (!present)
                        continue;

                    int score = properties.deviceType == VkPhysicalDeviceType.DiscreteGpu ? 2 : 1;
                    if (score <= bestScore)
                        continue;

                    bestScore = score;
                    physicalDevice = candidate;
                    queueFamily = family;
                }
            }

            if (bestScore < 0)
                return -2;

            float priority = 1;
            var queueInfo = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = queueFamily,
                queueCount = 1,
                pQueuePriorities = &priority,
            };
            var features13 = new VkPhysicalDeviceVulkan13Features { dynamicRendering = true, synchronization2 = true };
            var features12 = new VkPhysicalDeviceVulkan12Features { timelineSemaphore = true, pNext = &features13 };
            var features = new VkPhysicalDeviceFeatures2 { pNext = &features12 };
            using var extensions = new VkStringArray(new List<string> { "VK_KHR_swapchain" });
            var deviceInfo = new VkDeviceCreateInfo
            {
                pNext = &features,
                queueCreateInfoCount = 1,
                pQueueCreateInfos = &queueInfo,
                enabledExtensionCount = extensions.Length,
                ppEnabledExtensionNames = extensions,
            };
            if (gameplayCapture.CreateDevice(instanceApi, physicalDevice, in deviceInfo, out device) != VkResult.Success)
                return -2;
            api = new VkDeviceApi(instanceApi, device);
            api.vkGetDeviceQueue(queueFamily, 0, out queue);
            return 0;
        }

        private int CreateFrames()
        {
            for (int i = 0; i < FrameCount; i++)
            {
                if (api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, queueFamily, out commandPools[i]) != VkResult.Success)
                    return -2;
                if (api.vkAllocateCommandBuffer(commandPools[i], out commands[i]) != VkResult.Success)
                    return -2;
                if (api.vkCreateSemaphore(out acquireSemaphores[i]) != VkResult.Success)
                    return -2;
            }

            var semaphoreType = new VkSemaphoreTypeCreateInfo
            {
                semaphoreType = VkSemaphoreType.Timeline,
                initialValue = 0,
            };
            var semaphoreInfo = new VkSemaphoreCreateInfo { pNext = &semaphoreType };
            if (api.vkCreateSemaphore(in semaphoreInfo, out timeline) != VkResult.Success)
                return -2;

            return 0;
        }

        private int CreateSwapchain()
        {
            instanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physicalDevice, surface, out VkSurfaceCapabilitiesKHR caps);
            if ((caps.supportedUsageFlags & VkImageUsageFlags.TransferDst) == 0)
                return -2;

            instanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, out uint formatCount);
            var formats = new VkSurfaceFormatKHR[formatCount];
            instanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, formats);

            VkSurfaceFormatKHR format = default;
            bool foundFormat = false;
            foreach (VkSurfaceFormatKHR candidate in formats)
            {
                if (candidate.format != VkFormat.B8G8R8A8Unorm)
                    continue;

                format = candidate;
                foundFormat = true;
                break;
            }

            if (!foundFormat)
                return -2;

            VkExtent2D extent = caps.currentExtent;
            if (extent.width == uint.MaxValue)
            {
                extent.width = Math.Clamp(640u, caps.minImageExtent.width, caps.maxImageExtent.width);
                extent.height = Math.Clamp(480u, caps.minImageExtent.height, caps.maxImageExtent.height);
            }

            if (extent.width == 0 || extent.height == 0)
            {
                minimized = true;
                return 1;
            }

            uint modeCount = 0;
            if (instanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, &modeCount, null) != VkResult.Success)
                return -2;
            var modes = new VkPresentModeKHR[modeCount];
            fixed (VkPresentModeKHR* list = modes)
                if (instanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, &modeCount, list) < VkResult.Success)
                    return -2;
            VkPresentModeKHR presentMode = Array.IndexOf(modes, VkPresentModeKHR.Mailbox) >= 0
                ? VkPresentModeKHR.Mailbox : VkPresentModeKHR.Fifo;

            uint count = Math.Max(caps.minImageCount + 1, 3);
            if (caps.maxImageCount != 0)
                count = Math.Min(count, caps.maxImageCount);

            var info = new VkSwapchainCreateInfoKHR
            {
                surface = surface,
                minImageCount = count,
                imageFormat = format.format,
                imageColorSpace = format.colorSpace,
                imageExtent = extent,
                imageArrayLayers = 1,
                imageUsage = gameplayCapture.Configure(instanceApi, physicalDevice, api, caps, format.format, extent, VkImageUsageFlags.TransferDst),
                imageSharingMode = VkSharingMode.Exclusive,
                preTransform = caps.currentTransform,
                compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
                presentMode = presentMode,
                clipped = true,
                oldSwapchain = swapchain,
            };
            if (api.vkCreateSwapchainKHR(in info, out VkSwapchainKHR newSwapchain) != VkResult.Success)
                return -2;
            DestroySwapchain();
            swapchain = newSwapchain;

            api.vkGetSwapchainImagesKHR(swapchain, out uint imageCount);
            images = new VkImage[imageCount];
            api.vkGetSwapchainImagesKHR(swapchain, images);
            presentSemaphores = new VkSemaphore[imageCount];

            for (int i = 0; i < images.Length; i++)
            {
                if (api.vkCreateSemaphore(out presentSemaphores[i]) != VkResult.Success)
                    return -2;
            }

            width = (int)extent.width;
            height = (int)extent.height;
            dirty = false;
            minimized = false;
            return 0;
        }

        private void Transition(VkCommandBuffer command, VkImage image, VkImageLayout before, VkImageLayout after,
            VkPipelineStageFlags2 sourceStage, VkAccessFlags2 sourceAccess,
            VkPipelineStageFlags2 destinationStage, VkAccessFlags2 destinationAccess)
        {
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = sourceStage,
                srcAccessMask = sourceAccess,
                dstStageMask = destinationStage,
                dstAccessMask = destinationAccess,
                oldLayout = before,
                newLayout = after,
                srcQueueFamilyIndex = uint.MaxValue,
                dstQueueFamilyIndex = uint.MaxValue,
                image = image,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
        }

        public void Resize()
        {
            dirty = true;
        }

        private int Present()
        {
            if (device == VkDevice.Null || (swapchain == VkSwapchainKHR.Null && !dirty && !minimized))
                return -2;

            if (dirty)
            {
                dirty = false;
                if (api.vkDeviceWaitIdle() != VkResult.Success)
                    return -2;

                if (CreateSwapchain() < 0)
                    return -2;
            }

            if (minimized)
                return 0;

            int slot = (int)(submittedFrames % FrameCount);
            if (submittedFrames >= FrameCount)
            {
                ulong completed = submittedFrames - FrameCount + 1;
                VkSemaphore semaphore = timeline;
                var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &completed };
                if (api.vkWaitSemaphores(&wait, ulong.MaxValue) != VkResult.Success)
                    return -2;
            }

            VkResult acquired = api.vkAcquireNextImageKHR(swapchain, 0, acquireSemaphores[slot], VkFence.Null, out uint imageIndex);
            if (acquired == VkResult.ErrorOutOfDateKHR)
            {
                dirty = true;
                return 0;
            }

            if (acquired == VkResult.Timeout || acquired == VkResult.NotReady)
                return 0;

            if (acquired != VkResult.Success && acquired != VkResult.SuboptimalKHR)
                return -2;

            if (acquired == VkResult.SuboptimalKHR)
                dirty = true;

            if (api.vkResetCommandPool(commandPools[slot], VkCommandPoolResetFlags.None) != VkResult.Success)
                return -2;
            VkCommandBuffer command = commands[slot];
            if (api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit) != VkResult.Success)
                return -2;

            UploadGPU(slot);
            RecordGPU(command, slot, imageIndex);

            if (api.vkEndCommandBuffer(command) != VkResult.Success)
                return -2;

            ulong nextValue = submittedFrames + 1;
            var acquireWait = new VkSemaphoreSubmitInfo
            {
                semaphore = acquireSemaphores[slot],
                stageMask = VkPipelineStageFlags2.AllTransfer,
            };
            var signals = stackalloc VkSemaphoreSubmitInfo[2];
            signals[0] = new VkSemaphoreSubmitInfo
            {
                semaphore = presentSemaphores[imageIndex],
                stageMask = VkPipelineStageFlags2.AllCommands,
            };
            signals[1] = new VkSemaphoreSubmitInfo
            {
                semaphore = timeline,
                value = nextValue,
                stageMask = VkPipelineStageFlags2.AllCommands,
            };
            var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var submit = new VkSubmitInfo2
            {
                waitSemaphoreInfoCount = 1,
                pWaitSemaphoreInfos = &acquireWait,
                commandBufferInfoCount = 1,
                pCommandBufferInfos = &commandInfo,
                signalSemaphoreInfoCount = 2,
                pSignalSemaphoreInfos = signals,
            };
            if (gameplayCapture.Submit(api, queue, submit, VkFence.Null) != VkResult.Success)
                return -2;
            submittedFrames = nextValue;

            VkResult result = api.vkQueuePresentKHR(queue, presentSemaphores[imageIndex], swapchain, imageIndex);
            if (result is VkResult.ErrorOutOfDateKHR or VkResult.SuboptimalKHR)
                dirty = true;
            else if (result != VkResult.Success)
                return -2;

            return 0;
        }

        private void DestroySwapchain()
        {
            if (device == VkDevice.Null)
                return;

            foreach (VkSemaphore semaphore in presentSemaphores)
            {
                if (semaphore != VkSemaphore.Null)
                    api.vkDestroySemaphore(semaphore);
            }

            presentSemaphores = Array.Empty<VkSemaphore>();
            images = Array.Empty<VkImage>();

            if (swapchain != VkSwapchainKHR.Null)
                api.vkDestroySwapchainKHR(swapchain);

            swapchain = VkSwapchainKHR.Null;
        }

        public void Dispose()
        {
            bus.SynchronizeVideo = null;
            renderRunning = false;
            frameSignal.Set();

            if (renderThread != null && renderThread.IsAlive)
                renderThread.Join();

            frameSignal.Dispose();
            readySignal.Dispose();
        }

        private void ReleaseVulkan()
        {
            if (device != VkDevice.Null)
            {
                api.vkDeviceWaitIdle();
                DestroySwapchain();
                ReleaseGPU();

                for (int i = 0; i < FrameCount; i++)
                {
                    if (commandPools[i] != VkCommandPool.Null)
                        api.vkDestroyCommandPool(commandPools[i]);
                    if (acquireSemaphores[i] != VkSemaphore.Null)
                        api.vkDestroySemaphore(acquireSemaphores[i]);
                }

                if (timeline != VkSemaphore.Null)
                    api.vkDestroySemaphore(timeline);

                gameplayCapture.Dispose();
                api.vkDestroyDevice();
                device = VkDevice.Null;
            }

            if (instance != VkInstance.Null)
            {
                if (surface != VkSurfaceKHR.Null)
                    instanceApi.vkDestroySurfaceKHR(surface);

                instanceApi.vkDestroyInstance();
                surface = VkSurfaceKHR.Null;
                instance = VkInstance.Null;
            }

        }
    }
}
