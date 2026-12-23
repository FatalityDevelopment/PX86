using System;
using System.Collections.Generic;
using System.IO;
using PX86.Grpc;
using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator.Debugger;

// The software the console runs: the boot executable, the BIOS kernel's threads and its functions.
public sealed unsafe partial class Grpc
{
    private const int RamSpace = 1;

    // A word of main RAM by any of its addresses; 0 outside it.
    private static uint RamWord(uint address)
    {
        uint offset = address & 0x1FFFFFFF;
        return (offset & 3) == 0 && offset < RAM.SIZE_RAM ? RAM.MainRAM[offset >> 2] : 0;
    }

    // The executables of the discs of this run (the one launched, the one in the drive now), read
    // when first asked for.
    private readonly Dictionary<string, EXE?> executables = new(StringComparer.OrdinalIgnoreCase);

    private EXE? Executable(string file)
    {
        if (file.Length == 0) return null;
        if (executables.TryGetValue(file, out EXE? exe)) return exe;
        if (!EXE.BootDisk(file, out exe, out _) && Path.GetExtension(file).ToLowerInvariant() is ".exe" or ".psexe" or ".psx")
            EXE.BootEXE(file, out exe, out _);
        if (executables.Count > 8) executables.Clear();
        return executables[file] = exe;
    }

    // The PS-EXE the disc boots, while its start-up code is what main RAM holds there. Programs a
    // game loads by its own means leave no record.
    public override bool SupportsModules => true;
    public override IReadOnlyList<ConsoleModule> Modules()
    {
        if (backend.cpu == null) return [];
        string mounted = backend.MountedDiscPath ?? "";
        EXE? exe = Executable(backend.gameFile);
        if (exe?.LoadedIn((byte*)RAM.MainRAM) != true) exe = mounted != backend.gameFile ? Executable(mounted) : null;
        if (exe?.LoadedIn((byte*)RAM.MainRAM) != true) return [];
        string name = exe.PathName[(exe.PathName.LastIndexOfAny(['\\', '/', ':']) + 1)..].Split(';')[0];
        List<ConsoleModuleSection> sections = [new("text", RamSpace, exe.LoadAddress & 0x1FFFFFFF, exe.LoadSize)];
        if (exe.BssSize != 0) sections.Add(new("bss", RamSpace, exe.BssAddress & 0x1FFFFFFF, exe.BssSize));
        return [new(name, name, 0, sections.ToArray(), Source: exe.PathName)];
    }

    // The kernel's table of tables at 0x100 names the process control block (whose first word is
    // the running thread's block) and the thread control blocks: status, r0-r31 from 0x08, EPC at
    // 0x88. A thread's handle is 0xFF000000 + its index. Each stays until another is switched to
    // by hand (ChangeThread), so all but the running one are ready.
    private const uint ThreadSize = 0xC0, ThreadUsed = 0x4000, ThreadFree = 0x1000;

    private static List<(uint Handle, uint Block, bool Running)> KernelThreads()
    {
        List<(uint, uint, bool)> threads = [];
        uint table = RamWord(0x110), size = RamWord(0x114), process = RamWord(0x108);
        uint first = table & 0x1FFFFFFF;
        if (first == 0 || (first & 3) != 0 || size == 0 || size % ThreadSize != 0 || (ulong)first + size > RAM.SIZE_RAM || (process & 0x1FFFFFFF) == 0)
            return threads;
        uint running = (RamWord(process) & 0x1FFFFFFF) - first;
        if (running >= size || running % ThreadSize != 0 || RamWord(first + running) != ThreadUsed) return threads;
        for (uint at = 0; at < size && threads.Count < 256; at += ThreadSize)
        {
            uint status = RamWord(first + at);
            if (status == ThreadUsed) threads.Add((0xFF000000 | at / ThreadSize, first + at, at == running));
            else if (status != ThreadFree) break;
        }
        return threads;
    }

    public override bool SupportsThreads(int processor) => processor == 0;
    public override IReadOnlyList<ConsoleThread> Threads(int processor)
    {
        List<ConsoleThread> threads = [];
        if (processor != 0 || backend.cpu == null || backend.cpu.runState == null) return threads;
        foreach (var (handle, block, running) in KernelThreads())
            threads.Add(new(handle.ToString("X8"), "", running ? ConsoleThreadState.Running : ConsoleThreadState.Ready,
                running ? (uint)backend.cpu.Position : RamWord(block + 0x88), running ? backend.cpu.GPr[29].u32 : RamWord(block + 0x08 + 29 * 4)));
        return threads;
    }

