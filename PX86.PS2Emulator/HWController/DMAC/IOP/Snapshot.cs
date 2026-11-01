using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Dmac_IOP
    {
        internal string GetStateSnapshot()
        {
            var sb = new StringBuilder(640);
            sb.Append("IOP DMAC");
            for (int channel = 0; channel < activeRequests.Length; channel++)
            {
                DmaRequest request = activeRequests[channel];
                if (request == null && pending[channel].Count == 0)
                    continue;

                sb.Append(" | ch").Append(channel);
                if (request == null)
                {
                    sb.Append(" idle pending=").Append(pending[channel].Count);
                    continue;
                }

                sb.Append(" seq=").Append(request.Sequence)
                  .Append(" started=").Append(request.Started ? 1 : 0)
                  .Append(" completeScheduled=").Append(request.CompletionScheduled ? 1 : 0)
                  .Append(" armed=").Append(request.DeviceArmed ? 1 : 0)
                  .Append(" MADR=0x").Append(request.Madr.ToString("X8"))
                  .Append(" BCR=0x").Append(request.Bcr.ToString("X8"))
                  .Append(" CHCR=0x").Append(request.Chcr.ToString("X8"))
                  .Append(" pending=").Append(pending[channel].Count);
            }
            return sb.ToString();
        }

    }
}
