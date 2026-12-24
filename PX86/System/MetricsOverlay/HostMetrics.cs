using System.Globalization;
using System.Runtime.InteropServices;

namespace PX86;

// Processor and graphics load, PX86's own share beside the whole computer's, and the memory PX86
// itself uses, once a second while a game is shown and the overlay or the metrics window wants them.
// The window shows every reading; the overlay only what is selected, and nothing else is read. Each reading comes from Windows itself and works the same
// for every graphics card; one the computer does not provide has no line. Windows offers no
// CPU temperature without a driver of its own, so there is none here.
internal sealed unsafe class HostMetrics(Action changed)
{
    private readonly object reading = new();
    private Timer? timer;
    private volatile bool window;
    private volatile bool cpu, ram, gpu, gpuTemperature, vram;
    private volatile VulkanCapture? capture;
    // Negative: no reading.
    private double cpuUsage = -1, cpuOwn, gpuUsage = -1, gpuOwn, temperature = -1, ramUsed = -1, vramUsed = -1;
    private ulong idleTicks, totalTicks, ownTicks;

    internal void Select(bool on, bool cpu, bool ram, bool gpu, bool gpuTemperature, bool vram)
    {
        (this.cpu, this.ram, this.gpu, this.gpuTemperature, this.vram) = (on && cpu, on && ram, on && gpu, on && gpuTemperature, on && vram);
        Schedule();
    }

    internal void ShowInWindow(bool shown)
    {
        window = shown;
        Schedule();
    }

