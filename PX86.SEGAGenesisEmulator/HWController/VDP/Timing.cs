namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class VDP
    {
        internal int SynchronizedCount;
        internal int NextEvent;

        private int HorizontalInterruptCycle => (Registers[12] & 1) != 0 ? 2640 : 2660;

        private void UpdateNextEvent()
        {
            int next;
            if (lineCycles < HorizontalInterruptCycle)
                next = HorizontalInterruptCycle;
            else
                next = ScanlineCycles;

            int remaining = next - lineCycles;
            if (BusBlocked)
            {
                int transfers = DMATransfersPerLine();
                int transferCycles = (code & 0x0F) == 1 ? ScanlineCycles * 2 : ScanlineCycles;
                int clocks = (dmaRemaining * transferCycles - dmaCycles + transfers - 1) / transfers;
                remaining = Math.Min(remaining, clocks);
            }
            NextEvent = SynchronizedCount + remaining;
        }

        internal int Synchronize(int masterCycles)
        {
            if (masterCycles <= SynchronizedCount)
                return 0;

            int elapsed = masterCycles - SynchronizedCount;
            SynchronizedCount = masterCycles;
            return Advance(elapsed);
        }

        public int Advance(int masterCycles)
        {
            while (masterCycles > 0)
            {
                if (lineCycles == 0 && line < VisibleLines)
                    LatchLineScroll();
                int interruptCycle = HorizontalInterruptCycle;
                int next;
                if (lineCycles < interruptCycle)
                    next = interruptCycle;
                else
                    next = ScanlineCycles;

                int elapsed = Math.Min(masterCycles, next - lineCycles);
                int result = AdvanceDMA(elapsed);
                if (result < 0)
                    return result;

                lineCycles += elapsed;
                masterCycles -= elapsed;
                if (lineCycles != next)
                    continue;

                if (next == interruptCycle)
                {
                    if (line < VisibleLines)
                    {
                        // Finish the current line before the interrupt handler can
                        // alter the VDP state for the following line.
                        if ((Registers[1] & 0x40) != 0)
                            EvaluateSprites(line);
                        RecordLine(line);
                    }
                    // The line counter runs on every active line and on the first
                    // blanking line; it is reloaded on the remaining blanking lines.
                    if (line <= VisibleLines)
                    {
                        if (horizontalCounter == 0)
                        {
                            horizontalCounter = Registers[10];
                            horizontalInterrupt = true;
                        }
                        else
                            horizontalCounter--;
                    }
                    else
                        horizontalCounter = Registers[10];
                    if (line + 1 == VisibleLines)
                        status |= 8;
                }
                else
                {
                    lineCycles = 0;
                    line++;
                    if (line == VisibleLines)
                    {
                        status |= 0x88;
                        verticalInterrupt = true;
                        Frames++;
                        for (int y = VisibleLines; y < 240; y++)
                            RecordLine(y);
                        if (FrameReady != null)
                            FrameReady();
                        else
                            commandCount = 0;
                    }
                    if (line == (pal ? 313 : 262))
                    {
                        line = 0;
                        status &= 0xFFF7;
                        if ((Registers[12] & 2) != 0)
                            status ^= 0x10;
                        else
                            status &= 0xFFEF;
                        WriteGPU(0x100F1, (byte)((status >> 4) & 1));
                    }
                }
            }
            UpdateNextEvent();
            return 0;
        }
    }
}
