namespace PX86.XBOXEmulator.HWController
{
    // MCPX SMBus device 0x10. The watchdog belongs to the SMC, not the CPU/ROM loader.
    public sealed partial class SMC
    {
        private byte revision, revisionIndex, scratch, errorCode, ledMode, ledSequence, fanMode, fanSpeed;
        private byte response0, expected0, expected1;
        private byte interruptReason, trayState;
        private bool interruptEnabled;
        internal bool ResetOnEject { get; private set; } = true;
        private bool mediaPresent;
        internal bool TrayOpen => trayState == 0x10;
        internal void SetTrayMedia(bool present)
        {
            mediaPresent = present;
            if (!TrayOpen) SetTrayState(present ? (byte)0x60 : (byte)0x40);
        }
        private void SetTrayState(byte state)
        {
            if (trayState == state) return;
            trayState = state;
            interruptReason |= state == 0x10 ? (byte)0x04 : (byte)0x02;
            if (interruptEnabled) lpc.SetEvent(2);
        }
        private readonly LPC lpc;
        public SMC(LPC controller) { lpc = controller; }
        private bool responseWritten;
        private uint randomState = 0x6D2B79F5;
        private readonly byte[] challenge = new byte[4];
        private const int BootWatchdogClocks = 183333333;
        private int watchdog;
        public int BootFailures;
        public byte ChallengeReads, ResponseWrites, LastResponse0, LastResponse1;
        public byte PowerRequest;
        internal byte ErrorCode => errorCode;
        internal uint ErrorWrites { get; private set; }
        // Received command bytes; their internal PIC effects are not yet established.
        public byte BootCommand12, BootCommand13;
        public bool WatchdogExpired;
        // Fast boot: power on with the scratch register's SHORT_ANIMATION bit
        // (0x04), the state a quick reboot leaves. The retail kernel then skips
        // the long boot animation and starts the disc. No kernel change.
        public bool ShortAnimation;
        public bool WatchdogPassed;

        public void Reset(byte hardwareRevision, bool cold = true)
        {
            revision = hardwareRevision;
            if (cold)
            {
                scratch = ShortAnimation ? (byte)0x04 : (byte)0; BootFailures = 0; randomState = 0x6D2B79F5;
                interruptEnabled = false;
                ResetOnEject = true;
                trayState = mediaPresent ? (byte)0x60 : (byte)0x40;
                interruptReason = 0x02; // initial closed-tray observation (reference model)
            }
            ChallengeReads = ResponseWrites = LastResponse0 = LastResponse1 = PowerRequest = 0;
            revisionIndex = errorCode = ledMode = ledSequence = fanMode = fanSpeed = 0;
            BootCommand12 = BootCommand13 = 0;
            ErrorWrites = 0;
            response0 = 0; responseWritten = false; WatchdogExpired = WatchdogPassed = false;
            // Deterministic emulated power-on entropy, independent of firmware bytes.
            randomState ^= randomState << 13; randomState ^= randomState >> 17; randomState ^= randomState << 5;
            for (int i = 0; i < 4; i++) challenge[i] = (byte)(randomState >> (i * 8));
            int a = challenge[0], b = challenge[1], c = challenge[2], d = challenge[3];
            int t1 = ((a << 2) ^ (b + 0x39) ^ (c >> 2) ^ (d + 0x63)) & 255;
            int t2 = ((a + 0x0B) ^ (b >> 2) ^ (c + 0x1B)) & 255;
            int x = 0x33, y = 0xED;
            for (int i = 0; i < 4; i++) { x = (x + (y ^ t1)) & 255; y = (y + (x ^ t2)) & 255; }
            expected0 = (byte)x; expected1 = (byte)y;
            watchdog = BootWatchdogClocks; // nominal 250 ms at 733 1/3 MHz
        }

        public void Advance(int cycles)
        {
            if (watchdog == 0) return;
            watchdog -= cycles;
            if (watchdog > 0) return;
            watchdog = 0; WatchdogExpired = true; BootFailures++;
        }

        public int Read(byte reg, out byte value)
        {
            value = 0;
            switch (reg)
            {
                case 1: value = (byte)(revision == 0xC3 ? "P05" : "P01")[revisionIndex]; revisionIndex = (byte)((revisionIndex + 1) % 3); return 0;
                case 3: value = trayState; return 0;
                case 4: value = 6; return 0; // standard AV pack
                case 0x0F: value = errorCode; return 0;
                case 0x10: value = fanSpeed; return 0;
                case 0x11:
                    // Reading the latched reason consumes the SMC event, not the
                    // separate MCPX GPE status (which is acknowledged by W1C).
                    value = interruptReason; interruptReason = 0; return 0;
                case 0x1B: value = scratch; return 0;
                case 0x1C: case 0x1D: case 0x1E: case 0x1F:
                    ChallengeReads |= (byte)(1 << (reg - 0x1C)); value = challenge[reg - 0x1C]; return 0;
                default: return -2;
            }
        }

        public int Write(byte reg, byte value)
        {
            switch (reg)
            {
                case 1: revisionIndex = 0; return 0;
                case 2 when value is 1 or 0x40 or 0x80: PowerRequest = value; return 0;
                case 5: fanMode = value; return 0;
                case 6: fanSpeed = value; return 0;
                case 7: ledMode = value; return 0;
                case 8: ledSequence = value; return 0;
                case 0x0C when value is 0 or 1:
                    SetTrayState(value == 0 ? (byte)0x10 : mediaPresent ? (byte)0x60 : (byte)0x40);
                    return 0;
                case 0x0E: errorCode = value; ErrorWrites++; return 0;
                // Both commands occur in captures of the retail PIC boot sequence.
                // The PIC SSP acknowledges received bytes independently of the
                // application command. Do not manufacture a bus protocol error.
                // Their internal effect is not established; retain the received bytes.
                case 0x12: BootCommand12 = value; return 0;
                case 0x13: BootCommand13 = value; return 0;
                case 0x19 when value is 0 or 1:
                    ResetOnEject = value == 0; return 0;
                case 0x1A:
                    if (value == 1 && !interruptEnabled)
                    {
                        interruptEnabled = true;
                        if (interruptReason != 0) lpc.SetEvent(2);
                    }
                    return 0;
                case 0x1B: scratch = value; return 0;
                case 0x20: response0 = LastResponse0 = value; ResponseWrites |= 1; responseWritten = true; return 0;
                case 0x21:
                    LastResponse1 = value; ResponseWrites |= 2;
                    if (responseWritten && response0 == expected0 && value == expected1 && !WatchdogExpired)
                    { WatchdogPassed = true; watchdog = 0; BootFailures = 0; }
                    responseWritten = false;
                    return 0;
                default: return -2;
            }
        }
    }
}