    private void Schedule()
    {
        lock (this)
        {
            if (window || cpu || ram || gpu || gpuTemperature || vram) (timer ??= new Timer(_ => Read())).Change(0, 1000);
            else timer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    internal void Attach(VulkanCapture shown) => capture = shown;
    internal void Detach(VulkanCapture closed)
    {
        if (capture == closed) capture = null;
    }

    internal void AddLines(List<(string Label, string Value)> lines, bool all)
    {
        static string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);
        static string Memory(double bytes) => bytes < 1 << 30 ? Number(bytes / (1 << 20), "0") + " MB" : Number(bytes / (1 << 30), "0.00") + " GB";
        // PX86's share | the whole computer.
        static string Usage(double own, double whole) => Number(Math.Min(own, whole), "0") + "% | " + Number(whole, "0") + "%";
        if ((all || cpu) && cpuUsage >= 0) lines.Add(("CPU Usage", Usage(cpuOwn, cpuUsage)));
        if ((all || ram) && ramUsed >= 0) lines.Add(("RAM Usage", Memory(ramUsed)));
        if ((all || gpu) && gpuUsage >= 0) lines.Add(("GPU Usage", Usage(gpuOwn, gpuUsage)));
        if ((all || gpuTemperature) && temperature > 0) lines.Add(("GPU Temperature", Number(temperature, "0") + " °C"));
        if ((all || vram) && vramUsed >= 0) lines.Add(("VRAM Usage", Memory(vramUsed)));
    }

    private void Read()
    {
        // A reading that takes longer than a second is not started twice.
        if (capture is not { } shown || !shown.PresentedWithin(3000) || !Monitor.TryEnter(reading)) return;
        try
        {
            bool all = window;
            if (all || cpu) ReadCpu(); else totalTicks = 0;
            if (all || ram) ReadRam();
            if (all || gpu || vram) ReadGpu(shown.AdapterLuid);
            if (all || gpuTemperature) ReadTemperature(shown.AdapterLuid);
        }
        finally { Monitor.Exit(reading); }
        changed();
    }

    private void ReadCpu()
    {
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user) ||
            !GetProcessTimes(-1, out _, out _, out ulong ownKernel, out ulong ownUser)) return;
        ulong total = kernel + user; // kernel time contains the idle time
        ulong own = ownKernel + ownUser;
        if (totalTicks != 0 && total > totalTicks)
        {
            cpuOwn = 100.0 * (own - ownTicks) / (total - totalTicks);
            cpuUsage = Math.Clamp(100.0 * (1 - (double)(idle - idleTicks) / (total - totalTicks)), 0, 100);
        }
        (idleTicks, totalTicks, ownTicks) = (idle, total, own);
    }

    private void ReadRam()
    {
        // Memory only PX86 has in use, as Task Manager counts it. Older Windows versions know
        // only the shorter structure, without that count.
        var process = new ProcessMemory { Length = (uint)sizeof(ProcessMemory) };
        if (GetProcessMemoryInfo(-1, ref process, process.Length)) ramUsed = process.PrivateWorkingSet;
        else if (GetProcessMemoryInfo(-1, ref process, process.Length = 80)) ramUsed = process.WorkingSet;
    }

    // Windows' performance counters, the ones Task Manager shows.
    private IntPtr query, engines, memory;
    private bool countersFailed;
    private byte[] items = new byte[1 << 16];
    private readonly double[] engineLoad = new double[64], ownLoad = new double[64];

    private void ReadGpu(ulong luid)
    {
        if (luid == 0 || countersFailed) return;
        if (query == IntPtr.Zero)
        {
            countersFailed = PdhOpenQuery(null, 0, out query) != 0 ||
                PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", 0, out engines) != 0 ||
                PdhAddEnglishCounter(query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out memory) != 0;
            if (countersFailed) return;
        }
        if (PdhCollectQueryData(query) != 0) return;
        string adapter = $"luid_0x{luid >> 32:X8}_0x{(uint)luid:X8}";
        string own = $"pid_{Environment.ProcessId}_";

        if (window || gpu)
        {
            // Each program has its share of each engine; the busiest engine is the card's usage.
            Array.Clear(engineLoad);
            Array.Clear(ownLoad);
            bool any = false;
            int count = Items(engines);
            fixed (byte* data = items)
                for (int i = 0; i < count; i++)
                {
                    var item = (CounterItem*)data + i;
                    var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(item->Name);
                    int at = name.IndexOf("_eng_");
                    if (item->Status > 1 || at < 0 || !name.Contains(adapter, StringComparison.OrdinalIgnoreCase)) continue;
                    var number = name[(at + 5)..];
                    int end = number.IndexOf('_');
                    if (!int.TryParse(end < 0 ? number : number[..end], out int engine) || (uint)engine >= 64) continue;
                    engineLoad[engine] += item->Value;
                    if (name.StartsWith(own)) ownLoad[engine] += item->Value;
                    any = true;
                }
            gpuOwn = Math.Min(ownLoad.Max(), 100);
            gpuUsage = any ? Math.Clamp(engineLoad.Max(), 0, 100) : -1;
        }
        if (window || vram)
        {
            double used = -1;
            int count = Items(memory);
            fixed (byte* data = items)
                for (int i = 0; i < count; i++)
                {
                    var item = (CounterItem*)data + i;
                    var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(item->Name);
                    if (item->Status > 1 || !name.StartsWith(own) || !name.Contains(adapter, StringComparison.OrdinalIgnoreCase)) continue;
                    used = Math.Max(used, 0) + item->Value;
                }
            vramUsed = used;
        }
    }

    private int Items(IntPtr counter)
    {
        const uint asDouble = 0x200 | 0x8000; // not capped at 100
        const uint moreData = 0x800007D2;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint size = (uint)items.Length, status;
            fixed (byte* data = items)
                status = PdhGetFormattedCounterArray(counter, asDouble, ref size, out uint count, data) is 0 ? 0x10000000 | count : moreData;
            if (status != moreData) return (int)(status & 0x0FFFFFFF);
            if (size <= items.Length) return 0; // no readings yet: usage needs two
            items = new byte[size + 4096];
        }
        return 0;
    }

    private ulong openLuid;
    private uint adapterHandle;

    private void ReadTemperature(ulong luid)
    {
        if (luid == 0) return;
        if (openLuid != luid)
        {
            if (adapterHandle != 0) D3DKMTCloseAdapter(ref adapterHandle);
            var open = new OpenAdapter { Luid = luid };
            adapterHandle = D3DKMTOpenAdapterFromLuid(ref open) == 0 ? open.Adapter : 0;
            openLuid = luid;
            temperature = -1;
        }
        if (adapterHandle == 0) return;
        var performance = new AdapterPerformance();
        var request = new QueryAdapter { Adapter = adapterHandle, Type = 62, Data = &performance, Size = (uint)sizeof(AdapterPerformance) };
        // The driver now and then has no answer; the last one stands until the next.
        if (D3DKMTQueryAdapterInfo(ref request) == 0 && performance.Temperature != 0) temperature = performance.Temperature / 10.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemory
    {
        public uint Length, PageFaults;
        public ulong PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool,
            PageFile, PeakPageFile, Private, PrivateWorkingSet, SharedCommit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem { public char* Name; public uint Status; public double Value; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct OpenAdapter { public ulong Luid; public uint Adapter; }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapter { public uint Adapter; public int Type; public void* Data; public uint Size; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterPerformance
    {
        public uint PhysicalAdapter;
        public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOverclocked, MemoryBandwidth, BusBandwidth;
        public uint FanSpeed, Power, Temperature; // tenths of a degree Celsius
        public byte PowerStateOverride;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(nint process, out ulong created, out ulong exited, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    private static extern bool GetProcessMemoryInfo(nint process, ref ProcessMemory memory, uint size);
    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, nuint user, out IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, nuint user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, out uint count, byte* items);
    [DllImport("gdi32.dll")] private static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapter open);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapter query);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint adapter);
}
