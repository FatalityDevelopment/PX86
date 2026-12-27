namespace PX86.GBAEmulator.Memory
{
    public sealed unsafe partial class Bus
    {
        // The GBA serial port has separate normal (8/32-bit) and multiplayer
        // (16-bit) protocols. The link socket carries completed wire words;
        // this controller accounts for the original guest-visible bit clocks.
        public GameLink Link = GameConsole.Link;
        private int sioCycles;
        private uint sioLocal, sioRemote;
        private bool sioBusy, sioAwaitPeer, sioPeerWasConnected;
        private byte sioMode;
        private uint sioRequestId;

        private ushort SioControl => ReadRegister16(0x128);
        private byte SioMode => (byte)((ReadRegister16(0x134) & 0x8000) != 0 ? 3 : (SioControl >> 12) & 3);

        internal void ResetSerial()
        {
            sioCycles = 0;
            sioLocal = sioRemote = 0;
            sioBusy = sioAwaitPeer = sioPeerWasConnected = false;
            sioMode = 0;
            sioRequestId = 0;
            for (int i = 0x120; i < 0x128; i++) Registers[i] = 0xFF;
        }

        // Bits 2/3 and the multiplayer player ID are wire-derived inputs, not
        // writable storage. A connected socket supplies the peer-present signal.
        private byte ReadSerialControlByte(int offset)
        {
            ushort value = SioControl;
            bool linked = Link.Mode == GameLink.LinkMode.GameLink && Link.Connected;
            int mode = SioMode;
            if (mode == 2)
            {
                value = (ushort)((value & ~0x3C) | (linked ? 0x08 : 0) |
                    (linked && !Link.IsHost ? 0x14 : 0));
            }
            else if (mode is 0 or 1)
            {
                value = (ushort)((value & ~0x04) | (linked ? 0 : 4));
            }
            return (byte)(value >> ((offset - 0x128) * 8));
        }

        private void SerialControlWritten(int offset)
        {
            // SIOCNT bit7 starts transfers, except that in multiplayer mode
            // only the parent can initiate the wire clock.
            if (offset != 0x128 || sioBusy || (SioControl & 0x80) == 0) return;
            byte mode = SioMode;
            if (mode == 3) return;
            bool multiplayer = mode == 2;
            bool parent = Link.IsHost;
            if (multiplayer && Link.Connected && !parent)
            {
                // Child units have a read-only START bit in multiplayer mode.
                Registers[0x128] &= 0x7F;
                return;
            }
            if (!multiplayer && (SioControl & 1) == 0) return;

            sioMode = mode;
            sioBusy = true;
            sioAwaitPeer = Link.Connected;
            sioLocal = multiplayer ? ReadRegister16(0x12A) : mode == 1 ? ReadRegister32(0x120) : Registers[0x12A];
            sioRemote = 0xFFFFFFFF;
            int bits = multiplayer ? 16 : mode == 1 ? 32 : 8;
            if (multiplayer)
            {
                int rate = (SioControl & 3) switch { 0 => 9600, 1 => 38400, 2 => 57600, _ => 115200 };
                sioCycles = (int)((16777216L * bits + rate - 1) / rate);
            }
            else
                sioCycles = bits * ((SioControl & 2) != 0 ? 8 : 64);
            if (sioAwaitPeer)
                sioRequestId = Link.SendGBA(sioLocal, (uint)mode | ((uint)(SioControl & 3) << 8));
        }

        private int CyclesToSerialEvent()
        {
            if (sioAwaitPeer || Link.Mode == GameLink.LinkMode.GameLink && Link.Connected)
                return 1;
            return sioBusy ? sioCycles : int.MaxValue;
        }

        private void AdvanceSerial(int elapsed)
        {
            bool linked = Link.Mode == GameLink.LinkMode.GameLink && Link.Connected;
            // A START set before the TCP peer connected must be recognized once
            // the peer becomes available; otherwise the host can remain waiting
            // forever for a register write the guest already performed.
            if (linked && !sioPeerWasConnected && !sioBusy && (SioControl & 0x80) != 0 && Link.IsHost)
                SerialControlWritten(0x128);
            sioPeerWasConnected = linked;
            if (Link.Mode == GameLink.LinkMode.GameLink && Link.Connected)
            {
                if (Link.ReceiveGBA(out uint data, out uint flags, false))
                {
                    byte mode = (byte)(flags & 3);
                    bool ready = !sioBusy && mode == SioMode && (mode == 2 || ((SioControl & 0x81) == 0x80));
                    uint local = mode == 2 ? ReadRegister16(0x12A) : mode == 1 ? ReadRegister32(0x120) : Registers[0x12A];
                    Link.ReplyGBA(ready ? local : 0xFFFFFFFFu, flags);
                    if (ready)
                    {
                        sioLocal = local;
                        sioRemote = data;
                        sioMode = mode;
                        sioBusy = true;
                        sioAwaitPeer = false;
                        int bits = mode == 2 ? 16 : mode == 1 ? 32 : 8;
                        if (mode == 2)
                        {
                            int rate = ((flags >> 8) & 3) switch { 0 => 9600, 1 => 38400, 2 => 57600, _ => 115200 };
                            sioCycles = (int)((16777216L * bits + rate - 1) / rate);
                        }
                        else sioCycles = bits * (((flags >> 8) & 2) != 0 ? 8 : 64);
                        Registers[0x128] |= 0x80;
                    }
                }
                // Drain all completed responses, discarding older transfers.
                // Only the response to the current request can finish SIO.
                while (Link.ReceiveGBA(out uint response, out uint responseFlags, true))
                {
                    if (sioBusy && sioAwaitPeer && (responseFlags >> 16) == sioRequestId)
                    {
                        sioRemote = response;
                        sioAwaitPeer = false;
                    }
                }
            }
            else if (sioBusy && sioAwaitPeer)
            {
                sioAwaitPeer = false;
                sioRemote = 0xFFFFFFFF;
            }
            if (!sioBusy) return;
            sioCycles -= elapsed;
            if (sioCycles <= 0 && !sioAwaitPeer) CompleteSerial();
        }

        private void CompleteSerial()
        {
            if (sioMode == 2)
            {
                bool host = !Link.Connected || Link.IsHost;
                ushort first = (ushort)(host ? sioLocal : sioRemote);
                ushort second = (ushort)(host ? sioRemote : sioLocal);
                Registers[0x120] = (byte)first; Registers[0x121] = (byte)(first >> 8);
                Registers[0x122] = (byte)second; Registers[0x123] = (byte)(second >> 8);
                for (int i = 0x124; i < 0x128; i++) Registers[i] = 0xFF;
                if (!Link.Connected) Registers[0x128] |= 0x40;
                else Registers[0x128] &= 0xBF;
            }
            else if (sioMode == 1)
            {
                for (int i = 0; i < 4; i++) Registers[0x120 + i] = (byte)(sioRemote >> (i * 8));
            }
            else Registers[0x12A] = (byte)sioRemote;

            Registers[0x128] &= 0x7F;
            sioBusy = false;
            if ((SioControl & 0x4000) != 0) cpuio.Request(7);
        }
    }
}
