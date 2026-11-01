using PX86;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal class Infrared
    {
        public static bool InfraredInserted = false;

        public void Process(Sio2 sio2, int port, int commandLength, int dmaBlockSize, Queue<byte> input, Sio2ByteFifo output)
        {
            if (!InfraredInserted)
            {
                sio2.Reg(Sio2.CMD_STAT) = Sio2.CMD_STAT_DISCONNECTED;
                sio2.Reg(Sio2.PORT_STAT) = 0x0000000F;
                sio2.Reg(Sio2.FIFO_STAT) = 0x00000000;
                Sio2.DrainInputAsMissing(input, output, includeLeadByte: true);
                return;
            }

            sio2.MarkConnectedDevice();
            Sio2.DrainInputAsZero(input, output, includeLeadByte: true);
        }
    }
}
