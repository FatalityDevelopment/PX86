using PX86.XBOXEmulator.CPU;

namespace PX86.XBOXEmulator;

// Fast boot = direct title launch. The BIOS and kernel initialize the
// console unchanged; the boot animation (splash and logo) never runs.
//
// The kernel's last initialization step starts the animation thread and
// then loads and enters the title (LaunchDataPage, else the disc's
// default.xbe). The animation thread is created through the exported
// PsCreateSystemThreadEx with a system routine in the kernel's discardable
// INIT section; no other creator uses INIT code (titles cannot: INIT is
// released once the kernel has booted).
//
// The animation thread is also the only boot-time caller of
// AvSetDisplayMode: a title's D3D changes the mode at a vertical blank, so
// it needs the display already running, as the animation (or, after a
// quick reboot, the previous title) leaves it. At that one thread creation
// the launcher therefore runs the kernel's own AvSetDisplayMode (default
// mode, every step) on the initializing thread, then completes the
// creation as failed (STATUS_INSUFFICIENT_RESOURCES). The kernel handles
// that as "no animation": nothing to wait for, and it goes straight on to
// load and start the title. The host shows no output until the title has
// set its own frame buffer.
//
// Everything is located through the kernel's own PE headers (export
// ordinals, section table), not addresses of one kernel version, and no
// kernel code is modified. A kernel without that shape keeps the short
// animation fallback (SMC SHORT_ANIMATION).
public sealed unsafe partial class Program
{
    private enum LaunchStage { Off, WaitKernel, Armed, DisplayMode }
    private LaunchStage launchStage;
    private uint launchInitStart, launchInitEnd, launchKernelStart, launchKernelEnd;
    private uint launchHookPC, launchSetDisplayMode, launchReturn, launchFrame;
    private ulong launchDeadline;
    private int launchProbes, launchSteps;

    private const int AvSetDisplayModeOrdinal = 3, PsCreateSystemThreadExOrdinal = 255;
    private const int PsCreateSystemThreadExArguments = 10, AvSetDisplayModeArguments = 6;
    private const uint StatusInsufficientResources = 0xC000009A;
    private const uint GpuRegisterBase = 0xFD000000;
    // Linear X8R8G8B8, 640 pixels; frame buffer at physical 0 until the title sets its own.
    private const uint DisplayFormat = 0x1E, DisplayPitch = 640 * 4, DisplayFrameBuffer = 0;
    // Guest time (~20 s) after which an unmatched kernel is left alone.
    private const ulong LaunchWindowCycles = 733_333_333UL * 20;

    private void ResetDirectLaunch(bool fast)
    {
        JITx86_x86ia32.ClearHookState();
        launchStage = fast ? LaunchStage.WaitKernel : LaunchStage.Off;
        launchProbes = launchSteps = 0;
        hw.PCHookService = fast ? ServiceDirectLaunch : null;
        if (!fast) renderer.HoldScanout(null);
    }

    // Console thread, between slices, while a launch is pending.
    private void PollDirectLaunch()
    {
        switch (launchStage)
        {
            case LaunchStage.WaitKernel:
                // The kernel is in place once it executes in its own image.
                uint pc = cpu.PC;
                if (pc < 0x80000000u || !cpu.Paging) return;
                if (!LocateKernel(pc) && ++launchProbes >= 64) launchStage = LaunchStage.Off;
                return;
            case LaunchStage.Armed:
            case LaunchStage.DisplayMode:
                JITx86_x86ia32.RearmHook();
                if (cpu.TotalCycles >= launchDeadline) EndDirectLaunch(null);
                return;
        }
    }

    private bool LocateKernel(uint pc)
    {
        // The image headers sit at a page boundary below the executing PC.
        uint low = pc - Math.Min(pc - 0x80000000u, 0x100000u);
        for (uint page = pc & ~0xFFFu; page >= low && page >= 0x80000000u; page -= 0x1000)
        {
            if (Read16(page) != 0x5A4D) continue; // MZ
            uint pe = page + Read32(page + 0x3C);
            if (Read32(pe) != 0x00004550) continue; // PE\0\0
            uint sections = Read16(pe + 6), optional = pe + 24, sectionTable = optional + Read16(pe + 20);
            uint imageBase = Read32(optional + 28), imageSize = Read32(optional + 56);
            if (imageBase != page || pc - imageBase >= imageSize) continue;
            if (!KernelExport(imageBase, imageSize, optional, PsCreateSystemThreadExOrdinal, out uint create) ||
                !KernelExport(imageBase, imageSize, optional, AvSetDisplayModeOrdinal, out uint setMode)) return false;
            launchInitStart = launchInitEnd = 0;
            for (uint i = 0; i < sections && i < 96; i++)
            {
                uint header = sectionTable + i * 40;
                if (Read32(header) != 0x54494E49 || Read32(header + 4) != 0) continue; // "INIT\0\0\0\0"
                launchInitStart = imageBase + Read32(header + 12);
                launchInitEnd = launchInitStart + Read32(header + 8);
            }
            if (launchInitEnd == 0) return false;
            if (cpu.memory.DebugPhysical(create, out uint physical) < 0 || physical >= Memory.RAM.SIZE_RAM) return false;
            launchKernelStart = imageBase; launchKernelEnd = imageBase + imageSize;
            launchHookPC = create; launchSetDisplayMode = setMode;
            JITx86_x86ia32.ArmHook(create, physical);
            launchStage = LaunchStage.Armed;
            launchDeadline = cpu.TotalCycles + LaunchWindowCycles;
            return true;
        }
        return false;
    }

