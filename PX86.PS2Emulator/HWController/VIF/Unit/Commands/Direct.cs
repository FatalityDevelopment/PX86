using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Runtime.CompilerServices;


namespace PX86.PS2Emulator.HWController
{
    internal sealed partial class Vif
    {
        private sealed unsafe partial class VifUnit
        {
            private void ProcessDirectWord(uint word)
            {
                directWords[directWordCount++] = word;

                if (directWordCount < 4)
                    return;

                if (id == 1)
                {
                    directQwordCount++;
                    parent.SendPath2ToGif(directWords[0], directWords[1], directWords[2], directWords[3], pendingDirectHl);
                }

                directWordCount = 0;

                if (pendingDirectQwc > 0)
                    pendingDirectQwc--;

                num = pendingDirectQwc > 0xFFu ? 0xFFu : pendingDirectQwc;

                if (pendingDirectQwc == 0)
                {
                    pendingDirect = false;
                    pendingDirectHl = false;

                    if (id == 1)
                        parent.FinishPath2ToGif();
                }
            }

        }
    }
}
