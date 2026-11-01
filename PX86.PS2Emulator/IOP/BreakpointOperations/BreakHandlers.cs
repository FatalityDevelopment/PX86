using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics.Contracts;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {

        private int ScanJumpHLE(int indexOverride = -1, int fncIndexOverride = -1)
        {
            uint magic = 0x41e00000;
            ushort valid = 0x2400;

            int index = -1;
            int fncIndex = -1;

            if (indexOverride < 0)
            {
                index = runState->GlobalIndex;
                ushort validator = (ushort)(execRAM[index + 1] >> 16);
                fncIndex = (int)execRAM[index + 1] & 0xFF;
                if (validator != valid)
                    return 0;
            }
            else
            {
                index = indexOverride;
                fncIndex = fncIndexOverride;
            }

            for (int i = 1; i < 50; i++)
            {
                uint m = execRAM[index - i];
                if (m == magic)
                {
                    index = index - i;
                    uint name1 = execRAM[index + 3];
                    uint name2 = execRAM[index + 4];

                    if ((name1 == 0x69647473) && (name2 == 0x0000006f)) // stdio ("Stdio")
                    {
                        switch (fncIndex)
                        {
                            case 4: return BP_PRINTF();
                        }
                    }
                    if ((name1 == 0x6d737973) && (name2 == 0x00006d65)) // sysmem ("System_Memory_Manager")
                    {
                        switch (fncIndex)
                        {
                            case 14:
                            case 16: return BP_KPRINTF();
                        }
                    }
                    if ((name1 == 0x616d6f69) && (name2 == 0x0000006E)) // ioman ("IO/File_Manager")
                    {
                        switch (fncIndex)
                        {
                            case 4: return BP_IOMAN_OPEN();
                            case 5: return BP_IOMAN_CLOSE();
                            case 6: return BP_IOMAN_READ();
                            case 7: return BP_IOMAN_WRITE();
                            case 8: return BP_IOMAN_LSEEK();
                            case 9: return BP_IOMAN_IOCTL();
                            case 10: return BP_IOMAN_REMOVE();
                            case 11: return BP_IOMAN_MKDIR();
                            case 12: return BP_IOMAN_RMDIR();
                            case 13: return BP_IOMAN_DOPEN();
                            case 14: return BP_IOMAN_DCLOSE();
                            case 15: return BP_IOMAN_DREAD();
                            case 16: return BP_IOMAN_GETSTAT();
                            case 17: return BP_IOMAN_CHSTAT();
                            case 18: return BP_IOMAN_FORMAT();
                            case 20: return BP_IOMAN_ADDDRV();
                            case 21: return BP_IOMAN_DELDRV();
                            // The extended IOMAN (PS2SDK "ioman" table v1.4) keeps the name
                            // "ioman" but carries the iomanX numbers from here on.
                            case 22: return BP_IOMAN_GETDEVTYPE();
                            case 23: return BP_IOMAN_STDIOINIT();
                            case 25: return BP_IOMAN_RENAME();
                            case 26: return BP_IOMAN_CHDIR();
                            case 27: return BP_IOMANX_SYNC();
                            case 28: return BP_IOMANX_MOUNT();
                            case 29: return BP_IOMANX_UNMOUNT();
                            case 30: return BP_IOMANX_LSEEK64();
                            case 31: return BP_IOMANX_DEVCTL();
                            case 32: return BP_IOMANX_SYMLINK();
                            case 33: return BP_IOMANX_READLINK();
                            case 34: return BP_IOMANX_IOCT12();
                        }
                    }
                    if ((name1 == 0x616d6f69) && (name2 == 0x0000786e)) // iomanx
                    {
                        switch (fncIndex)
                        {
                            case 4: return BP_IOMANX_OPEN();
                            case 5: return BP_IOMANX_CLOSE();
                            case 6: return BP_IOMANX_READ();
                            case 7: return BP_IOMANX_WRITE();
                            case 8: return BP_IOMANX_LSEEK();
                            case 9: return BP_IOMANX_IOCTL();
                            case 10: return BP_IOMANX_REMOVE();
                            case 11: return BP_IOMANX_MKDIR();
                            case 12: return BP_IOMANX_RMDIR();
                            case 13: return BP_IOMANX_DOPEN();
                            case 14: return BP_IOMANX_DCLOSE();
                            case 15: return BP_IOMANX_DREAD();
                            case 16: return BP_IOMANX_GETSTAT();
                            case 17: return BP_IOMANX_CHSTAT();
                            case 18: return BP_IOMANX_FORMAT();
                            case 20: return BP_IOMANX_ADDDRV();
                            case 21: return BP_IOMANX_DELDRV();
                            case 22: return BP_IOMANX_GETDEVTYPE();
                            case 23: return BP_IOMANX_STDIOINIT();
                            case 25: return BP_IOMANX_RENAME();
                            case 26: return BP_IOMANX_CHDIR();
                            case 27: return BP_IOMANX_SYNC();
                            case 28: return BP_IOMANX_MOUNT();
                            case 29: return BP_IOMANX_UNMOUNT();
                            case 30: return BP_IOMANX_LSEEK64();
                            case 31: return BP_IOMANX_DEVCTL();
                            case 32: return BP_IOMANX_SYMLINK();
                            case 33: return BP_IOMANX_READLINK();
                            case 34: return BP_IOMANX_IOCT12();
                        }
                    }
                    if ((name1 == 0x64616f6c) && (name2 == 0x65726f63)) // loadcore ("Module_Manager")
                    {
                        switch (fncIndex)
                        {
                            case 6: return BP_LOADCORE_RegisterLibrary();
                            case 7: return BP_LOADCORE_ReleaseLibrary();
                            case 12: return BP_LOADCORE_QueryBootMode();
                            case 16: return BP_LOADCORE_RegisterModule();
                            case 17: return BP_LOADCORE_ReleaseModule();

                            default: return BP_LOADCORE_Unknown(fncIndex);
                        }
                    }
                    if ((name1 == 0x6c646f6d) && (name2 == 0x0064616f)) // modload ("Moldule_File_Loader")
                    {
                        switch (fncIndex)
                        {
                            case 7: return BP_MODLOAD_LoadStartModule();
                            case 8: return BP_MODLOAD_StartModuleBuffer();
                            case 10: return BP_MODLOAD_LoadModuleBuffer();
                            case 15: return BP_MODLOAD_IsIllegalBootDevice();

                            default: return BP_MODLOAD_Unkown(fncIndex);
                        }
                    }
                    if ((name1 == 0x63666973) && (name2 == 0x0000646d)) // sifcmd ("IOP_SIF_rpc_interface")
                    {
                        switch (fncIndex)
                        {
                            case 22: return BP_SIFCMD_RpcLoop();
                            default: return BP_SIFCMD_RpcUnkown(fncIndex);
                        }
                    }
                    if ((name1 == 0x68626D6C) && (name2 == 0x006B6361)) // lmbhack
                    {
                        switch (fncIndex)
                        {
                            case 0: return BP_LMBHACK_Dispatch();
                            case 1: return BP_LMBHACK_LoadModule();
                            case 2: return BP_LMBHACK_StartModule();
                            case 3: return BP_LMBHACK_Reserved();
                        }
                    }
                    /*
                    string uName = ReadIOPString(((uint)index + 3) << 2, 8);
                    if (uName != "intrman")
                        ConsoleOutput.PrintLine(ConsoleColor.Magenta, $"Unknown Module: fnc={fncIndex} name={uName}");
                    */
                    break;
                }
            }

            return 0;
        }
        // ==================================================================================
        // SifCMD hooks

        public int BP_SIFCMD_RpcLoop()
        {
            /*
            ref SifRpcDataQueue rpcQueue = ref Unsafe.As<uint, SifRpcDataQueue>(ref RAM.IOP[GPr[4].u32 >> 2]);

            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[SIFCMD] RpcLoop: [DataQueu] PC={Position:X8} threadId={rpcQueue.threadId:X8} active={rpcQueue.active:X8} link={rpcQueue.link:X8} next={rpcQueue.next:X8} key={rpcQueue.key:X8}");

            if (rpcQueue.link != 0)
            {
                ref SifRpcServerData rpcData = ref rpcQueue.Link;

                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[SIFCMD] RpcLoop: [ServerData] sid={rpcData.sId:X8} func={rpcData.func:X8} buf={rpcData.buf:X8} size={rpcData.size:X8}");

            }
            */
            return 0;
        }
        public int BP_SIFCMD_RpcUnkown(int fncIndex)
        {
            //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[SIFCMD] fnc[{fncIndex}]: {GPr[4].u32:X8} {GPr[5].u32:X8} {GPr[6].u32:X8} {GPr[7].u32:X8}");

            return 0;
        }

        // ==================================================================================
        // Modload hooks
        public int BP_MODLOAD_Unkown(int fncIndex)
        {
            //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[MODLOAD] fnc[{fncIndex}]: {GPr[4].u32:X8} {GPr[5].u32:X8} {GPr[6].u32:X8} {GPr[7].u32:X8}");

            return 0;
        }
        public int BP_MODLOAD_IsIllegalBootDevice()
        {
            //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[MODLOAD] IsIllegalBootDevice: path={ReadIOPString(GPr[4].u32)}");

            return 0;
        }
        public int BP_MODLOAD_LoadStartModule()
        {
            //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[MODLOAD] LoadStartModule: name={ReadIOPString(GPr[4].u32)} argLen={GPr[5].u32} args={ReadIOPString(GPr[6].u32)} resultDst={GPr[2].u32}");

            return 0;
        }
        public int BP_MODLOAD_StartModuleBuffer()
        {
            /*
            int modid = (int)GPr[2].u32;
            if (modid < 0)
                return 0;

            GPr[4].u32 = (uint)modid;
            GPr[5].u32 = 0;
            GPr[6].u32 = 0;
            GPr[7].u32 = 0;

            uint sp = GPr[29].u32;
            RAM.IOP[((sp + 0x10) & 0x1FFFFF) >> 2] = (sp - 0x40) & 0x1FFFFF;

            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[MODLOAD] StartModule: modId={modid:X8}");
            */
            return 0;
        }
        public int BP_MODLOAD_LoadModuleBuffer()
        {
            /*
            uint rpcNum = GPr[4].u32;

            if (rpcNum == 6) // SifExecModuleBuffer -> LMB Patch
            {
                uint argBuf = GPr[5].u32;
                uint modPtr = ReadUnalignedIOP32(argBuf);
                GPr[4].u32 = modPtr; // rewrite arg: buffer pointer

                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[MODLOAD] LoadModuleBuffer: Rpc={rpcNum} argBuf={argBuf:X8} modPtr={modPtr:X8}");
            }
            */
            return 0;
        }

        // ==================================================================================
        // Core debug hooks
        public int BP_PRINTF()
        {
            PrintF();
            GPr[2].s32 = 0;
            return 1;
        }

        public int BP_KPRINTF()
        {
            KPrintF();
            GPr[2].s32 = 0;
            return 1;
        }

        // ==================================================================================
        // Ioman Handlers

        private readonly Dictionary<int, (FileStream Stream, int Flags)> _iomanFiles = new();
        // Keep HLE descriptors outside the guest IOMAN descriptor table.
        private int _nextIomanFd = 0x10000;

        public int BP_IOMAN_OPEN()
        {
            uint pathPtr = GPr[4].u32;
            int flags = GPr[5].s32;
            string path = ReadIOPString(pathPtr);

            ConsoleOutput.PrintLine(ConsoleColor.Green, $"[IOMAN] open \"{path}\" flags=0x{flags:X8} calledFro={Position:X8} ReturnTo={GPr[31].u32:X8}");

            if (!IsHostPath(path))
                return 0;


            if (!hw.FILEIO.TryOpenHostStream(path, flags, out FileStream stream))
            {
                GPr[2].s32 = -1;
                return 1;
            }

            while (_iomanFiles.ContainsKey(_nextIomanFd))
                _nextIomanFd = _nextIomanFd == int.MaxValue ? 0x10000 : _nextIomanFd + 1;
            int fd = _nextIomanFd;
            _nextIomanFd = fd == int.MaxValue ? 0x10000 : fd + 1;
            _iomanFiles[fd] = (stream, flags);

            GPr[2].s32 = fd;
            return 1;
        }

        public int BP_IOMAN_CLOSE()
        {
            int fd = GPr[4].s32;

            //ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, $"[IOMAN] close fd={fd}");

            if (!_iomanFiles.Remove(fd, out var file))
                return 0;
            try { file.Stream.Dispose(); GPr[2].s32 = 0; }
            catch (IOException) { GPr[2].s32 = -1; }
            return 1;
        }

        public int BP_IOMAN_READ()
        {
            int fd = GPr[4].s32;
            uint dst = GPr[5].u32;
            int size = GPr[6].s32;

           //ConsoleOutput.PrintLine(ConsoleColor.Green, $"[IOMAN] Read dst=0x{dst:X8} size={size} fd={fd}");

            if (!_iomanFiles.TryGetValue(fd, out var file))
                return 0;

            if (size < 0 || !file.Stream.CanRead)
            {
                GPr[2].s32 = -1;
                return 1;
            }

            int count = 0;
            Span<byte> ram = MemoryMarshal.AsBytes(RAM.IOP.AsSpan());
            try
            {
                while (count < size)
                {
                    int physical = (int)((dst + (uint)count) & 0x1FFFFF);
                    int read = file.Stream.Read(ram.Slice(physical, Math.Min(size - count, ram.Length - physical)));
                    if (read == 0) break;
                    InvalidateICacheWriteRange(physical >> 2, ((physical & 3) + read + 3) >> 2);
                    count += read;
                }
            }
            catch (IOException) { if (count == 0) count = -1; }

            //if (count >= 4)
            //{
            //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[IOMAN] Read dst=0x{dst:X8}: {ReadIOP8(dst):X2} {ReadIOP8(dst + 1):X2} {ReadIOP8(dst + 2):X2} {ReadIOP8(dst + 3):X2}");
            //}

            GPr[2].s32 = count;
            return 1;
        }

        public int BP_IOMAN_WRITE()
        {
            int fd = GPr[4].s32;
            uint src = GPr[5].u32;
            int size = GPr[6].s32;

            if (size < 0)
            {
                GPr[2].s32 = -1;
                return 1;
            }

            if (_iomanFiles.TryGetValue(fd, out var file))
            {
                if (!file.Stream.CanWrite) { GPr[2].s32 = -1; return 1; }
                int count = 0;
                ReadOnlySpan<byte> ram = MemoryMarshal.AsBytes(RAM.IOP.AsSpan());
                try
                {
                    if ((file.Flags & 0x100) != 0) file.Stream.Seek(0, SeekOrigin.End);
                    while (count < size)
                    {
                        int physical = (int)((src + (uint)count) & 0x1FFFFF);
                        int chunk = Math.Min(size - count, ram.Length - physical);
                        file.Stream.Write(ram.Slice(physical, chunk));
                        count += chunk;
                    }
                }
                catch (IOException) { if (count == 0) count = -1; }
                GPr[2].s32 = count;
                return 1;
            }

            /*
              fd == 0 -> stdin
              fd == 1 -> stdout
              fd == 2 is often stderr, but real IOMAN can also assign it to an
              opened device file. Do not consume unknown fd 2 writes here; let
              mcman/mcserv handle them or file data gets printed as stderr.
            */

            switch (fd)
            {
                case 0: // stdin
                    ConsoleOutput.PrintLine(ConsoleColor.Green, $"[IOMAN] write fd={fd} src=0x{src:X8} size={size}");
                    return 0;
                case 1: // stdout
                    printfAccum += ReadIOPString(GPr[5].u32, size);
                    GPr[2].s32 = size;
                    return 1;
                default:
                    ConsoleOutput.PrintLine(ConsoleColor.Green, $"[IOMAN] write fd={fd} src=0x{src:X8} size={size}");
                    return 0;
            }

        }

        public int BP_IOMAN_LSEEK()
        {
            int fd = GPr[4].s32;
            int offset = GPr[5].s32;
            int whence = GPr[6].s32;

            //ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, $"[IOMAN] lseek fd={fd} off={offset} whence={whence}");

            if (!_iomanFiles.TryGetValue(fd, out var file))
                return 0;
            try
            {
                long target = whence switch
                {
                    0 => offset,
                    1 => file.Stream.Position + offset,
                    2 => file.Stream.Length + offset,
                    _ => -1
                };
                GPr[2].s32 = target < 0 || target > int.MaxValue ? -1 : (int)file.Stream.Seek(target, SeekOrigin.Begin);
            }
            catch (IOException) { GPr[2].s32 = -1; }
            return 1;
        }

        public int BP_IOMAN_GETSTAT() => GetHostStat(false);

        private int GetHostStat(bool extended)
        {
            uint pathPtr = GPr[4].u32;
            uint statPtr = GPr[5].u32;
            if (!IsHostPath(pathPtr)) return 0;
            string path = ReadIOPString(pathPtr);

            //ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, $"[IOMAN] GetStat path=\"{path}\" statPtr=0x{statPtr:X8}");

            if (!IsHostPath(path))
                return 0;

            if (!hw.FILEIO.TryGetHostInfo(path, out FileSystemInfo info))
            {
                GPr[2].s32 = -1;
                return 1;
            }

            try
            {
                Span<byte> stat = stackalloc byte[extended ? 64 : 40];
                stat.Clear();
                bool directory = info is DirectoryInfo;
                uint mode = extended ? (directory ? 0x1000u : 0x2000u) : (directory ? 0x20u : 0x10u);
                mode |= (info.Attributes & FileAttributes.ReadOnly) != 0 ? 5u : 7u;
                ulong length = directory ? 0 : (ulong)((FileInfo)info).Length;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(stat, mode);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(stat[8..], (uint)length);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(stat[36..], (uint)(length >> 32));
                WriteHostStatTime(stat[12..20], info.CreationTime);
                WriteHostStatTime(stat[20..28], info.LastAccessTime);
                WriteHostStatTime(stat[28..36], info.LastWriteTime);
                WriteIopFileBytes(statPtr, stat);
                GPr[2].s32 = 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { GPr[2].s32 = -1; }
            return 1;
        }

        public int BP_IOMAN_IOCTL() => 0;
        public int BP_IOMAN_ADDDRV() => 0;
        public int BP_IOMAN_DELDRV() => 0;
        public int BP_IOMAN_REMOVE() => 0;
        public int BP_IOMAN_MKDIR() => 0;
        public int BP_IOMAN_RMDIR() => 0;
        public int BP_IOMAN_DOPEN() => 0;
        public int BP_IOMAN_DCLOSE() => 0;
        public int BP_IOMAN_DREAD() => 0;
        public int BP_IOMAN_CHSTAT() => 0;
        public int BP_IOMAN_FORMAT() => 0;
        public int BP_IOMAN_GETDEVTYPE() => 0;
        public int BP_IOMAN_STDIOINIT() => 0;
        public int BP_IOMAN_RENAME() => 0;
        public int BP_IOMAN_CHDIR() => 0;

        // ==================================================================================
        // Iomanx Handlers
        public int BP_IOMANX_OPEN() => BP_IOMAN_OPEN();
        public int BP_IOMANX_CLOSE() => BP_IOMAN_CLOSE();
        public int BP_IOMANX_READ() => BP_IOMAN_READ();
        public int BP_IOMANX_WRITE() => BP_IOMAN_WRITE();
        public int BP_IOMANX_LSEEK() => BP_IOMAN_LSEEK();
        public int BP_IOMANX_GETSTAT() => GetHostStat(true);

        public int BP_IOMANX_IOCTL() => 0;
        public int BP_IOMANX_REMOVE() => 0;
        public int BP_IOMANX_MKDIR() => 0;
        public int BP_IOMANX_RMDIR() => 0;
        public int BP_IOMANX_DOPEN() => 0;
        public int BP_IOMANX_DCLOSE() => 0;
        public int BP_IOMANX_DREAD() => 0;
        public int BP_IOMANX_CHSTAT() => 0;
        public int BP_IOMANX_FORMAT() => 0;
        public int BP_IOMANX_ADDDRV() => 0;
        public int BP_IOMANX_DELDRV() => 0;
        public int BP_IOMANX_GETDEVTYPE() => 0;
        public int BP_IOMANX_STDIOINIT() => 0;
        public int BP_IOMANX_RENAME() => 0;
        public int BP_IOMANX_CHDIR() => 0;
        public int BP_IOMANX_SYNC() => 0;
        // mount(fsname, devname, flag, arg, arglen): e.g. mount("pfs0:", "hdd0:PP.xxx", ...).
        // Logged on entry, then the guest's own iomanX runs it.
        public int BP_IOMANX_MOUNT()
        {
            ConsoleOutput.PrintLine(ConsoleColor.Green,
                $"[IOMAN] mount \"{ReadIOPString(GPr[4].u32)}\" <- \"{ReadIOPString(GPr[5].u32)}\" flag=0x{GPr[6].u32:X8} calledFro={Position:X8} ReturnTo={GPr[31].u32:X8}");
            return 0;
        }

        public int BP_IOMANX_UNMOUNT()
        {
            ConsoleOutput.PrintLine(ConsoleColor.Green,
                $"[IOMAN] umount \"{ReadIOPString(GPr[4].u32)}\" calledFro={Position:X8} ReturnTo={GPr[31].u32:X8}");
            return 0;
        }

        public int BP_IOMANX_LSEEK64() => 0;

        // devctl(name, cmd, arg, arglen, buf, buflen): hdd0:/pfs0: control (format, status, ...).
        public int BP_IOMANX_DEVCTL()
        {
            ConsoleOutput.PrintLine(ConsoleColor.Green, $"[IOMAN] devctl \"{ReadIOPString(GPr[4].u32)}\" cmd=0x{GPr[5].u32:X8} arglen={GPr[7].u32} calledFro={Position:X8} ReturnTo={GPr[31].u32:X8}");
            return 0;
        }
        public int BP_IOMANX_SYMLINK() => 0;
        public int BP_IOMANX_READLINK() => 0;
        public int BP_IOMANX_IOCT12() => 0;

        // ==================================================================================
        // Loadcore Handlers
        public readonly Dictionary<string, Dictionary<int, uint>> iopExports = new(StringComparer.OrdinalIgnoreCase);

        public int BP_LOADCORE_RegisterLibrary() // RegisterLibrary
        {

            uint table = GPr[4].u32;

            string name = "";
            for (uint i = 0; i < 8; i++)
            {
                uint a = table + 0x0Cu + i;
                byte b = (byte)(RAM.IOP[(a & 0x001FFFFCu) >> 2] >> (int)((a & 3u) << 3));

                if (b == 0)
                    break;

                name += (char)b;
            }

            uint header0 = RAM.IOP[(table & 0x001FFFFCu) >> 2];
            uint next = RAM.IOP[((table + 0x04u) & 0x001FFFFCu) >> 2];
            uint versionWord = RAM.IOP[((table + 0x08u) & 0x001FFFFCu) >> 2];

            if (string.IsNullOrEmpty(name))
            {
                //ConsoleOutput.PrintLine(ConsoleColor.DarkGray, $"[LOADCORE] RegisterLibrary: empty-name table=0x{table:X8} hdr=0x{header0:X8} next=0x{next:X8} ver=0x{versionWord:X8}");
                return 0;
            }

            if (!iopExports.TryGetValue(name, out var exports))
            {
                exports = new Dictionary<int, uint>();
                iopExports[name] = exports;
            }

            for (int index = 0; index < 256; index++)
            {
                uint fnAddr = RAM.IOP[((table + 0x14u + ((uint)index * 4u)) & 0x001FFFFCu) >> 2];

                if (fnAddr == 0x00000000 || fnAddr == 0xFFFFFFFF || fnAddr == 0x41E00000)
                    break;

                exports[index] = fnAddr;

                //ConsoleOutput.PrintLine(ConsoleColor.DarkGray, $"[LOADCORE] RegisterLibrary: {name} idx={index} fn=0x{fnAddr:X8}");
            }

            return 0;
        }
        public int BP_LOADCORE_ReleaseLibrary() // ReleaseLibrary
        {
            uint table = GPr[4].u32;

            string name = "";
            for (uint i = 0; i < 8; i++)
            {
                uint a = table + 0x0Cu + i;
                byte b = (byte)(RAM.IOP[(a & 0x001FFFFCu) >> 2] >> (int)((a & 3u) << 3));

                if (b == 0)
                    break;

                name += (char)b;
            }

            uint header0 = RAM.IOP[(table & 0x001FFFFCu) >> 2];
            uint next = RAM.IOP[((table + 0x04u) & 0x001FFFFCu) >> 2];
            uint versionWord = RAM.IOP[((table + 0x08u) & 0x001FFFFCu) >> 2];

            if (string.IsNullOrEmpty(name))
            {
                //ConsoleOutput.PrintLine(ConsoleColor.DarkGray, $"[LOADCORE] ReleaseLibrary: empty-name table=0x{table:X8} hdr=0x{header0:X8} next=0x{next:X8} ver=0x{versionWord:X8}");
                return 0;
            }

            if (iopExports.Remove(name))
            {
                //ConsoleOutput.PrintLine(ConsoleColor.DarkGray, $"[LOADCORE] ReleaseLibrary: {name}");
            }
            else
            {
                //ConsoleOutput.PrintLine(ConsoleColor.DarkGray, $"[LOADCORE] ReleaseLibrary: {name} not tracked");
            }

            return 0;
        }

        public int BP_LOADCORE_QueryBootMode()
        {
            int mode = GPr[4].s32;
            //ConsoleOutput.PrintLine(ConsoleColor.Magenta, $"[LOADCORE] QueryBootMode: mode={mode}");

            if (mode != 3) return 0;

            uint ra = GPr[31].u32;
            uint entryPtr = ra - 0x18;
            if ((RAM.IOP[entryPtr >> 2]) != 0x27bdffd0) return 0;

            uint ModulePtr = ra - 0x48;
            uint ModuleName = RAM.IOP[(ModulePtr + 0x04) >> 2];
            uint ModuleEntry = RAM.IOP[(ModulePtr + 0x18) >> 2];

            if (entryPtr != ModuleEntry) return 0;
            /*
            ConsoleOutput.PrintLine(ConsoleColor.Magenta, $"   Return Address: {ra:X8}");
            ConsoleOutput.PrintLine(ConsoleColor.Magenta, $"        ModulePtr: {ModulePtr:X8}");
            ConsoleOutput.PrintLine(ConsoleColor.Magenta, $"       ModuleName: {ReadIOPString(ModuleName)}");
            */
            if (ReadIOPString(ModuleName) == "LoadModuleByEE")
            {
                uint ptr = ra >> 2;
                int r = LMBHack_Install(ModulePtr);
                if (r == -1)
                {
                    IOP.DumpMemory("dumps\\lmbfail");
                    ConsoleOutput.PrintLine(ConsoleColor.Red, $"LMBHack Install Failed. PC={Position:X8} RA={GPr[(int)GprRegs.ra].u32:X8} ModPtr={ModulePtr:X8} ModEntry={ModuleEntry:X8}");
                }
                if (r == -2)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"LMBHack install rejected, custom loader in use");
                }
            }

            return 0;
        }
        public int BP_LOADCORE_RegisterModule() // RegisterModule
        {
            //ref ModuleInfo modInfo = ref Unsafe.As<uint, ModuleInfo>(ref RAM.IOP[GPr[4].u32 >> 2]);

            //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[LOADCORE] RegisterModule: {modInfo.Name} ver={modInfo.version}");

            return 0;
        }
        public int BP_LOADCORE_ReleaseModule() // ReleaseModule
        {
            //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[LOADCORE] ReleaseModule: {GPr[4].u32:X8} {GPr[5].u32:X8} {GPr[6].u32:X8} {GPr[7].u32:X8}");


            return 0;
        }

        public int BP_LOADCORE_Unknown(int fncIndex)
        {
            //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[LOADCORE] Unknown [{fncIndex}]: {GPr[4].u32:X8} {GPr[5].u32:X8} {GPr[6].u32:X8} {GPr[7].u32:X8}");


            return 0;
        }
        // ==================================================================================
        // LMB Hack
        public int LMBHack_Install(uint lmbEE_Ptr)
        {
            uint[] lmbHackModule = {0x10000007, 0x00000000, 0x41E00000, 0x00000000, 0x00000000, 0x68626D6C, 0x006B6361, 0x00000000, 0x08006CCC, 0x24000000, 0x08006CCC, 0x24000001, 0x08006CCC, 0x24000002, 0x08006CCC, 0x24000003, 0x1000FFFF };

            uint ptr = lmbEE_Ptr >> 2;

            while ((ptr < (0x00200000 >> 2)) && !((RAM.IOP[ptr] == 0x27bdffe8) && ((RAM.IOP[ptr + 1] & 0xFFFF0000) == 0x2c820000)))
            {
                if ((RAM.IOP[ptr] == 0x10000007) && (RAM.IOP[ptr + 2] == 0x41E00000))
                    return 1;
                ptr++;
            }
            if (ptr >= (0x00200000 >> 2)) return -1;
            if ((RAM.IOP[ptr + 1] & 0x0000FFFF) > 0x0006)
                return -2;

            int hi = (short)RAM.IOP[ptr + 7] << 16;
            short lo = (short)RAM.IOP[ptr + 9];

            ConsoleOutput.PrintLine(ConsoleColor.Magenta, $"Installing LMB Hack hi={hi:X8} lo={lo:X8} ptr=[{hi + lo:X8}]");

            uint p = ptr;
            for (int i = 0; i < 17; i++)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Magenta, $"    LMB Scanned: {(p + i) << 2:X8} {RAM.IOP[p + i]:X8} {R3000A.Disassemble(RAM.IOP[p + i])}");
            }

            p = ptr;
            for (int i = 0; i < 17; i++)
            {
                RAM.IOP[p + i] = lmbHackModule[i];
                if (i == 3) RAM.IOP[p + 3] = (uint)(hi + lo);
                InvalidateICacheWrite((int)(p + i), RAM.IOP);

                ConsoleOutput.PrintLine(ConsoleColor.Magenta, $"    LMB Injected: {(p + i) << 2:X8} {RAM.IOP[p + i]:X8} {R3000A.Disassemble(RAM.IOP[p + i])}");
            }

            return 0;
        }
        public uint LMBHack_GetModLoadTable()
        {
            uint modLoadPtr = FindModule("Moldule_File_loader");
            if (modLoadPtr == 0) return 0;
            
            uint modLoadEntry = RAM.IOP[(modLoadPtr + 0x18) >> 2];

            int hi = (short)RAM.IOP[(modLoadEntry + 0x04) >> 2];
            int lo = (short)RAM.IOP[(modLoadEntry + 0x08) >> 2];
            uint modLoadTable = (uint)((int)(hi << 16) + lo) + 0x14;

            return modLoadTable;
        }
        public int BP_LMBHACK_Dispatch()
        {
            uint lmbModPtr = (uint)(runState->GlobalIndex - 6);

            uint rpcNum = GPr[(int)GprRegs.a0].u32;
            uint fncTable = RAM.IOP[lmbModPtr + 1];
            uint funcPtr = RAM.IOP[(fncTable >> 2) + rpcNum];

            RAM.IOP[lmbModPtr + 5] = GPr[(int)GprRegs.ra].u32;

            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[LMBHACK] Dispatch: Rpc={rpcNum} fncTable={fncTable:X8} Fnc={(rpcNum < 6 ? funcPtr : 0):X8} Ra={GPr[(int)GprRegs.ra].u32:X8}");

            if (rpcNum < 6)
            {
                GPr[(int)GprRegs.a0].u32 = GPr[(int)GprRegs.a1].u32;

                runState->redirectAddress = funcPtr;
                return 2;
            }
            else if (rpcNum == 6)
            {
                uint argBuf = GPr[(int)GprRegs.a1].u32;
                uint modPtr = RAM.IOP[(argBuf & 0x001FFFFFu) >> 2];

                RAM.IOP[lmbModPtr + 2] = modPtr;


                uint modLoadTable = LMBHack_GetModLoadTable();
                if (modLoadTable == 0)
                {
                    GPr[(int)GprRegs.v0].u32 = 0;
                    return 1;
                }

                uint loadModBufPtr = RAM.IOP[(modLoadTable >> 2) + 10];

                GPr[(int)GprRegs.a0].u32 = modPtr;
                GPr[(int)GprRegs.ra].u32 = ((uint)runState->GlobalIndex << 2) + 8;
                runState->redirectAddress = loadModBufPtr;

                ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[LMBHACK] Dispatch: Redirecting->{loadModBufPtr:X8} Return To->{GPr[(int)GprRegs.ra].u32:X8}");
                return 2;
            }
            else if (rpcNum == 7)
            {

            }

            GPr[(int)GprRegs.v0].u32 = 0;
            return 1;
        }
        public int BP_LMBHACK_LoadModule()
        {
            uint lmbModPtr = (uint)(runState->GlobalIndex - 8);

            int modId = GPr[(int)GprRegs.v0].s32;

            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[LMBHACK] LoadModule: modId={modId}");
            if (modId < 0) return 0;

            RAM.IOP[lmbModPtr + 2] = (uint)modId;


            uint modLoadTable = LMBHack_GetModLoadTable();
            if (modLoadTable == 0)
            {
                GPr[(int)GprRegs.v0].u32 = 0;
                return 1;
            }

            uint startModBufPtr = RAM.IOP[(modLoadTable >> 2) + 8];

            GPr[(int)GprRegs.a0].u32 = (uint)modId;
            GPr[(int)GprRegs.a1].u32 = 0;
            GPr[(int)GprRegs.a2].u32 = 0;
            GPr[(int)GprRegs.a3].u32 = 0;

            //uint sp = GPr[(int)GprRegs.sp].u32;
            //RAM.IOP[((sp + 0x10) & 0x001FFFFF) >> 2] = (sp - 0x40) & 0x001FFFFF;

            GPr[(int)GprRegs.ra].u32 = ((uint)runState->GlobalIndex << 2) + 8;
            runState->redirectAddress = startModBufPtr;

            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[LMBHACK] LoadModule: Redirecting->{startModBufPtr:X8} Return To->{GPr[(int)GprRegs.ra].u32:X8}");
            return 2;
        }
        public int BP_LMBHACK_StartModule()
        {
            uint lmbModPtr = (uint)(runState->GlobalIndex - 10);
            uint modId = RAM.IOP[lmbModPtr + 2];
            uint returnAddress = RAM.IOP[lmbModPtr + 5];

            GPr[(int)GprRegs.v0].u32 = modId;
            GPr[(int)GprRegs.ra].u32 = returnAddress;

            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[LMBHACK] StartModule: modId={modId} Returning To->{GPr[(int)GprRegs.ra].u32}");
            return 1;
        }
        public int BP_LMBHACK_Reserved()
        {
            uint lmbModPtr = (uint)(runState->GlobalIndex - 12);

            return 0;
        }
        // ==================================================================================
        // Bios Handlers
        public int BP_BIOS_LOAD_MODULE() => 0;
        public int BP_BIOS_START_MODULE() => 0;
        public int BP_BIOS_STOP_MODULE() => 0;
        public int BP_BIOS_PRINT() => 0;
        public int BP_BIOS_EXCEPTION() => 0;

        // ==================================================================================
        // Structures
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct ModuleInfo
        {
            public uint next;
            public uint name;

            public ushort version;
            public ushort newFlags;
            public ushort id;
            public ushort flags;

            public uint entry;
            public uint gp;

            public uint text_start;
            public uint text_size;
            public uint data_size;
            public uint bss_size;

            public uint unused1;
            public uint unused2;
            public ref ModuleInfo Next
            {
                get
                {
                    int index = (int)(next / 4);
                    return ref Unsafe.As<uint, ModuleInfo>(ref RAM.IOP[index]);
                }
            }

            public string Name
            {
                get
                {
                    fixed (uint* basePtr = RAM.IOP)
                    {
                        string ret = "";

                        byte* b = (byte*)basePtr + name;
                        int i = 0;
                        while (b[i] != 0)
                        {
                            ret += (char)b[i];
                            i++;
                        }

                        return ret;
                    }
                }
            }

        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct IOPModuleID
        {
            public char* name;
            public ushort version;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct tagLC_Internals
        {

        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct SifRpcDataQueue
        {
            public int threadId;

            public uint active; // SifRpcServerData_t *active
            public uint link;   // SifRpcServerData_t *link
            public uint next;   // SifRpcDataQueue_t *next

            public int key;


            public ref SifRpcServerData Active { get { return ref Unsafe.As<uint, SifRpcServerData>(ref RAM.IOP[(int)(active >> 2)]); } }
            public ref SifRpcServerData Link { get { return ref Unsafe.As<uint, SifRpcServerData>(ref RAM.IOP[(int)(link >> 2)]); } }
            public ref SifRpcDataQueue Next { get { return ref Unsafe.As<uint, SifRpcDataQueue>(ref RAM.IOP[(int)(next >> 2)]); } }

        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct SifRpcServerData
        {
            public int sId;
            public uint func;  // SifRpcFunc_t func
            public uint buf;   // void *buf

            public int size;

            public uint link;  // SifRpcServerData_t *link
            public uint next;  // SifRpcServerData_t *next

            public uint qBase; // SifRpcDataQueue_t *base

            public uint cfunc; // SifRpcFunc_t cfunc
            public uint cbuf;  // void *cbuf

            public uint pdata; // void *pdata
        }

        // ==================================================================================
        // Helpers


        public uint FindModule(string moduleName)
        {
            uint ptr = 0x800;
            while (ptr != 0)
            {
                uint ptr2 = RAM.IOP[(ptr + 4) >> 2];
                if (ptr2 == 0)
                    return 0;

                string entryName = ReadString(ptr2);
                if (entryName == moduleName)
                    return ptr;

                ptr = RAM.IOP[ptr >> 2];
            }

            return 0;
        }

        public unsafe string ReadString(uint addr)
        {
            byte* mem8 = null;
            uint bAddr = 0;
            uint pAddr = 0;
            string ret = "";

            tlb.TranslateAddress(addr, ref bAddr, ref pAddr, ref mem8);

            while (mem8[pAddr] != 0)
            {
                ret += (char)mem8[pAddr];
                pAddr++;
            }

            return ret;
        }
        private bool IsHostPath(uint address)
        {
            if ((ReadIOP8(address) | 0x20) != 'h' || (ReadIOP8(address + 1) | 0x20) != 'o' ||
                (ReadIOP8(address + 2) | 0x20) != 's' || (ReadIOP8(address + 3) | 0x20) != 't') return false;
            byte suffix = ReadIOP8(address + 4);
            return suffix == ':' || (suffix == '0' || suffix == '1') && ReadIOP8(address + 5) == ':';
        }

        private static bool IsHostPath(string path)
        {
            return path.StartsWith("host:", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith("host0:", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith("host1:", StringComparison.OrdinalIgnoreCase);
        }
        public string ReadIOPString(uint addr, int max = 256)
        {
            if (max <= 0) return string.Empty;
            ReadOnlySpan<byte> ram = MemoryMarshal.AsBytes(RAM.IOP.AsSpan());
            int start = (int)(addr & 0x1FFFFF);
            max = Math.Min(max, ram.Length);
            ReadOnlySpan<byte> first = ram.Slice(start, Math.Min(max, ram.Length - start));
            int zero = first.IndexOf((byte)0);
            if (zero >= 0) return Encoding.ASCII.GetString(first[..zero]);
            if (first.Length == max) return Encoding.ASCII.GetString(first);
            ReadOnlySpan<byte> second = ram[..(max - first.Length)];
            zero = second.IndexOf((byte)0);
            if (zero >= 0) second = second[..zero];
            return string.Concat(Encoding.ASCII.GetString(first), Encoding.ASCII.GetString(second));
        }
        private void WriteIOPString(uint addr, string str)
        {
            if (str == null)
                str = string.Empty;

            for (int i = 0; i < str.Length; i++)
                WriteIOP8(addr + (uint)i, (byte)str[i]);

            // Null terminator
            WriteIOP8(addr + (uint)str.Length, 0);
        }

        private byte ReadIOP8(uint addr)
        {
            uint phys = addr & 0x001FFFFF;
            uint word = RAM.IOP[phys >> 2];
            int shift = (int)((phys & 3) * 8);
            return (byte)((word >> shift) & 0xFF);
        }

        private uint ReadUnalignedIOP32(uint addr)
        {
            byte b1 = ReadIOP8(addr);
            byte b2 = ReadIOP8(addr + 1);
            byte b3 = ReadIOP8(addr + 2);
            byte b4 = ReadIOP8(addr + 3);

            return (((uint)b4 << 24) & ((uint)b3 << 16) & ((uint)b2 << 8) & (uint)b1);
        }

        private void WriteIOP8(uint addr, byte value)
        {
            uint phys = addr & 0x001FFFFF;
            int index = (int)(phys >> 2);
            int shift = (int)((phys & 3) * 8);

            uint mask = 0xFFu << shift;
            RAM.IOP[index] = (RAM.IOP[index] & ~mask) | ((uint)value << shift);
            InvalidateICacheWrite(index);
        }

        private void WriteIOP32(uint addr, uint value)
        {
            uint phys = addr & 0x001FFFFF;
            RAM.IOP[phys >> 2] = value;
            InvalidateICacheWrite((int)(phys >> 2));
        }
    }
}
