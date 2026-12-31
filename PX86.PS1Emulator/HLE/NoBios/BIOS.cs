using System.Text;
using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator.HLE.NoBios
{
    // The replacement for the console's 512 KiB BIOS, built from our own source when it is first
    // needed. It holds what programs call: no shell, no pictures, no sound.
    internal static unsafe class BIOS
    {
        private const uint RomBase = 0xBFC00000, FontBase = 0x66000;
        private const int ResidentSize = 0x7200, ResidentAt = 0x20000;
        private static byte[]? image;
        private static int bootConfig;

        internal static byte[] Image => image ??= Build();

        // The replacement goes into ROM with what the program's SYSTEM.CNF asks for.
        internal static void Install(uint events, uint threads, uint stack)
        {
            Image.CopyTo(new Span<byte>(RAM.ROM0, Image.Length));
            uint* config = (uint*)((byte*)RAM.ROM0 + bootConfig);
            config[0] = events;
            config[1] = threads;
            config[2] = stack;
        }

        // By number; what is left out does nothing and returns 0.
        private const string TableA = """
            00:Open 01:Seek 02:Read 03:Write 04:Close 05:Control 06:SystemError 07:IsTerminal 08:GetChar 09:PutC 0A:ToDigit
            0C:StrToUL 0D:StrToL 0E:Abs 0F:Abs 10:AToI 11:AToI 12:AToB 13:SetJmp 14:LongJmp 15:StrCat 16:StrNCat 17:StrCmp
            18:StrNCmp 19:StrCpy 1A:StrNCpy 1B:StrLen 1C:StrChr 1D:StrRChr 1E:StrChr 1F:StrRChr 20:StrPBrk 21:StrSpn
            22:StrCSpn 23:StrTok 24:StrStr 25:ToUpper 26:ToLower 27:BCopy 28:BZero 29:MemCmp 2A:MemCpy 2B:MemSet
            2C:MemMove 2D:MemCmp 2E:MemChr 2F:Random 30:RandomSeed 31:QSort 33:UserAlloc 34:HeapFree 35:LSearch
            36:BSearch 37:CAlloc 38:ReAlloc 39:InitHeap 3A:SystemError 3B:GetChar 3C:PutChar 3D:GetS 3E:PutS 3F:Printf
            40:SystemError 41:LoadTest 42:Load 43:Exec 44:FlushCache 45:InstallExceptionHandlers 46:GpuUpload
            48:GpuControl 49:GpuWord 4A:GpuWords 4B:GpuList 4C:GpuAbort 4D:GpuStatus 4E:GpuSync 51:LoadExec 54:CdInit 55:CardStartUp
            56:CdRemove 5F:CdOpen 60:CdRead 62:CdFirst 63:CdNext 64:CdChangeDir 65:CardOpen 66:CardReadFile
            67:CardWriteFile 69:CardFirst 6A:CardNext 6B:CardErase 6C:CardUndelete 6D:CardFormat 6E:CardRename
            70:CardStartUp 71:CdInit 72:CdRemove 78:CdAsyncSeek 7C:CdAsyncStatus 7E:CdAsyncRead 81:CdAsyncMode 9C:SetConf 9D:GetConf
            9F:SetMem A0:WarmBoot A1:SystemError A2:CdEnqueueOnly A3:CdDequeue A4:CdGetSector A5:CdReadSectors
            A6:CdGetStatus AB:CardInfo AC:CardLoad B4:GetSystemInfo
            """;

        private const string TableB = """
            00:KernelAlloc 01:HeapFree 02:SetRCnt 03:GetRCnt 04:StartRCnt 05:StopRCnt 06:ResetRCnt 07:DeliverEvent
            08:OpenEvent 09:CloseEvent 0A:WaitEvent 0B:TestEvent 0C:EnableEvent 0D:DisableEvent 0E:OpenThread
            0F:CloseThread 10:ChangeThread 12:InitPad 13:StartPad 14:StopPad 15:PadInit 16:PadCombined
            17:ReturnFromException 18:ResetEntryInt 19:HookEntryInt 20:UnDeliverEvent 32:Open 33:Seek 34:Read 35:Write
            36:Close 37:Control 38:SystemError 39:IsTerminal 3A:GetChar 3B:PutC 3C:GetChar 3D:PutChar 3E:GetS 3F:PutS
            40:ChangeDir 41:Format 42:FirstFile 43:NextFile 44:Rename 45:Erase 46:Undelete 47:AddDevice 48:RemoveDevice
            4A:InitCard 4B:StartCard 4C:StopCard 4D:CardInfo 4E:CardWrite 4F:CardRead 50:NewCard 51:FontAddress
            53:FontNumber 54:GetError 55:GetFileError 56:GetTableC 57:GetTableB 58:CardChannel 59:TestDevice
            5B:ChangeClearPad 5C:CardStatus 5D:CardWait
            """;

        private const string TableC = """
            00:InitRCnt 01:InitException 02:SysEnqIntRP 03:SysDeqIntRP 04:FreeEventSlot 05:FreeThreadSlot
            06:ExceptionHandler 07:InstallExceptionHandlers 08:SysInitMemory 0A:ChangeClearRCnt 0C:InitDefInt
            0D:SetIrqAutoAck 12:InitFiles
            """;

        // What the source calls by name in low RAM. The tables, the first exit context, the chain
        // elements and the device table are where the console has them.
        private static readonly (string Name, uint Address)[] Memory =
        [
            ("TableA", 0x200), ("TableC", 0x674), ("TableB", 0x874), ("ExitBuffer", 0x6CF4),
            ("CounterElements", 0x6D58), ("DefaultElement", 0x6D98), ("SystemElement", 0x6DA8),
            ("exitBuffer", 0x6DC0), ("counterAck", 0x6DC4), ("interruptAck", 0x6DD4), ("lastError", 0x6E00),
            ("kernelHeap", 0x6E04), ("userHeap", 0x6E10), ("randomSeed", 0x6E1C), ("tokenNext", 0x6E20),
            ("DEVICES", 0x6EE0),
            ("padBuffer", 0x7200), ("padLength", 0x7208), ("padClear", 0x7210), ("padOn", 0x7214), ("padWord", 0x7218), ("padInternal", 0x7220),
            ("cardState", 0x7280), ("cardBusy", 0x7288), ("cardCommand", 0x728C), ("cardChannel", 0x7290), ("cardSector", 0x7294),
            ("cardBuffer", 0x7298), ("cardLeft", 0x729C), ("cardQuiet", 0x72A0), ("cardSoft", 0x72A4), ("cardPosition", 0x72A8),
            ("cardSum", 0x72AC), ("cardNewOk", 0x72B0), ("cardWait", 0x72B4), ("cardKind", 0x72B8), ("cardActive", 0x72BC),
            ("cardResult", 0x72C0), ("cardFile", 0x72C4), ("cardKnown", 0x72C8), ("cardTemp", 0x7300),
            ("findFile", 0x7380), ("findPattern", 0x73B0), ("findIndex", 0x73D0), ("findSector", 0x73D4), ("findLeft", 0x73D8),
            ("scanSector", 0x73E0), ("scanLeft", 0x73E4), ("scanAt", 0x73E8), ("foundSector", 0x73EC), ("foundSize", 0x73F0),
            ("currentSector", 0x73F4), ("currentSize", 0x73F8),
            ("cdStatus", 0x7400), ("cdParameters", 0x7404), ("cdStarted", 0x7408), ("cdState", 0x740C), ("cdBuffer", 0x7410),
            ("cdCount", 0x7414), ("cdEvents", 0x7418), ("CdElement", 0x7480), ("PadElement", 0x74A8),
            // The exception stack grows down from here: programs' own handlers run on it.
            ("ExceptionStack", 0x85D0), ("FILES", 0x8648),
            ("TOKENS", 0xA0009030), ("DIRECTORY", 0x80009200), ("PATH", 0x80009600), ("PROGRAM", 0x80009680), ("FRAME", 0x80009700),
            ("SECTOR", 0x8000C000)
        ];

        private static byte[] Build()
        {
            GuestCode code = new();
            byte[] resident = code.AddSection(0, ResidentSize);
            byte[] rom = code.AddSection(RomBase, (int)RAM.SIZE_ROM0);
            foreach ((string name, uint address) in Memory) code.Define(name, address);
            code.Define("KernelImage", RomBase + ResidentAt);

            code.Code(0, Kernel.Vectors);
            code.Code(0, ".org 0x200\n" + Table(TableA, 0xC0));
            code.Code(0, Kernel.Dispatchers);
            code.Code(0, ".org 0x674\n" + Table(TableC, 0x20));
            code.Code(0, ".org 0x874\n" + Table(TableB, 0x60));
            code.Code(0, Kernel.Resident);
            code.Code(0, Pads.Resident);
            code.Code(1, Kernel.Rom);
            code.Code(1, Drive.Rom);
            code.Code(1, Files.Rom);
            code.Code(1, Library.Rom);

            StringBuilder ranges = new("FontRanges:\n");
            int glyph = 0;
            foreach ((int first, int last) in Font.Ranges)
            {
                ranges.Append(".half ").Append(first).Append(',').Append(last).Append(',').Append(glyph).Append(",0\n");
                glyph += last - first + 1;
            }
            code.Code(1, ranges.Append(".word 0,0\n").ToString());
            code.Code(1, """
                GetTableB:
                jr ra | li v0, TableB
                GetTableC:
                jr ra | li v0, TableC
                """);
            code.Build();

            resident.CopyTo(rom, ResidentAt);
            Font.Load(rom.AsSpan((int)FontBase));
            bootConfig = (int)(code.Address("BootConfig") - RomBase);
            return rom;
        }

        private static string Table(string entries, int count)
        {
            string[] functions = new string[count];
            Array.Fill(functions, "Nothing");
            foreach (string entry in entries.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                functions[Convert.ToInt32(entry[..2], 16)] = entry[3..];
            return string.Concat(functions.Select(function => ".word " + function + "\n"));
        }
    }
}
