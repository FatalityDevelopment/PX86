using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace PX86.PS2Emulator.EE
{
    public partial class EE
    {
        public byte getBreakPoint(uint Address)
        {
            return eeBreakPoints[Address / 4];
        }
        public void setBreakPoint(uint Address, byte Value)
        {
            eeBreakPoints[Address / 4] = Value;
        }

        public void addMemoryWatch(uint Address, bool isRead, bool isWrite, bool stopExec, bool logIt)
        {
            int index = -1;
            for (int i = 0; i < memWatch.Length; i++)
            {
                if (memWatch[i].Address == Address)
                {
                    memWatch[i].isRead = isRead;
                    memWatch[i].isWrite = isWrite;
                    memWatch[i].stopExec = stopExec;
                    memWatch[i].logIt = logIt;
                    return;
                }
            }
            var newWatch = new MemoryWatcher
            {
                Address = Address,
                isRead = isRead,
                isWrite = isWrite,
                stopExec = stopExec,
                logIt = logIt
            };

            Array.Resize(ref memWatch, memWatch.Length + 1);
            memWatch[memWatch.Length - 1] = newWatch;
        }
        public void removeMemoryWatch(uint Address)
        {
            int index = -1;
            for (int i = 0; i < memWatch.Length; i++)
            {
                if (memWatch[i].Address == Address)
                {
                    index = i;
                    break;
                }
            }

            if (index >= 0)
            {
                for (int i = index; i < memWatch.Length - 1; i++)
                {
                    memWatch[i] = memWatch[i + 1];
                }
                Array.Resize(ref memWatch, memWatch.Length - 1);
            }
        }
        public string getMemoryWatchers()
        {
            string ret = "";

            for (int i = 0; i < memWatch.Length; i++)
            {
                ret += memWatch[i].Address.ToString("X8") + ";" + (memWatch[i].isRead ? "R" : "-") + ";" + (memWatch[i].isWrite ? "W" : "-") + ";" + (memWatch[i].stopExec ? "S" : "-") + ";" + (memWatch[i].logIt ? "L" : "") + "\r\n";
            }

            return ret;
        }
        public void setWatchRange(uint MemStart, uint MemEnd, uint ExecStart, uint ExecEnd, int TriggerMode, bool isRead, bool isWrite, bool stopExec, bool logIt)
        {
            memRangeWatch.memStart = MemStart;
            memRangeWatch.memEnd = MemEnd;
            memRangeWatch.execStart = ExecStart;
            memRangeWatch.execEnd = ExecEnd;
            memRangeWatch.triggerMode = TriggerMode;
            memRangeWatch.isRead = isRead;
            memRangeWatch.isWrite = isWrite;
            memRangeWatch.stopExec = stopExec;
            memRangeWatch.logIt = logIt;
        }
    }
}
