using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    // Serial interface DMA transfers between RDRAM and the 64-byte PIF RAM.
    // PIF command execution belongs to the PIF processor, not the SI DMA engine.
    public sealed unsafe partial class SI
    {
        private const int TransferBytes = 64;
        private const int TransferClockPeriod = 64;
        private readonly MI mi;
        private readonly PIF pif;
        public uint DramAddress;
        public uint Status;
        private long cyclesRemaining;
        private bool toPif;
        public bool Running => cyclesRemaining > 0;
        public string ErrorMessage = string.Empty;

        public SI(MI interrupts, PIF firmware)
        {
            mi = interrupts;
            pif = firmware;
        }

        public void Reset()
        {
            
            DramAddress = 0;
            Status = 0;
            cyclesRemaining = 0;
            ErrorMessage = string.Empty;
            mi.Pending &= ~MI.SI;
        }

        public uint Read(uint address)
        {
            return (address & 0xffff) switch
            {
                0x00 => DramAddress,
                0x04 => 0x1fc007c0,
                0x10 => 0x1fc007c0,
                0x18 => Status,
                _ => 0
            };
        }

        public void Write(uint address, uint value)
        {
            switch (address & 0xffff)
            {
                case 0x00:
                    DramAddress = value & 0x00fffff8;
                    break;
                case 0x04:
                    Begin(false);
                    break;
                case 0x10:
                    Begin(true);
                    break;
                case 0x18:
                    mi.Pending &= ~MI.SI;
                    Status &= ~0x1000u;
                    break;
            }
        }

        private void Begin(bool writeToPif)
        {
            if (cyclesRemaining != 0)
            {
                Status |= 0x8;
                return;
            }
            toPif = writeToPif;
            cyclesRemaining = TransferClockPeriod;
            Status |= 1;
        }


    }
}