    private bool KernelExport(uint imageBase, uint imageSize, uint optional, uint ordinal, out uint address)
    {
        address = 0;
        uint exports = imageBase + Read32(optional + 96);
        uint ordinalBase = Read32(exports + 16), functionCount = Read32(exports + 20), functions = imageBase + Read32(exports + 28);
        uint index = ordinal - ordinalBase;
        if (index >= functionCount) return false;
        address = imageBase + Read32(functions + index * 4);
        return address - imageBase < imageSize;
    }

    // PCHook exit at the first instruction of PsCreateSystemThreadEx
    // (stdcall, return address at ESP). Also the return point of the
    // injected AvSetDisplayMode calls.
    private int ServiceDirectLaunch(CPU.CPU core)
    {
        uint esp = core.GPr[4];
        switch (launchStage)
        {
            case LaunchStage.Armed:
            {
                uint returnAddress = Read32(esp);
                uint systemRoutine = Read32(esp + 4 * PsCreateSystemThreadExArguments);
                if (systemRoutine - launchInitStart >= launchInitEnd - launchInitStart ||
                    returnAddress - launchKernelStart >= launchKernelEnd - launchKernelStart)
                {
                    JITx86_x86ia32.BypassHook();
                    return 0;
                }
                launchReturn = returnAddress; launchFrame = esp;
                renderer.HoldScanout(DisplayFrameBuffer);
                launchStage = LaunchStage.DisplayMode;
                return CallDisplayMode(core, 0);
            }
            case LaunchStage.DisplayMode:
                // Our AvSetDisplayMode returned here (RET 18h restores the frame).
                if (esp != launchFrame) { JITx86_x86ia32.BypassHook(); return 0; }
                uint next = core.GPr[0];
                if (next != 0 && ++launchSteps < 64) return CallDisplayMode(core, next);
                core.GPr[0] = StatusInsufficientResources;
                core.GPr[4] = launchFrame + 4 + 4 * PsCreateSystemThreadExArguments;
                core.PC = launchReturn;
                EndDirectLaunch("Xbox fast boot: kernel initialized, boot animation skipped; launching the title directly.");
                return 0;
            default:
                JITx86_x86ia32.DisarmHook();
                return 0;
        }
    }

    // AvSetDisplayMode(RegisterBase, Step, Mode = default, Format, Pitch,
    // FrameBuffer), returning to the hooked PC with the frame popped.
    private int CallDisplayMode(CPU.CPU core, uint step)
    {
        uint frame = launchFrame - 4 * (1 + AvSetDisplayModeArguments);
        uint* words = stackalloc uint[1 + AvSetDisplayModeArguments];
        words[0] = launchHookPC;
        words[1] = GpuRegisterBase; words[2] = step; words[3] = 0;
        words[4] = DisplayFormat; words[5] = DisplayPitch; words[6] = DisplayFrameBuffer;
        for (int i = 0; i <= AvSetDisplayModeArguments; i++)
            if (!Write32(frame + (uint)i * 4, words[i])) { EndDirectLaunch(null); return -2; }
        core.GPr[4] = frame;
        core.PC = launchSetDisplayMode;
        return 0;
    }

    private void EndDirectLaunch(string? message)
    {
        JITx86_x86ia32.DisarmHook();
        launchStage = LaunchStage.Off;
        hw.PCHookService = null;
        if (message != null) ConsoleOutput.PrintLine(ConsoleColor.Green, message);
    }

    private uint Read16(uint linear) => Read8(linear) | (uint)Read8(linear + 1) << 8;
    private uint Read32(uint linear) => Read16(linear) | Read16(linear + 2) << 16;
    private byte Read8(uint linear) => cpu.memory.ReadDebug(linear, out byte value) < 0 ? (byte)0 : value;
    private bool Write32(uint linear, uint value)
    {
        if ((linear & 0xFFF) > 0xFFC || cpu.memory.DebugPhysical(linear, out uint physical) < 0 ||
            physical > Memory.RAM.SIZE_RAM - 4) return false;
        return cpu.memory.Load(physical, (byte*)&value, 4) >= 0;
    }
}