    public override bool ThreadStack(int processor, string thread, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor != 0 || backend.cpu == null) return false;
        foreach (var (handle, block, _) in KernelThreads())
            if (handle.ToString("X8") == thread)
            {
                backend.cpu.StackTrace(RamWord(block + 0x88), RamWord(block + 0x08 + 29 * 4), RamWord(block + 0x08 + 31 * 4), frames);
                return true;
            }
        return false;
    }

    // The kernel's functions, where its call tables point now (a game may have put its own in).
    public override bool SupportsSymbols => true;
    public override IReadOnlyList<ConsoleSymbol> Symbols()
    {
        List<ConsoleSymbol> symbols = [];
        if (backend.cpu == null) return symbols;
        HashSet<(string, int, ulong)> known = [];
        foreach (var (vector, names) in BiosCalls)
        {
            uint table = CallTable(vector);
            if (table == 0) continue;
            foreach (string entry in names.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = entry.IndexOf(':');
                uint address = RamWord(table + Convert.ToUInt32(entry[..colon], 16) * 4);
                string name = entry[(colon + 1)..];
                if (address == 0 || (address & 3) != 0 || !Translate(0, address, false, out int space, out ulong offset) || !known.Add((name, space, offset))) continue;
                symbols.Add(new(name, space, offset, Source: "BIOS"));
            }
        }
        return symbols;
    }

    // The table a call vector (0xA0, 0xB0, 0xC0; function number in t1) reads its function from:
    // its few instructions are followed with t1 = 0 up to that load. 0 when they are anything else.
    private static uint CallTable(uint vector)
    {
        Span<uint> registers = stackalloc uint[32];
        registers.Clear();
        uint known = 1 | 1u << 9;
        for (uint pc = vector, next = vector + 4, step = 0; step < 32; step++)
        {
            if (pc >= RAM.SIZE_RAM) return 0;
            uint op = RamWord(pc);
            pc = next;
            next += 4;
            int rs = (int)(op >> 21) & 31, rt = (int)(op >> 16) & 31, rd = (int)(op >> 11) & 31;
            bool hasRs = (known >> rs & 1) != 0, hasRt = (known >> rt & 1) != 0;
            uint signed = (uint)(short)op;
            switch (op >> 26)
            {
                case 0x00 when (op & 63) == 0x08 && hasRs: next = registers[rs] & 0x1FFFFFFF; continue;
                case 0x00 when (op & 63) == 0x00 && hasRt: registers[rd] = registers[rt] << (int)(op >> 6 & 31); rt = rd; break;
                case 0x00 when (op & 63) is 0x20 or 0x21 && hasRs && hasRt: registers[rd] = registers[rs] + registers[rt]; rt = rd; break;
                case 0x00 when (op & 63) == 0x25 && hasRs && hasRt: registers[rd] = registers[rs] | registers[rt]; rt = rd; break;
                case 0x08 or 0x09 when hasRs: registers[rt] = registers[rs] + signed; break;
                case 0x0C when hasRs: registers[rt] = registers[rs] & (ushort)op; break;
                case 0x0D when hasRs: registers[rt] = registers[rs] | (ushort)op; break;
                case 0x0F: registers[rt] = op << 16; break;
                case 0x23 when hasRs:
                    uint table = (registers[rs] + signed) & 0x1FFFFFFF;
                    return table >= 0x100 && table < RAM.SIZE_RAM - 0x400 && (table & 3) == 0 ? table : 0;
                default: return 0;
            }
            registers[0] = 0;
            known |= 1u << rt;
        }
        return 0;
    }

    // Function numbers and their usual names. The ones no BIOS gives a function are left out.
    private static readonly (uint Vector, string Names)[] BiosCalls =
    [
        (0xA0, """
            00:open 01:lseek 02:read 03:write 04:close 05:ioctl 06:exit 07:isatty 08:getc 09:putc 0A:todigit 0B:atof
            0C:strtoul 0D:strtol 0E:abs 0F:labs 10:atoi 11:atol 12:atob 13:setjmp 14:longjmp 15:strcat 16:strncat
            17:strcmp 18:strncmp 19:strcpy 1A:strncpy 1B:strlen 1C:index 1D:rindex 1E:strchr 1F:strrchr 20:strpbrk
            21:strspn 22:strcspn 23:strtok 24:strstr 25:toupper 26:tolower 27:bcopy 28:bzero 29:bcmp 2A:memcpy
            2B:memset 2C:memmove 2D:memcmp 2E:memchr 2F:rand 30:srand 31:qsort 32:strtod 33:malloc 34:free 35:lsearch
            36:bsearch 37:calloc 38:realloc 39:InitHeap 3A:SystemErrorExit 3B:getchar 3C:putchar 3D:gets 3E:puts
            3F:printf 40:SystemErrorUnresolvedException 41:LoadTest 42:Load 43:Exec 44:FlushCache
            45:InstallInterruptHandler 46:GPU_dw 47:mem2vram 48:SendGPUStatus 49:GPU_cw 4A:GPU_cwb 4B:SendPackets
            4C:GPU_abort 4D:GetGPUStatus 4E:GPU_sync 51:LoadExec 54:CdInit 55:_bu_init 56:CdRemove 5B:dev_tty_init
            5C:dev_tty_open 5D:dev_tty_in_out 5E:dev_tty_ioctl 5F:dev_cd_open 60:dev_cd_read 61:dev_cd_close
            62:dev_cd_firstfile 63:dev_cd_nextfile 64:dev_cd_chdir 65:dev_card_open 66:dev_card_read 67:dev_card_write
            68:dev_card_close 69:dev_card_firstfile 6A:dev_card_nextfile 6B:dev_card_erase 6C:dev_card_undelete
            6D:dev_card_format 6E:dev_card_rename 70:_bu_init 71:CdInit 72:CdRemove 78:CdAsyncSeekL
            7C:CdAsyncGetStatus 7E:CdAsyncReadSector 81:CdAsyncSetMode 90:CdromIoIrqFunc1 91:CdromDmaIrqFunc1
            92:CdromIoIrqFunc2 93:CdromDmaIrqFunc2 94:CdromGetInt5errCode 95:CdInitSubFunc 96:AddCDROMDevice
            97:AddMemCardDevice 98:AddDuartTtyDevice 99:AddDummyTtyDevice 9C:SetConf 9D:GetConf
            9E:SetCdromIrqAutoAbort 9F:SetMemSize A0:WarmBoot A1:SystemErrorBootOrDiskFailure A2:EnqueueCdIntr
            A3:DequeueCdIntr A4:CdGetLbn A5:CdReadSector A6:CdGetStatus A7:bu_callback_okay A8:bu_callback_err_write
            A9:bu_callback_err_busy AA:bu_callback_err_eject AB:_card_info AC:_card_async_load_directory
            AD:set_card_auto_format AE:bu_callback_err_prev_write AF:card_write_test B2:ioabort_raw B4:GetSystemInfo
            """),
        (0xB0, """
            00:alloc_kernel_memory 01:free_kernel_memory 02:init_timer 03:get_timer 04:enable_timer_irq
            05:disable_timer_irq 06:restart_timer 07:DeliverEvent 08:OpenEvent 09:CloseEvent 0A:WaitEvent
            0B:TestEvent 0C:EnableEvent 0D:DisableEvent 0E:OpenThread 0F:CloseThread 10:ChangeThread 12:InitPad
            13:StartPad 14:StopPad 15:OutdatedPadInitAndStart 16:OutdatedPadGetButtons 17:ReturnFromException
            18:SetDefaultExitFromException 19:SetCustomExitFromException 20:UnDeliverEvent 32:open 33:lseek 34:read
            35:write 36:close 37:ioctl 38:exit 39:isatty 3A:getc 3B:putc 3C:getchar 3D:putchar 3E:gets 3F:puts 40:cd
            41:format 42:firstfile 43:nextfile 44:rename 45:erase 46:undelete 47:AddDevice 48:RemoveDevice
            49:PrintInstalledDevices 4A:InitCard 4B:StartCard 4C:StopCard 4D:_card_info_subfunc 4E:_card_write
            4F:_card_read 50:_new_card 51:Krom2RawAdd 53:Krom2Offset 54:_get_errno 55:_get_error 56:GetC0Table
            57:GetB0Table 58:_card_chan 59:testdevice 5B:ChangeClearPad 5C:_card_status 5D:_card_wait
            """),
        (0xC0, """
            00:EnqueueTimerAndVblankIrqs 01:EnqueueSyscallHandler 02:SysEnqIntRP 03:SysDeqIntRP
            04:get_free_EvCB_slot 05:get_free_TCB_slot 06:ExceptionHandler 07:InstallExceptionHandlers
            08:SysInitMemory 09:SysInitKernelVariables 0A:ChangeClearRCnt 0C:InitDefInt 0D:SetIrqAutoAck
            12:InstallDevices 13:FlushStdInOutPut 1A:set_card_find_mode 1B:KernelRedirect 1C:AdjustA0Table
            1D:get_card_find_mode
            """)
    ];
}
