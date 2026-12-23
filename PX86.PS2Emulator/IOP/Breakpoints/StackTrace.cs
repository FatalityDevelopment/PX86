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
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            if (runState == null || GPr == null)
                return string.Empty;

            return StackTrace((uint)Position, GPr[(int)GprRegs.sp].u32, GPr[(int)GprRegs.ra].u32, frames);
        }

        // The calls that lead to 'pc', from any thread's registers there.
        internal string StackTrace(uint pc, uint sp, uint returnAddress, List<(uint Entry, uint PC, uint SP, uint Size)>? frames)
        {
            StringBuilder trace = new();
            HashSet<(uint PC, uint SP)> visited = new();
            int remainingInstructions = 65536;

            for (int depth = 0; depth < 1024 && visited.Add((pc, sp)); depth++)
            {
                uint framePC = pc, frameSP = sp, entry = 0, frameSize = 0;
                bool foundAllocation = false;
                uint scan = pc;

                // Only inspect instructions before PC: the current instruction has not executed.
                while (scan >= 4 && remainingInstructions-- > 0)
                {
                    scan -= 4;
                    uint baseAddress = 0, offset = 0;
                    uint* backing = null;
                    uint* memory = null;
                    if (tlb.TranslateAddress(scan, ref baseAddress, ref offset, ref backing, ref memory) != 0 ||
                        backing == null || (offset & 3) != 0 || offset / 4 >= RAM.Words(backing))
                        break;

                    uint instruction = backing[offset / 4];
                    uint operation = instruction >> 16;
                    short displacement = (short)instruction;

                    // ADDIU SP, SP, immediate: unwind the frame allocation.
                    if (operation == 0x27BD)
                    {
                        if (displacement < 0)
                        {
                            frameSize = (uint)-displacement;
                            entry = scan;
                            foundAllocation = true;
                            break;
                        }
                        // PC may already be in an epilogue after its SP adjustment.
                        if (sp < (uint)displacement)
                            break;
                        sp -= (uint)displacement;
                    }

                    // The return address saved by this frame is the caller's continuation.
                    if (operation == 0xAFBF)
                    {
                        long savedAddress = (long)sp + displacement;
                        if (savedAddress < 0 || savedAddress > uint.MaxValue ||
                            tlb.TranslateAddress((uint)savedAddress, ref baseAddress, ref offset,
                                ref backing, ref memory) != 0 ||
                            backing == null || (offset & 3) != 0 || offset / 4 >= RAM.Words(backing))
                            break;
                        returnAddress = backing[offset / 4];
                    }

                    // Do not search back into the previous function.
                    if (instruction == 0x03E00008)
                        break;
                }

                frames?.Add((entry, framePC, frameSP, frameSize));
                trace.Append($"Addr={framePC:X8} -> Call({entry:X8})\n");
                if (returnAddress < 8 || (returnAddress & 3) != 0 || remainingInstructions <= 0)
                    break;
                if (foundAllocation)
                {
                    if ((ulong)sp + frameSize > uint.MaxValue)
                        break;
                    sp += frameSize;
                }
                else if (depth != 0)
                {
                    break;
                }

                pc = returnAddress - 8;
                // Only the innermost frame can use the live RA register.
                returnAddress = 0;
            }

            return trace.ToString();
        }
    }
}
