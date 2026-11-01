using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class NetworkAdapter
    {


        private const uint SMAP_ALIAS_BASE = 0x7000;
        private const uint SMAP_REGBASE = 0x0100;
        private const uint SMAP_R_INTR_CLR = SMAP_REGBASE + 0x0028;
        private const uint SMAP_R_BD_MODE = SMAP_REGBASE + 0x0002;
        private const uint SMAP_BD_SWAP = 1u << 0;
        private const uint SMAP_R_TXFIFO_CTRL = SMAP_REGBASE + 0x0F00;
        private const uint SMAP_TXFIFO_RESET = 1u << 0;
        private const uint SMAP_TXFIFO_DMAEN = 1u << 1;
        private const uint SMAP_R_TXFIFO_WR_PTR = SMAP_REGBASE + 0x0F04;
        private const uint SMAP_R_TXFIFO_SIZE = SMAP_REGBASE + 0x0F08;
        private const uint SMAP_R_TXFIFO_FRAME_CNT = SMAP_REGBASE + 0x0F0C;
        private const uint SMAP_R_TXFIFO_FRAME_INC = SMAP_REGBASE + 0x0F10;
        private const uint SMAP_R_TXFIFO_DATA = SMAP_REGBASE + 0x1000;
        private const uint SMAP_R_RXFIFO_CTRL = SMAP_REGBASE + 0x0F30;
        private const uint SMAP_RXFIFO_RESET = 1u << 0;
        private const uint SMAP_RXFIFO_DMAEN = 1u << 1;
        private const uint SMAP_R_RXFIFO_RD_PTR = SMAP_REGBASE + 0x0F34;
        private const uint SMAP_R_RXFIFO_SIZE = SMAP_REGBASE + 0x0F38;
        private const uint SMAP_R_RXFIFO_FRAME_CNT = SMAP_REGBASE + 0x0F3C;
        private const uint SMAP_R_RXFIFO_FRAME_DEC = SMAP_REGBASE + 0x0F40;
        private const uint SMAP_R_RXFIFO_DATA = SMAP_REGBASE + 0x1100;
        private const uint SMAP_EMAC3_REGBASE = SMAP_REGBASE + 0x1F00;
        private const uint SMAP_R_EMAC3_MODE0 = 0x00;
        private const uint SMAP_E3_RXMAC_IDLE = 1u << 31;
        private const uint SMAP_E3_TXMAC_IDLE = 1u << 30;
        private const uint SMAP_E3_SOFT_RESET = 1u << 29;
        private const uint SMAP_R_EMAC3_TXMODE0 = 0x08;
        private const uint SMAP_E3_TX_GNP_0 = 1u << 31;
        private const uint SMAP_R_EMAC3_STA_CTRL = 0x5C;
        private const uint SMAP_E3_PHY_DATA_BITSFT = 16;
        private const uint SMAP_E3_PHY_OP_COMP = 1u << 15;
        private const uint SMAP_E3_PHY_READ = 1u << 12;
        private const uint SMAP_E3_PHY_WRITE = 2u << 12;
        private const uint SMAP_E3_PHY_REG_ADDR_MSK = 0x1F;
        private const ushort SMAP_PHY_BMCR_RST = 1 << 15;
        private const ushort SMAP_PHY_BMCR_LPBK = 1 << 14;
        private const ushort SMAP_PHY_BMCR_100M = 1 << 13;
        private const ushort SMAP_PHY_BMCR_ANEN = 1 << 12;
        private const ushort SMAP_PHY_BMCR_DUPM = 1 << 8;
        private const ushort SMAP_PHY_BMSR_100TX_FD = 1 << 14;
        private const ushort SMAP_PHY_BMSR_100TX_HD = 1 << 13;
        private const ushort SMAP_PHY_BMSR_10T_FD = 1 << 12;
        private const ushort SMAP_PHY_BMSR_10T_HD = 1 << 11;
        private const ushort SMAP_PHY_BMSR_MF_PRE = 1 << 6;
        private const ushort SMAP_PHY_BMSR_ANCP = 1 << 5;
        private const ushort SMAP_PHY_BMSR_AN_ABILITY = 1 << 3;
        private const ushort SMAP_PHY_BMSR_LINK = 1 << 2;
        private const ushort SMAP_PHY_BMSR_EXT_CAP = 1 << 0;
        private const ushort SMAP_PHY_BMSR_CAPABILITIES =
            SMAP_PHY_BMSR_100TX_FD | SMAP_PHY_BMSR_100TX_HD |
            SMAP_PHY_BMSR_10T_FD | SMAP_PHY_BMSR_10T_HD |
            SMAP_PHY_BMSR_MF_PRE | SMAP_PHY_BMSR_AN_ABILITY |
            SMAP_PHY_BMSR_EXT_CAP;
        private const ushort SMAP_PHY_IDR1_VAL = 0x2000;
        private const ushort SMAP_PHY_IDR2_VAL = 0x5C20;
        private const ushort SMAP_PHY_STS_ANCP = 1 << 4;
        private const ushort SMAP_PHY_STS_FDX = 1 << 2;
        private const ushort SMAP_PHY_STS_LINK = 1 << 0;
        private const uint SMAP_BD_TX_BASE = SMAP_REGBASE + 0x2F00;
        private const uint SMAP_BD_RX_BASE = SMAP_BD_TX_BASE + 0x0200;
        private const uint SMAP_BD_SIZE = 512;
        private const ushort SMAP_BD_TX_READY = 1 << 15;
        private const ushort SMAP_BD_RX_EMPTY = 1 << 15;
        private const int SMAP_BD_ENTRY_SIZE = 8;
        private const int SMAP_BD_MAX_ENTRY = 64;
        private const ushort SMAP_INTR_RXEND = 1 << 5;
        private const ushort SMAP_INTR_TXEND = 1 << 4;
        private const ushort SMAP_INTR_TXDNV = 1 << 2;
        private const uint SMAP_IRQ_DELAY_TICKS = 0;
        private const ushort ETHER_TYPE_IPV4 = 0x0800;
        private const byte IP_PROTO_ICMP = 1;
        private const byte IP_PROTO_TCP = 6;
        private const byte IP_PROTO_UDP = 17;
        private const ushort UDP_PORT_DHCP_SERVER = 67;
        private const ushort UDP_PORT_DHCP_CLIENT = 68;
        private const ushort UDP_PORT_DNS = 53;
        private const byte TX_SOURCE_NONE = 0;
        private const byte TX_SOURCE_FIFO = 1;
        private const byte TX_SOURCE_DMA8 = 2;

        private readonly byte[] regs = new byte[0x4000];
        private readonly byte[] txfifo = new byte[16 * 1024];
        private readonly byte[] txSource = new byte[16 * 1024];
        private readonly byte[] rxfifo = new byte[16 * 1024];
        private readonly ushort[] phy = new ushort[32];
        private readonly byte[] txPacket = new byte[1518];
        private readonly byte[] rxPacket = new byte[1518];
        private readonly InternalDNS internalDns = new InternalDNS();
        private readonly Action<ushort> raiseInterrupt;
        private readonly Action<ushort, uint> scheduleInterrupt;
        private readonly Action<ushort> clearInterrupt;
        internal ILanBackend lanBackend;
        private int txbdi;
        private int rxbdi;
        private uint rxfifoWrPtr;
        private bool bdSwap;
        private bool configOverrideEnabled;
        private bool overrideIpEnabled;
        private bool overrideSubnetMaskEnabled;
        private bool overrideGatewayEnabled;
        private bool overrideDnsEnabled;
        private bool sendErrorLogged;
        private bool dhcpLeaseLogged;
        private bool autoOpenAttempted;
        private uint detachedSmapTxOctets;
        private uint detachedSmapRxOctets;
        private readonly byte[] adapterMac = { 0x76, 0x6D, 0xF4, 0x63, 0x30, 0x31 };
        private readonly byte[] ps2Mac = { 0x76, 0x6D, 0x61, 0x63, 0x30, 0x31 };
        private readonly byte[] overrideIp = { 192, 168, 1, 50 };
        private readonly byte[] overrideSubnetMask = { 255, 255, 255, 0 };
        private readonly byte[] overrideGateway = { 192, 168, 1, 1 };
        private readonly byte[] overrideDns1 = { 192, 168, 1, 1 };
        private readonly byte[] overrideDns2 = { 0, 0, 0, 0 };
        private readonly byte[] activePs2Ip = new byte[4];
        private readonly byte[] activeServerIp = new byte[4];
        private readonly byte[] activeSubnetMask = new byte[4];
        private readonly byte[] activeGateway = new byte[4];
        private readonly byte[] activeDns = new byte[4];
        private readonly byte[] activeServerDns = new byte[4];

        internal void WriteState(System.IO.BinaryWriter writer)
        {
            writer.Write(txbdi);
            writer.Write(rxbdi);
            writer.Write(rxfifoWrPtr);
            writer.Write(detachedSmapTxOctets);
            writer.Write(detachedSmapRxOctets);
            writer.Write(bdSwap);
            writer.Write(regs);
            writer.Write(txfifo);
            writer.Write(txSource);
            writer.Write(rxfifo);
            writer.Write(ps2Mac);
            writer.Write(activePs2Ip);
            writer.Write(activeServerIp);
            writer.Write(activeSubnetMask);
            writer.Write(activeGateway);
            writer.Write(activeDns);
            writer.Write(activeServerDns);
            foreach (ushort value in phy) writer.Write(value);
        }

        internal void ReadState(System.IO.BinaryReader reader)
        {
            txbdi = reader.ReadInt32();
            rxbdi = reader.ReadInt32();
            rxfifoWrPtr = reader.ReadUInt32();
            detachedSmapTxOctets = reader.ReadUInt32();
            detachedSmapRxOctets = reader.ReadUInt32();
            bdSwap = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(regs);
            reader.BaseStream.ReadExactly(txfifo);
            reader.BaseStream.ReadExactly(txSource);
            reader.BaseStream.ReadExactly(rxfifo);
            reader.BaseStream.ReadExactly(ps2Mac);
            reader.BaseStream.ReadExactly(activePs2Ip);
            reader.BaseStream.ReadExactly(activeServerIp);
            reader.BaseStream.ReadExactly(activeSubnetMask);
            reader.BaseStream.ReadExactly(activeGateway);
            reader.BaseStream.ReadExactly(activeDns);
            reader.BaseStream.ReadExactly(activeServerDns);
            for (int i = 0; i < phy.Length; i++) phy[i] = reader.ReadUInt16();
        }

        public NetworkAdapter(Action<ushort> raiseInterrupt, Action<ushort, uint> scheduleInterrupt, Action<ushort> clearInterrupt)
        {
            this.raiseInterrupt = raiseInterrupt;
            this.scheduleInterrupt = scheduleInterrupt;
            this.clearInterrupt = clearInterrupt;
            Reset();
            LoadConfigurationOverride();
        }

        private void LoadConfigurationOverride()
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Devices", "Network", "NetOverride.cfg");
            if (!File.Exists(path))
                return;

            // Normalize legacy key=value entries before passing the text to the
            // authoritative Settings configurator, which reads key = value.
            List<string> entries = new();
            foreach (string rawLine in File.ReadLines(path))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith("//", StringComparison.Ordinal))
                    continue;

                int slashComment = line.IndexOf("//", StringComparison.Ordinal);
                if (slashComment >= 0)
                    line = line[..slashComment].Trim();

                int hashComment = line.IndexOf('#');
                if (hashComment >= 0)
                    line = line[..hashComment].Trim();

                if (line.Length == 0)
                    continue;

                int equals = line.IndexOf('=');
                if (equals <= 0)
                    throw new InvalidDataException($"Invalid NetOverride.cfg line: {rawLine}");

                entries.Add($"{line[..equals].Trim()} = {line[(equals + 1)..].Trim()}");
            }

            Dictionary<string, string> values = new(
                Settings.GetAllValuesFromString(string.Join('\n', entries)), StringComparer.OrdinalIgnoreCase);

            if (!values.TryGetValue("enabled", out string enabledText) || !bool.TryParse(enabledText, out bool enabled))
                throw new InvalidDataException("NetOverride.cfg requires enabled=true or enabled=false");

            if (!enabled)
                return;

            values.TryGetValue("ps2_ip", out string ip);
            values.TryGetValue("sub_mask", out string subnetMask);
            values.TryGetValue("gateway", out string gateway);
            values.TryGetValue("dns", out string dns);

            // Each field retains its configured value even when disabled. Absent
            // per-field flags preserve compatibility with existing override files.
            bool ipEnabled = !values.TryGetValue("ps2_ip_enabled", out string ipFlag) ||
                (bool.TryParse(ipFlag, out bool ipSet) && ipSet);
            bool maskEnabled = !values.TryGetValue("sub_mask_enabled", out string maskFlag) ||
                (bool.TryParse(maskFlag, out bool maskSet) && maskSet);
            bool gatewayEnabled = !values.TryGetValue("gateway_enabled", out string gatewayFlag) ||
                (bool.TryParse(gatewayFlag, out bool gatewaySet) && gatewaySet);

            ip = ipEnabled && !string.IsNullOrWhiteSpace(ip) ? ip : null;
            subnetMask = maskEnabled && !string.IsNullOrWhiteSpace(subnetMask) ? subnetMask : null;
            gateway = gatewayEnabled && !string.IsNullOrWhiteSpace(gateway) ? gateway : null;
            dns = string.IsNullOrWhiteSpace(dns) ? null : dns;

            if (ip != null)
                ParseIp(ip);
            if (subnetMask != null)
                ParseIp(subnetMask);
            if (gateway != null)
                ParseIp(gateway);
            if (dns != null)
                ParseIp(dns);

            SetConfigurationOverride(true, ip, subnetMask, gateway, dns);

            if (Dev9.DEBUG_DEV9)
            {
                List<string> enabledOverrides = new List<string>(4);
                if (ip != null)
                    enabledOverrides.Add($"IP={ip}");
                if (subnetMask != null)
                    enabledOverrides.Add($"MASK={subnetMask}");
                if (gateway != null)
                    enabledOverrides.Add($"GATEWAY={gateway}");
                if (dns != null)
                    enabledOverrides.Add($"DNS={dns}");

                ConsoleOutput.PrintLine(
                    ConsoleColor.DarkMagenta,
                    enabledOverrides.Count == 0
                        ? "[NETWORK] NetOverride.cfg enabled with no field overrides"
                        : $"[NETWORK] NetOverride.cfg enabled {string.Join(" ", enabledOverrides)}");
            }
        }

        public bool Present { get; set; }

        public bool ConfigOverrideEnabled
        {
            get => configOverrideEnabled;
            set => configOverrideEnabled = value;
        }

        public bool OpenLan()
        {
            CloseLan();
            Array.Clear(activePs2Ip, 0, activePs2Ip.Length);
            Array.Clear(activeServerIp, 0, activeServerIp.Length);
            Array.Clear(activeSubnetMask, 0, activeSubnetMask.Length);
            Array.Clear(activeGateway, 0, activeGateway.Length);
            Array.Clear(activeDns, 0, activeDns.Length);
            Array.Clear(activeServerDns, 0, activeServerDns.Length);
            sendErrorLogged = false;
            dhcpLeaseLogged = false;
            autoOpenAttempted = true;
            PrintNetworkInitializing();
            PrintNetworkStatus("[NETWORK] Establishing Connection...");

            lanBackend = CreateLanBackend();
            bool opened = lanBackend.Open(null);
            if (opened)
            {
                Dev9.instance.networkConnected = true;
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[NETWORK] Connected: {lanBackend.Details}");
                return true;
            }

            if (Dev9.DEBUG_DEV9)
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[NETWORK] Error: {lanBackend.LastError}");
            CloseLan();
            return false;
        }



        public void CloseLan()
        {
            Dev9.instance.networkConnected = false;

            if (lanBackend == null)
                return;

            lanBackend.Dispose();
            lanBackend = null;
            autoOpenAttempted = false;
            if (Dev9.DEBUG_DEV9)
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[NETWORK] Disconnected.");
        }

        public void SetConfigurationOverride(bool enabled, string ip = null, string netmask = null, string gateway = null, string dns1 = null, string dns2 = null)
        {
            if (!enabled)
            {
                configOverrideEnabled = false;
                overrideIpEnabled = false;
                overrideSubnetMaskEnabled = false;
                overrideGatewayEnabled = false;
                overrideDnsEnabled = false;
                return;
            }

            overrideIpEnabled = !string.IsNullOrWhiteSpace(ip);
            overrideSubnetMaskEnabled = !string.IsNullOrWhiteSpace(netmask);
            overrideGatewayEnabled = !string.IsNullOrWhiteSpace(gateway);
            overrideDnsEnabled = !string.IsNullOrWhiteSpace(dns1);

            if (overrideIpEnabled)
                CopyIp(ParseIp(ip), overrideIp);
            if (overrideSubnetMaskEnabled)
                CopyIp(ParseIp(netmask), overrideSubnetMask);
            if (overrideGatewayEnabled)
                CopyIp(ParseIp(gateway), overrideGateway);
            if (overrideDnsEnabled)
                CopyIp(ParseIp(dns1), overrideDns1);

            configOverrideEnabled =
                overrideIpEnabled ||
                overrideSubnetMaskEnabled ||
                overrideGatewayEnabled ||
                overrideDnsEnabled;
        }

        public void Reset()
        {
            // A DEV9/SMAP reset is a cold runtime boundary. Do not carry an
            // already-open host backend into the next boot.
            // LAN is opened lazily again only when the guest actually transmits.
            CloseLan();
            autoOpenAttempted = false;
            sendErrorLogged = false;

            Array.Clear(regs, 0, regs.Length);
            Array.Clear(txfifo, 0, txfifo.Length);
            Array.Clear(txSource, 0, txSource.Length);
            Array.Clear(rxfifo, 0, rxfifo.Length);
            Array.Clear(phy, 0, phy.Length);
            txbdi = 0;
            rxbdi = 0;
            rxfifoWrPtr = 0;
            bdSwap = false;
            detachedSmapTxOctets = 0;
            detachedSmapRxOctets = 0;

            ResetPhyRegisters();

            WriteReg16(SMAP_R_TXFIFO_WR_PTR, 0);
            WriteReg32(SMAP_R_TXFIFO_SIZE, 16384);
            WriteReg32(SMAP_R_RXFIFO_SIZE, 16384);
            WriteEmac32(SMAP_R_EMAC3_STA_CTRL, SMAP_E3_PHY_OP_COMP);

            for (int i = 0; i < SMAP_BD_MAX_ENTRY; i++)
            {
                uint bd = SMAP_BD_RX_BASE + (uint)(i * SMAP_BD_ENTRY_SIZE);
                WriteReg16(bd, SMAP_BD_RX_EMPTY);
                WriteReg16(bd + 4, 0);
            }
        }

        public uint Read(uint offset, int size)
        {
            uint smap = ToSmapOffset(offset);

            if (!Present)
                return ReadDetached(smap, size);

            switch (smap)
            {
                case SMAP_R_BD_MODE:
                    return ExtractBySize(bdSwap ? 1u : 0u, size);
                case SMAP_R_TXFIFO_CTRL:
                    return ExtractBySize(ReadReg8(smap), size);
                case SMAP_R_RXFIFO_CTRL:
                    return ExtractBySize(ReadReg8(smap), size);
                case SMAP_R_TXFIFO_FRAME_CNT:
                case SMAP_R_RXFIFO_FRAME_CNT:
                    return ExtractBySize(ReadReg8(smap), size);
                case SMAP_R_RXFIFO_DATA:
                    return ExtractBySize(ReadRxFifoData(), size);
                default:
                    if (IsBdRegister(smap))
                        return ReadBdRegister(smap, size);
                    return ReadBacking(smap, size);
            }
        }

        public void Write(uint offset, uint value, int size)
        {
            uint smap = ToSmapOffset(offset);

            if (!Present)
            {
                WriteBacking(smap, value, size);
                return;
            }

            if (smap == SMAP_R_BD_MODE)
            {
                bdSwap = (value & SMAP_BD_SWAP) != 0;
                WriteReg8(smap, bdSwap ? (byte)1 : (byte)0);
                return;
            }

            if (IsBdRegister(smap))
            {
                WriteBdRegister(smap, value, size);
                return;
            }

            if (smap == SMAP_R_TXFIFO_CTRL)
            {
                if ((value & SMAP_TXFIFO_RESET) != 0)
                {
                    WriteReg8(SMAP_R_TXFIFO_FRAME_CNT, 0);
                    WriteReg32(SMAP_R_TXFIFO_WR_PTR, 0);
                    WriteReg32(SMAP_R_TXFIFO_SIZE, 16384);
                    if (Dev9.DEBUG_DEV9)
                        Array.Clear(txSource, 0, txSource.Length);
                    txbdi = 0;
                }

                WriteReg8(smap, (byte)(value & ~SMAP_TXFIFO_RESET));
                return;
            }

            if (smap == SMAP_R_RXFIFO_CTRL)
            {
                if ((value & SMAP_RXFIFO_RESET) != 0)
                {
                    WriteReg8(SMAP_R_RXFIFO_FRAME_CNT, 0);
                    WriteReg32(SMAP_R_RXFIFO_RD_PTR, 0);
                    WriteReg32(SMAP_R_RXFIFO_SIZE, 16384);
                    rxbdi = 0;
                    rxfifoWrPtr = 0;
                }

                WriteReg8(smap, (byte)(value & ~SMAP_RXFIFO_RESET));
                return;
            }

            if (smap == SMAP_R_TXFIFO_FRAME_INC)
            {
                WriteReg8(SMAP_R_TXFIFO_FRAME_CNT, (byte)(ReadReg8(SMAP_R_TXFIFO_FRAME_CNT) + 1));
                return;
            }

            if (smap == SMAP_R_RXFIFO_FRAME_DEC)
            {
                byte frames = ReadReg8(SMAP_R_RXFIFO_FRAME_CNT);
                WriteReg8(SMAP_R_RXFIFO_FRAME_CNT, frames == 0 ? (byte)0 : (byte)(frames - 1));
                return;
            }

            if (smap == SMAP_R_INTR_CLR)
            {
                clearInterrupt((ushort)value);
                return;
            }

            if (smap == SMAP_R_TXFIFO_DATA)
            {
                WriteTxFifoData(value, size);
                return;
            }

            WriteBacking(smap, value, size);

            if (CompletesEmacWrite(smap, size, SMAP_R_EMAC3_MODE0))
                ClearEmacResetBit();

            if (CompletesEmacWrite(smap, size, SMAP_R_EMAC3_TXMODE0))
                ProcessTxMode0();

            if (CompletesEmacWrite(smap, size, SMAP_R_EMAC3_STA_CTRL))
                CompletePhyAccess();
        }

        public unsafe uint DmaIopToSmap(uint madr, uint sizeBytes, bool finalChunk, nuint iopRamPtr)
        {
            if (!Present || (ReadReg8(SMAP_R_TXFIFO_CTRL) & SMAP_TXFIFO_DMAEN) == 0)
                return 0;

            uint wrPtr = ReadReg32(SMAP_R_TXFIFO_WR_PTR) & 0x3FFFu;
            if (Dev9.DEBUG_DEV9)
                TraceDma8TxSource(madr, sizeBytes, wrPtr, finalChunk, iopRamPtr);

            fixed (byte* txPtr = txfifo)
            {
                NativeHelpers.CopyWrapped(
                    iopRamPtr,
                    0x00200000u,
                    madr & 0x001FFFFFu,
                    (nuint)txPtr,
                    0x4000u,
                    wrPtr,
                    sizeBytes);
            }
            if (Dev9.DEBUG_DEV9)
                MarkTxSource(wrPtr, sizeBytes, TX_SOURCE_DMA8);

            wrPtr = (wrPtr + sizeBytes) & 0x3FFFu;
            WriteReg32(SMAP_R_TXFIFO_WR_PTR, wrPtr);
            if (finalChunk)
                WriteReg8(SMAP_R_TXFIFO_CTRL, (byte)(ReadReg8(SMAP_R_TXFIFO_CTRL) & ~SMAP_TXFIFO_DMAEN));

            return sizeBytes;
        }

        public unsafe uint DmaSmapToIop(uint madr, uint sizeBytes, bool finalChunk, nuint iopRamPtr)
        {
            if (!Present || (ReadReg8(SMAP_R_RXFIFO_CTRL) & SMAP_RXFIFO_DMAEN) == 0)
                return 0;

            uint rdPtr = ReadReg32(SMAP_R_RXFIFO_RD_PTR) & 0x3FFFu;
            if (Dev9.DEBUG_DEV9)
                TraceDma8RxSource(madr, sizeBytes, rdPtr, finalChunk);

            fixed (byte* rxPtr = rxfifo)
            {
                NativeHelpers.CopyWrapped(
                    (nuint)rxPtr,
                    0x4000u,
                    rdPtr,
                    iopRamPtr,
                    0x00200000u,
                    madr & 0x001FFFFFu,
                    sizeBytes);
            }

            rdPtr = (rdPtr + sizeBytes) & 0x3FFFu;
            WriteReg32(SMAP_R_RXFIFO_RD_PTR, rdPtr);
            if (finalChunk)
                WriteReg8(SMAP_R_RXFIFO_CTRL, (byte)(ReadReg8(SMAP_R_RXFIFO_CTRL) & ~SMAP_RXFIFO_DMAEN));

            return sizeBytes;
        }

        private unsafe void TraceDma8TxSource(uint madr, uint sizeBytes, uint wrPtr, bool finalChunk, nuint iopRamPtr)
        {
            int sampleLength = (int)Math.Min(sizeBytes, 320u);
            if (sampleLength <= 0)
                return;

            Span<byte> sample = stackalloc byte[sampleLength];
            uint source = madr & 0x001FFFFFu;
            byte* ram = (byte*)iopRamPtr;
            for (int i = 0; i < sampleLength; i++)
                sample[i] = ram[(int)((source + (uint)i) & 0x001FFFFFu)];

            TraceDma8NetworkSample("TX", sample, madr, sizeBytes, wrPtr, finalChunk);
        }

        private void TraceDma8RxSource(uint madr, uint sizeBytes, uint rdPtr, bool finalChunk)
        {
            // A first RX DMA chunk begins at the Ethernet header. Later chunks do not.
            if (ReadWrappedFifoBE16(rxfifo, rdPtr + 12u) != ETHER_TYPE_IPV4)
                return;

            int ipHeader = (ReadWrappedFifoByte(rxfifo, rdPtr + 14u) & 0x0F) * 4;
            if (ipHeader < 20)
                return;

            int ipTotal = ReadWrappedFifoBE16(rxfifo, rdPtr + 16u);
            int frameLength = 14 + ipTotal;
            if (frameLength < 34 || frameLength > 1518)
                return;

            Span<byte> frame = stackalloc byte[frameLength];
            for (int i = 0; i < frameLength; i++)
                frame[i] = ReadWrappedFifoByte(rxfifo, rdPtr + (uint)i);

            TraceDma8NetworkSample("RX", frame, madr, sizeBytes, rdPtr, finalChunk);
        }

        private static void TraceDma8NetworkSample(string direction, ReadOnlySpan<byte> frame, uint madr, uint dmaBytes, uint fifoPtr, bool finalChunk)
        {
            if (frame.Length < 14 || ReadBE16Span(frame, 12) != ETHER_TYPE_IPV4 || frame.Length < 34)
                return;

            int ip = 14;
            int ihl = (frame[ip] & 0x0F) * 4;
            if (ihl < 20 || frame.Length < ip + ihl)
                return;

            string src = FormatIpSpan(frame, ip + 12);
            string dst = FormatIpSpan(frame, ip + 16);
            byte proto = frame[ip + 9];

            if (proto != IP_PROTO_UDP || frame.Length < ip + ihl + 8)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                    $"[DEV9 DMA8 NET] {direction} IPv4 proto={proto} {src}->{dst} MADR=0x{madr:X8} bytes={dmaBytes} fifo=0x{fifoPtr:X4} final={(finalChunk ? 1 : 0)}");
                return;
            }

            int udp = ip + ihl;
            ushort srcPort = ReadBE16Span(frame, udp);
            ushort dstPort = ReadBE16Span(frame, udp + 2);

            if ((srcPort == UDP_PORT_DHCP_SERVER && dstPort == UDP_PORT_DHCP_CLIENT) ||
                (srcPort == UDP_PORT_DHCP_CLIENT && dstPort == UDP_PORT_DHCP_SERVER))
            {
                int bootp = udp + 8;
                string yiaddr = frame.Length >= bootp + 20 ? FormatIpSpan(frame, bootp + 16) : "?";
                string config = ParseDhcpConfigSpan(frame, bootp);
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                    $"[DEV9 DMA8 NET] {direction} DHCP {src}:{srcPort}->{dst}:{dstPort} yiaddr={yiaddr}{config} MADR=0x{madr:X8} bytes={dmaBytes} fifo=0x{fifoPtr:X4} final={(finalChunk ? 1 : 0)}");
                return;
            }

            string kind = srcPort == UDP_PORT_DNS || dstPort == UDP_PORT_DNS ? "DNS" : "UDP";
            ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                $"[DEV9 DMA8 NET] {direction} {kind} {src}:{srcPort}->{dst}:{dstPort} MADR=0x{madr:X8} bytes={dmaBytes} fifo=0x{fifoPtr:X4} final={(finalChunk ? 1 : 0)}");
        }

        private static string ParseDhcpConfigSpan(ReadOnlySpan<byte> frame, int bootp)
        {
            if (bootp < 0 || frame.Length < bootp + 240 || ReadBE32Span(frame, bootp + 236) != 0x63825363u)
                return string.Empty;

            string mask = null;
            string gateway = null;
            string dns = null;
            int pos = bootp + 240;
            while (pos < frame.Length)
            {
                byte code = frame[pos++];
                if (code == 0)
                    continue;
                if (code == 255)
                    break;
                if (pos >= frame.Length)
                    break;
                int len = frame[pos++];
                if (pos + len > frame.Length)
                    break;

                if (code == 1 && len >= 4)
                    mask = FormatIpSpan(frame, pos);
                else if (code == 3 && len >= 4)
                    gateway = FormatIpSpan(frame, pos);
                else if (code == 6 && len >= 4)
                    dns = FormatIpSpan(frame, pos);

                pos += len;
            }

            if (mask == null && gateway == null && dns == null)
                return string.Empty;

            return $" mask={mask ?? "?"} gateway={gateway ?? "?"} dns={dns ?? "?"}";
        }

        private static byte ReadWrappedFifoByte(byte[] fifo, uint offset)
        {
            return fifo[offset & 0x3FFFu];
        }

        private static ushort ReadWrappedFifoBE16(byte[] fifo, uint offset)
        {
            return (ushort)((ReadWrappedFifoByte(fifo, offset) << 8) | ReadWrappedFifoByte(fifo, offset + 1u));
        }

        private static ushort ReadBE16Span(ReadOnlySpan<byte> data, int offset)
        {
            if ((uint)(offset + 1) >= (uint)data.Length)
                return 0;
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        private static uint ReadBE32Span(ReadOnlySpan<byte> data, int offset)
        {
            if ((uint)(offset + 3) >= (uint)data.Length)
                return 0;
            return ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
        }

        private static string FormatIpSpan(ReadOnlySpan<byte> data, int offset)
        {
            if ((uint)(offset + 3) >= (uint)data.Length)
                return "?";
            return $"{data[offset]}.{data[offset + 1]}.{data[offset + 2]}.{data[offset + 3]}";
        }

        private uint ReadDetached(uint smap, int size)
        {
            switch (smap)
            {
                case 0x0268u:
                    detachedSmapTxOctets = (detachedSmapTxOctets + 4u) & 0xFFFFu;
                    if (detachedSmapTxOctets == 0) detachedSmapTxOctets = 4;
                    return ExtractBySize(detachedSmapTxOctets, size);

                case 0x026Cu:
                    detachedSmapRxOctets = (detachedSmapRxOctets + 4u) & 0xFFFFu;
                    if (detachedSmapRxOctets == 0) detachedSmapRxOctets = 4;
                    return ExtractBySize(detachedSmapRxOctets, size);

                default:
                    return ReadBacking(smap, size);
            }
        }

        private void ClearEmacResetBit()
        {
            uint mode0 = ReadEmac32(SMAP_R_EMAC3_MODE0);
            if ((mode0 & SMAP_E3_SOFT_RESET) != 0)
            {
                // A guest EMAC soft reset is a real network-stack boundary. Tear down
                // every host NAT/PeerLAN socket/session here so stale mappings cannot
                // continue polling after the game resets/reinitializes SMAP. The next
                // guest transmit lazily opens a fresh backend through SendLanFrame().
                CloseLan();
                WriteEmac32(SMAP_R_EMAC3_MODE0, (mode0 & ~SMAP_E3_SOFT_RESET) | SMAP_E3_TXMAC_IDLE | SMAP_E3_RXMAC_IDLE);
            }

            uint sta = ReadEmac32(SMAP_R_EMAC3_STA_CTRL);
            WriteEmac32(SMAP_R_EMAC3_STA_CTRL, sta | SMAP_E3_PHY_OP_COMP);
        }

        private void ResetPhyRegisters()
        {
            Array.Clear(phy, 0, phy.Length);

            // National Semiconductor DP83846A (the PHY used by the PS2 network adapter).
            // Strap defaults select 100M/full-duplex/autonegotiation.  BMSR capability
            // bits are permanent hardware capabilities; LINK/ANCP are live status bits.
            phy[0x00] = (ushort)(SMAP_PHY_BMCR_100M | SMAP_PHY_BMCR_ANEN | SMAP_PHY_BMCR_DUPM);
            phy[0x01] = (ushort)(SMAP_PHY_BMSR_CAPABILITIES | SMAP_PHY_BMSR_ANCP | SMAP_PHY_BMSR_LINK);
            phy[0x02] = SMAP_PHY_IDR1_VAL;
            phy[0x03] = SMAP_PHY_IDR2_VAL;
            phy[0x04] = 0x01E1;
            phy[0x05] = 0x45E1;
            phy[0x06] = 0x0001;
            phy[0x10] = (ushort)(SMAP_PHY_STS_LINK | SMAP_PHY_STS_FDX | SMAP_PHY_STS_ANCP);
        }

        private ushort ReadPhyRegister(int phyRegister)
        {
            switch (phyRegister)
            {
                case 0x01:
                    // BMSR reports the fixed 10/100 capabilities in addition to live link state.
                    return (ushort)(SMAP_PHY_BMSR_CAPABILITIES | SMAP_PHY_BMSR_ANCP | SMAP_PHY_BMSR_LINK);
                case 0x02:
                    return SMAP_PHY_IDR1_VAL;
                case 0x03:
                    return SMAP_PHY_IDR2_VAL;
                case 0x10:
                    // 100M is encoded as zero in PHYSTS speed-status; link/full-duplex/AN complete are set.
                    return (ushort)(SMAP_PHY_STS_LINK | SMAP_PHY_STS_FDX | SMAP_PHY_STS_ANCP);
                default:
                    return phy[phyRegister];
            }
        }

        private void WritePhyRegister(int phyRegister, ushort data)
        {
            switch (phyRegister)
            {
                case 0x00:
                    if ((data & SMAP_PHY_BMCR_RST) != 0)
                    {
                        ResetPhyRegisters();
                        return;
                    }

                    // Restart-auto-negotiation is self-clearing.  The virtual link is already
                    // established, so expose completion immediately while preserving the rest.
                    data = (ushort)(data & ~(1 << 9));
                    phy[0x00] = data;
                    return;

                case 0x01:
                case 0x02:
                case 0x03:
                case 0x10:
                    // Read-only status/identity registers on the DP83846A.
                    return;

                default:
                    phy[phyRegister] = data;
                    return;
            }
        }

        private void CompletePhyAccess()
        {
            uint sta = ReadEmac32(SMAP_R_EMAC3_STA_CTRL);
            uint op = sta & (SMAP_E3_PHY_READ | SMAP_E3_PHY_WRITE);
            if (op == 0)
                return;

            int phyRegister = (int)(sta & SMAP_E3_PHY_REG_ADDR_MSK);

            if ((sta & SMAP_E3_PHY_WRITE) != 0)
            {
                ushort data = (ushort)(sta >> (int)SMAP_E3_PHY_DATA_BITSFT);
                WritePhyRegister(phyRegister, data);
            }

            ushort readData = ReadPhyRegister(phyRegister);
            uint completed = ((uint)readData << (int)SMAP_E3_PHY_DATA_BITSFT) |
                             (sta & SMAP_E3_PHY_REG_ADDR_MSK) |
                             SMAP_E3_PHY_OP_COMP;

            WriteEmac32(SMAP_R_EMAC3_STA_CTRL, completed);
        }

        private void ProcessTxMode0()
        {
            uint txMode0 = ReadEmac32(SMAP_R_EMAC3_TXMODE0);
            if ((txMode0 & SMAP_E3_TX_GNP_0) == 0)
                return;

            if (Dev9.DEBUG_DEV9)
            {
                uint kickBd = SMAP_BD_TX_BASE + (uint)(txbdi * SMAP_BD_ENTRY_SIZE);
                ConsoleOutput.PrintLine(
                    ConsoleColor.DarkMagenta,
                    $"[DEV9 TX KICK] bdi={txbdi} ctrl=0x{ReadReg16(kickBd):X4} len={ReadReg16(kickBd + 4)} ptr=0x{ReadReg16(kickBd + 6):X4} frames={ReadReg8(SMAP_R_TXFIFO_FRAME_CNT)} wr=0x{ReadReg32(SMAP_R_TXFIFO_WR_PTR) & 0x3FFFu:X4}");
            }

            int sent = 0;
            for (int guard = 0; guard < SMAP_BD_MAX_ENTRY; guard++)
            {
                uint bd = SMAP_BD_TX_BASE + (uint)(txbdi * SMAP_BD_ENTRY_SIZE);
                ushort ctrl = ReadReg16(bd);
                ushort length = ReadReg16(bd + 4);
                ushort pointer = ReadReg16(bd + 6);

                if ((ctrl & SMAP_BD_TX_READY) == 0)
                    break;

                if (length == 0x05EA && pointer == 0x1000 && IsAdapterProbeFrame())
                    scheduleInterrupt((ushort)(SMAP_INTR_RXEND | SMAP_INTR_TXDNV), SMAP_IRQ_DELAY_TICKS);
                else
                    ProcessOutboundPacket(pointer, length);

                WriteReg16(bd, (ushort)(ctrl & ~SMAP_BD_TX_READY));
                byte frames = ReadReg8(SMAP_R_TXFIFO_FRAME_CNT);
                if (frames != 0)
                    WriteReg8(SMAP_R_TXFIFO_FRAME_CNT, (byte)(frames - 1));

                txbdi = (txbdi + 1) & (SMAP_BD_MAX_ENTRY - 1);
                sent++;
            }

            if (sent != 0)
                scheduleInterrupt(SMAP_INTR_TXEND, SMAP_IRQ_DELAY_TICKS);
            else
                raiseInterrupt(SMAP_INTR_TXDNV);

            WriteEmac32(SMAP_R_EMAC3_TXMODE0, txMode0 & ~SMAP_E3_TX_GNP_0);
        }

        private unsafe void ProcessOutboundPacket(ushort pointer, ushort length)
        {
            if (length < 14 || length > 1514)
                return;

            uint baseOffset = (pointer - 0x1000u) & 0x3FFFu;
            fixed (byte* txFifoPtr = txfifo)
            fixed (byte* txPacketPtr = txPacket)
            {
                NativeHelpers.CopyWrapped(
                    (nuint)txFifoPtr, 0x4000u, baseOffset,
                    (nuint)txPacketPtr, (uint)txPacket.Length, 0u,
                    (uint)length);
            }

            if (Dev9.DEBUG_DEV9)
                TraceTxSource(baseOffset, length);
            Buffer.BlockCopy(txPacket, 6, ps2Mac, 0, 6);

            ushort etherType = ReadBE16(txPacket, 12);
            if (etherType != ETHER_TYPE_IPV4)
            {
                SendLanFrame(txPacket, length);
                return;
            }

            if (Dev9.DEBUG_DEV9)
                TraceIpv4Frame("TX", txPacket, length);

            TrackDnsRequest(txPacket, length);

            if (TryHandleInternalDns(txPacket, length))
                return;

            SendLanFrame(txPacket, length);
        }

        private void SendLanFrame(byte[] frame, int length)
        {
            if (!Dev9.instance.networkConnected)
                TryAutoOpenLan();

            if (!Dev9.instance.networkConnected)
            {
                if (!sendErrorLogged)
                {
                    sendErrorLogged = true;
                    if (Dev9.DEBUG_DEV9)
                        ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[NETWORK] Error: LAN backend is not open; dropped TX frame length={length}");
                }
                return;
            }

            if (lanBackend.Send(frame, length))
                return;

            if (!sendErrorLogged)
            {
                sendErrorLogged = true;
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[NETWORK] Error: {lanBackend.LastError}");
            }
        }

        private void TryAutoOpenLan()
        {
            if (autoOpenAttempted)
                return;

            autoOpenAttempted = true;
            sendErrorLogged = false;
            PrintNetworkInitializing();
            PrintNetworkStatus("[NETWORK] Establishing Connection...");

            lanBackend = CreateLanBackend();
            if (lanBackend.Open(null))
            {
                Dev9.instance.networkConnected = true;
                if (Dev9.DEBUG_DEV9)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[NETWORK] Connected: {lanBackend.Details}");
                return;
            }

            if (Dev9.DEBUG_DEV9)
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[NETWORK] Error: {lanBackend.LastError}");

            Dev9.instance.networkConnected = false;
            sendErrorLogged = true;
            lanBackend.Dispose();
            lanBackend = null;
        }

        private ILanBackend CreateLanBackend()
        {
            return new NatSocketLanBackend(ReceiveLanFrame, TryReceiveLanFrame);
        }

        private bool TryHandleInternalDns(byte[] frame, int length)
        {
            if (!TryGetIpv4Udp(frame, length, out int requestIp, out int udp, out int payload, out int payloadLength))
                return false;

            if (ReadBE16(frame, udp + 2) != UDP_PORT_DNS)
                return false;

            if (!TryReadDnsQuestion(frame, payload, payloadLength, out string host, out int questionEnd))
                return false;

            internalDns.TraceRequest(host);

            // Only synthesize standard, one-question DNS A requests.
            // Other question types are still logged and forwarded normally.
            bool isAQuestion = ReadBE16(frame, payload + 4) == 1 &&
                (ReadBE16(frame, payload + 2) & 0xF800) == 0 &&
                ReadBE16(frame, questionEnd - 4) == 1 &&
                ReadBE16(frame, questionEnd - 2) == 1;

            if (isAQuestion && internalDns.TryInternalResolve(host, out byte[] answerIp))
            {
                if (BuildDnsAResponse(frame, udp, payload, questionEnd, answerIp))
                {
                    internalDns.TraceInternal(answerIp);
                    return true;
                }
            }

            internalDns.TraceForward(CopyIpFrom(frame, requestIp + 16));
            return false;
        }

        private bool BuildDnsAResponse(byte[] request, int requestUdp, int requestDns, int questionEnd, byte[] answerIp)
        {
            Array.Clear(rxPacket, 0, rxPacket.Length);

            Buffer.BlockCopy(request, 6, rxPacket, 0, 6);
            if (IsBroadcastMac(request, 0) || IsMulticastMac(request, 0))
                Buffer.BlockCopy(adapterMac, 0, rxPacket, 6, 6);
            else
                Buffer.BlockCopy(request, 0, rxPacket, 6, 6);
            WriteBE16(rxPacket, 12, ETHER_TYPE_IPV4);

            int ip = 14;
            int udp = ip + 20;
            int dns = udp + 8;
            int questionLength = questionEnd - requestDns - 12;
            int dnsLength = 12 + questionLength + 16;
            int udpLength = 8 + dnsLength;
            int totalLength = 20 + udpLength;
            int frameLength = 14 + totalLength;

            rxPacket[ip] = 0x45;
            rxPacket[ip + 1] = 0;
            WriteBE16(rxPacket, ip + 2, (ushort)totalLength);
            WriteBE16(rxPacket, ip + 4, 0);
            WriteBE16(rxPacket, ip + 6, 0);
            rxPacket[ip + 8] = 64;
            rxPacket[ip + 9] = IP_PROTO_UDP;
            Buffer.BlockCopy(request, 30, rxPacket, ip + 12, 4);
            Buffer.BlockCopy(request, 26, rxPacket, ip + 16, 4);
            WriteBE16(rxPacket, ip + 10, 0);
            WriteBE16(rxPacket, ip + 10, IpChecksum(rxPacket, ip, 20));

            WriteBE16(rxPacket, udp, UDP_PORT_DNS);
            WriteBE16(rxPacket, udp + 2, ReadBE16(request, requestUdp));
            WriteBE16(rxPacket, udp + 4, (ushort)udpLength);
            WriteBE16(rxPacket, udp + 6, 0);

            WriteBE16(rxPacket, dns, ReadBE16(request, requestDns));
            WriteBE16(rxPacket, dns + 2, 0x8180);
            WriteBE16(rxPacket, dns + 4, 1);
            WriteBE16(rxPacket, dns + 6, 1);
            WriteBE16(rxPacket, dns + 8, 0);
            WriteBE16(rxPacket, dns + 10, 0);
            Buffer.BlockCopy(request, requestDns + 12, rxPacket, dns + 12, questionLength);

            int answer = dns + 12 + questionLength;
            WriteBE16(rxPacket, answer, 0xC00C);
            WriteBE16(rxPacket, answer + 2, 1);
            WriteBE16(rxPacket, answer + 4, 1);
            WriteBE32(rxPacket, answer + 6, 60);
            WriteBE16(rxPacket, answer + 10, 4);
            Buffer.BlockCopy(answerIp, 0, rxPacket, answer + 12, 4);

            return InjectRxFrame(rxPacket, frameLength);
        }

        private void ReceiveLanFrame(byte[] frame, int length)
        {
            TryReceiveLanFrame(frame, length);
        }

        private bool TryReceiveLanFrame(byte[] frame, int length)
        {
            if (!Present || length < 14 || length > 1514)
                return false;

            if (MacEquals(frame, 6, ps2Mac))
                return true;

            if (!MacEquals(frame, 0, ps2Mac) && !IsBroadcastMac(frame, 0) && !IsMulticastMac(frame, 0))
                return true;

            if (configOverrideEnabled)
                ApplyDhcpResponseOverrides(frame, length);

            internalDns.TraceResponse(frame, length);
            if (Dev9.DEBUG_DEV9)
                TraceIpv4Frame("RX", frame, length);
            TrackDhcpResponse(frame, length);
            return InjectRxFrame(frame, length);
        }

        private void ApplyDhcpResponseOverrides(byte[] frame, int length)
        {
            if (!TryGetIpv4Udp(frame, length, out _, out int udp, out int payload, out int payloadLength))
                return;

            if (ReadBE16(frame, udp) != UDP_PORT_DHCP_SERVER || ReadBE16(frame, udp + 2) != UDP_PORT_DHCP_CLIENT)
                return;

            if (payloadLength < 240 || ReadBE32(frame, payload + 236) != 0x63825363u)
                return;

            byte messageType = 0;
            bool changed = false;

            for (int opt = payload + 240; opt < payload + payloadLength;)
            {
                byte code = frame[opt++];
                if (code == 0)
                    continue;
                if (code == 255 || opt >= payload + payloadLength)
                    break;

                int len = frame[opt++];
                if (opt + len > payload + payloadLength)
                    break;

                if (code == 53 && len >= 1)
                {
                    messageType = frame[opt];
                }
                else if (code == 1 && len >= 4 && overrideSubnetMaskEnabled)
                {
                    Buffer.BlockCopy(overrideSubnetMask, 0, frame, opt, 4);
                    changed = true;
                }
                else if (code == 3 && len >= 4 && overrideGatewayEnabled)
                {
                    Buffer.BlockCopy(overrideGateway, 0, frame, opt, 4);
                    changed = true;
                }
                else if (code == 6 && len >= 4 && overrideDnsEnabled)
                {
                    Buffer.BlockCopy(overrideDns1, 0, frame, opt, 4);
                    changed = true;
                }

                opt += len;
            }

            if (messageType == 5 && overrideIpEnabled)
            {
                Buffer.BlockCopy(overrideIp, 0, frame, payload + 16, 4);
                changed = true;
            }

            if (!changed)
                return;

            WriteBE16(frame, udp + 6, 0);

            if (Dev9.DEBUG_DEV9)
            {
                string ipText = overrideIpEnabled ? FormatIp(overrideIp) : "natural";
                string maskText = overrideSubnetMaskEnabled ? FormatIp(overrideSubnetMask) : "natural";
                string gatewayText = overrideGatewayEnabled ? FormatIp(overrideGateway) : "natural";
                string dnsText = overrideDnsEnabled ? FormatIp(overrideDns1) : "natural";
                ConsoleOutput.PrintLine(
                    ConsoleColor.DarkMagenta,
                    $"[DEV9 DHCP OVERRIDE] type={messageType} ip={ipText} mask={maskText} gateway={gatewayText} dns={dnsText}");
            }
        }

        private void TrackDhcpResponse(byte[] frame, int length)
        {
            if (!TryGetIpv4Udp(frame, length, out _, out int udp, out int payload, out int payloadLength))
                return;

            if (ReadBE16(frame, udp) != UDP_PORT_DHCP_SERVER || ReadBE16(frame, udp + 2) != UDP_PORT_DHCP_CLIENT)
                return;

            if (payloadLength < 240 || ReadBE32(frame, payload + 236) != 0x63825363u)
                return;

            byte messageType = 0;
            byte[] serverId = null;
            byte[] subnetMask = null;
            byte[] gateway = null;
            byte[] dns = null;
            for (int opt = payload + 240; opt < payload + payloadLength;)
            {
                byte code = frame[opt++];
                if (code == 0)
                    continue;
                if (code == 255 || opt >= payload + payloadLength)
                    break;

                int len = frame[opt++];
                if (opt + len > payload + payloadLength)
                    break;

                if (code == 53 && len >= 1)
                    messageType = frame[opt];
                else if (code == 54 && len >= 4)
                    serverId = CopyIpFrom(frame, opt);
                else if (code == 1 && len >= 4)
                    subnetMask = CopyIpFrom(frame, opt);
                else if (code == 3 && len >= 4)
                    gateway = CopyIpFrom(frame, opt);
                else if (code == 6 && len >= 4)
                    dns = CopyIpFrom(frame, opt);

                opt += len;
            }

            if (messageType != 2 && messageType != 5)
                return;

            Buffer.BlockCopy(frame, payload + 16, activePs2Ip, 0, 4);
            if (serverId != null)
                CopyIp(serverId, activeServerIp);
            else
                Buffer.BlockCopy(frame, 26, activeServerIp, 0, 4);

            if (subnetMask != null)
                CopyIp(subnetMask, activeSubnetMask);

            if (gateway != null)
                CopyIp(gateway, activeGateway);

            if (dns != null)
                CopyIp(dns, activeServerDns);

            if (messageType == 5 || !dhcpLeaseLogged)
            {
                if (messageType == 5)
                    dhcpLeaseLogged = true;

                if (Dev9.DEBUG_DEV9)
                    PrintNetworkStatus($"[NETWORK] Connected: DHCP {(messageType == 5 ? "ACK" : "OFFER")}");
            }
        }

        private void TrackDnsRequest(byte[] frame, int length)
        {
            if (!TryGetIpv4Udp(frame, length, out int ip, out int udp, out int payload, out int payloadLength))
                return;

            if (ReadBE16(frame, udp + 2) != UDP_PORT_DNS)
                return;

            byte[] requestedDns = CopyIpFrom(frame, ip + 16);
            if (Dev9.DEBUG_DEV9)
            {
                if (TryReadDnsQuestion(frame, payload, payloadLength, out string host, out _))
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 DNS] query host={host} server={FormatIp(requestedDns)} srcPort={ReadBE16(frame, udp)}");
                else
                    ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 DNS] query server={FormatIp(requestedDns)} srcPort={ReadBE16(frame, udp)} payload={payloadLength}");
            }

            if (IpEquals(activeDns, requestedDns))
                return;

            CopyIp(requestedDns, activeDns);
            if (Dev9.DEBUG_DEV9)
                PrintNetworkStatus($"[NETWORK] DNS target: {FormatIp(activeDns)}");
        }

        private unsafe bool InjectRxFrame(byte[] frame, int length)
        {
                if (length <= 0 || length > 1514)
                {
                    if (Dev9.DEBUG_DEV9) ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 RX DROP] invalid-length={length}");
                    return false;
                }

                byte frameCount = ReadReg8(SMAP_R_RXFIFO_FRAME_CNT);
                if (frameCount == SMAP_BD_MAX_ENTRY)
                {
                    if (Dev9.DEBUG_DEV9) ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 RX DROP] descriptor-ring-full frames={frameCount}");
                    return false;
                }

                uint rdPtr = ReadReg32(SMAP_R_RXFIFO_RD_PTR) & 0x3FFFu;
                uint used = (rxfifoWrPtr - rdPtr) & 0x3FFFu;
                uint free = 16384u - used;
                uint alignedLength = (uint)((length + 3) & ~3);
                if (free < alignedLength)
                {
                    if (Dev9.DEBUG_DEV9) ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 RX DROP] fifo-full need={alignedLength} free={free}");
                    return false;
                }

                uint bd = SMAP_BD_RX_BASE + (uint)(rxbdi * SMAP_BD_ENTRY_SIZE);
                ushort ctrl = ReadReg16(bd);
                if ((ctrl & SMAP_BD_RX_EMPTY) == 0)
                {
                    if (Dev9.DEBUG_DEV9) ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 RX DROP] bd-busy index={rxbdi} ctrl=0x{ctrl:X4}");
                    return false;
                }

                uint start = rxfifoWrPtr & 0x3FFFu;
                fixed (byte* framePtr = frame)
                fixed (byte* rxFifoPtr = rxfifo)
                {
                    NativeHelpers.CopyWrapped(
                        (nuint)framePtr, (uint)frame.Length, 0u,
                        (nuint)rxFifoPtr, 0x4000u, start,
                        (uint)length);

                    uint padding = (uint)(alignedLength - length);
                    if (padding != 0)
                        NativeHelpers.ZeroFillWrapped((nuint)rxFifoPtr, 0x4000u, start + (uint)length, padding);
                }

                rxfifoWrPtr = (rxfifoWrPtr + alignedLength) & 0x3FFFu;
                WriteReg16(bd, (ushort)(ctrl & ~SMAP_BD_RX_EMPTY));
                WriteReg16(bd + 4, (ushort)length);
                WriteReg16(bd + 6, (ushort)(0x4000u + start));
                WriteReg8(SMAP_R_RXFIFO_FRAME_CNT, (byte)(frameCount + 1));
                rxbdi = (rxbdi + 1) & (SMAP_BD_MAX_ENTRY - 1);

            scheduleInterrupt(SMAP_INTR_RXEND, SMAP_IRQ_DELAY_TICKS);
            return true;
        }

        private bool IsAdapterProbeFrame()
        {
            for (int i = 0; i < 0x05EA; i += 4)
            {
                uint word = (uint)(txfifo[i] | (txfifo[(i + 1) & 0x3FFF] << 8) |
                                   (txfifo[(i + 2) & 0x3FFF] << 16) |
                                   (txfifo[(i + 3) & 0x3FFF] << 24));
                if (word != (uint)i)
                    return false;
            }

            return true;
        }

        private uint ReadRxFifoData()
        {
            uint rdPtr = ReadReg32(SMAP_R_RXFIFO_RD_PTR) & 0x3FFFu;
            uint value = (uint)(rxfifo[rdPtr] |
                                (rxfifo[(rdPtr + 1u) & 0x3FFFu] << 8) |
                                (rxfifo[(rdPtr + 2u) & 0x3FFFu] << 16) |
                                (rxfifo[(rdPtr + 3u) & 0x3FFFu] << 24));
            WriteReg32(SMAP_R_RXFIFO_RD_PTR, (rdPtr + 4u) & 0x3FFFu);
            return value;
        }

        private uint ReadBdRegister(uint smap, int size)
        {
            if (size == 1)
                return MaybeSwapBd(ReadReg16(smap));

            if (size == 2)
            {
                uint lo = MaybeSwapBd(ReadReg16(smap));
                uint hi = MaybeSwapBd(ReadReg16(smap + 2));
                return lo | (hi << 16);
            }

            return ReadReg8(smap);
        }

        private void WriteBdRegister(uint smap, uint value, int size)
        {
            if (size == 1)
            {
                WriteReg16(smap, MaybeSwapBd((ushort)value));
                if (Dev9.DEBUG_DEV9)
                    TraceTxDescriptorArm(smap);
                return;
            }

            if (size == 2)
            {
                WriteReg16(smap, MaybeSwapBd((ushort)value));
                WriteReg16(smap + 2, MaybeSwapBd((ushort)(value >> 16)));
                if (Dev9.DEBUG_DEV9)
                    TraceTxDescriptorArm(smap);
                return;
            }

            WriteReg8(smap, (byte)value);
        }

        private void TraceTxDescriptorArm(uint smap)
        {
            if (!Dev9.DEBUG_DEV9 || smap < SMAP_BD_TX_BASE || smap >= SMAP_BD_TX_BASE + SMAP_BD_SIZE || ((smap - SMAP_BD_TX_BASE) & 7u) != 0)
                return;

            int index = (int)((smap - SMAP_BD_TX_BASE) >> 3);
            uint bd = SMAP_BD_TX_BASE + (uint)(index * SMAP_BD_ENTRY_SIZE);
            ushort ctrl = ReadReg16(bd);
            if ((ctrl & SMAP_BD_TX_READY) == 0)
                return;

            ConsoleOutput.PrintLine(
                ConsoleColor.DarkMagenta,
                $"[DEV9 TX ARM] bdi={index} ctrl=0x{ctrl:X4} len={ReadReg16(bd + 4)} ptr=0x{ReadReg16(bd + 6):X4} frames={ReadReg8(SMAP_R_TXFIFO_FRAME_CNT)} wr=0x{ReadReg32(SMAP_R_TXFIFO_WR_PTR) & 0x3FFFu:X4}");
        }

        private ushort MaybeSwapBd(ushort value)
        {
            return bdSwap ? (ushort)((value >> 8) | (value << 8)) : value;
        }

        private void WriteTxFifoData(uint value, int size)
        {
            uint wrPtr = ReadReg32(SMAP_R_TXFIFO_WR_PTR) & 0x3FFFu;
            int bytes = size == 0 ? 1 : size == 1 ? 2 : 4;
            for (int i = 0; i < bytes; i++)
            {
                txfifo[wrPtr] = (byte)(value >> (i * 8));
                if (Dev9.DEBUG_DEV9)
                    txSource[wrPtr] = TX_SOURCE_FIFO;
                wrPtr = (wrPtr + 1u) & 0x3FFFu;
            }
            WriteReg32(SMAP_R_TXFIFO_WR_PTR, wrPtr);
        }

        private void MarkTxSource(uint start, uint size, byte source)
        {
            if (size == 0)
                return;
            if (size >= 0x4000u)
            {
                Array.Fill(txSource, source);
                return;
            }

            int first = (int)Math.Min(size, 0x4000u - start);
            Array.Fill(txSource, source, (int)start, first);
            int remaining = (int)size - first;
            if (remaining > 0)
                Array.Fill(txSource, source, 0, remaining);
        }

        private void TraceTxSource(uint start, int length)
        {
            if (!Dev9.DEBUG_DEV9 || length <= 0)
                return;

            int fifo = 0;
            int dma8 = 0;
            int unknown = 0;
            for (int i = 0; i < length; i++)
            {
                switch (txSource[(start + (uint)i) & 0x3FFFu])
                {
                    case TX_SOURCE_FIFO: fifo++; break;
                    case TX_SOURCE_DMA8: dma8++; break;
                    default: unknown++; break;
                }
            }

            string source = dma8 == length ? "DMA8" : fifo == length ? "FIFO" : dma8 != 0 && fifo != 0 ? "MIXED" : unknown == length ? "UNKNOWN" : "PARTIAL";
            ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 SMAP TX] source={source} dma8={dma8} fifo={fifo} unknown={unknown} ptr=0x{start:X4} frame={length}");
        }

        private static uint ToSmapOffset(uint offset)
        {
            if (offset >= SMAP_ALIAS_BASE)
                return offset - SMAP_ALIAS_BASE;

            return offset;
        }

        private static bool IsBdRegister(uint smap)
        {
            return (smap >= SMAP_BD_TX_BASE && smap < SMAP_BD_TX_BASE + SMAP_BD_SIZE) ||
                   (smap >= SMAP_BD_RX_BASE && smap < SMAP_BD_RX_BASE + SMAP_BD_SIZE);
        }

        private static bool CompletesEmacWrite(uint smap, int size, uint emacOffset)
        {
            uint baseOffset = SMAP_EMAC3_REGBASE + emacOffset;
            return (size == 2 && smap == baseOffset) ||
                   (size == 1 && smap == baseOffset + 2);
        }

        private uint ReadEmac32(uint emacOffset)
        {
            uint offset = SMAP_EMAC3_REGBASE + emacOffset;
            return ((uint)ReadReg16(offset) << 16) | ReadReg16(offset + 2);
        }

        private void WriteEmac32(uint emacOffset, uint value)
        {
            uint offset = SMAP_EMAC3_REGBASE + emacOffset;
            WriteReg16(offset, (ushort)(value >> 16));
            WriteReg16(offset + 2, (ushort)value);
        }

        private byte ReadReg8(uint offset)
        {
            return regs[offset % (uint)regs.Length];
        }

        private ushort ReadReg16(uint offset)
        {
            uint o = offset % (uint)regs.Length;
            return (ushort)(regs[o] | (regs[(o + 1) % (uint)regs.Length] << 8));
        }

        private uint ReadReg32(uint offset)
        {
            return ReadReg16(offset) | ((uint)ReadReg16(offset + 2) << 16);
        }

        private void WriteReg8(uint offset, byte value)
        {
            regs[offset % (uint)regs.Length] = value;
        }

        private void WriteReg16(uint offset, ushort value)
        {
            uint o = offset % (uint)regs.Length;
            regs[o] = (byte)value;
            regs[(o + 1) % (uint)regs.Length] = (byte)(value >> 8);
        }

        private void WriteReg32(uint offset, uint value)
        {
            WriteReg16(offset, (ushort)value);
            WriteReg16(offset + 2, (ushort)(value >> 16));
        }

        private uint ReadBacking(uint offset, int size)
        {
            uint b0 = ReadReg8(offset);
            if (size == 0) return b0;
            uint b1 = ReadReg8(offset + 1);
            if (size == 1) return b0 | (b1 << 8);
            uint b2 = ReadReg8(offset + 2);
            uint b3 = ReadReg8(offset + 3);
            return b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
        }

        private void WriteBacking(uint offset, uint value, int size)
        {
            WriteReg8(offset, (byte)value);
            if (size >= 1) WriteReg8(offset + 1, (byte)(value >> 8));
            if (size >= 2)
            {
                WriteReg8(offset + 2, (byte)(value >> 16));
                WriteReg8(offset + 3, (byte)(value >> 24));
            }
        }

        private static void TraceIpv4Frame(string direction, byte[] frame, int length)
        {
            if (!Dev9.DEBUG_DEV9 || frame == null || length < 34 || ReadBE16(frame, 12) != ETHER_TYPE_IPV4)
                return;

            int ip = 14;
            int ihl = (frame[ip] & 0x0F) * 4;
            if ((frame[ip] >> 4) != 4 || ihl < 20 || length < ip + ihl)
                return;

            byte proto = frame[ip + 9];
            string src = $"{frame[ip + 12]}.{frame[ip + 13]}.{frame[ip + 14]}.{frame[ip + 15]}";
            string dst = $"{frame[ip + 16]}.{frame[ip + 17]}.{frame[ip + 18]}.{frame[ip + 19]}";

            if (proto == IP_PROTO_UDP && length >= ip + ihl + 8)
            {
                int udp = ip + ihl;
                ushort srcPort = ReadBE16(frame, udp);
                ushort dstPort = ReadBE16(frame, udp + 2);
                string kind = (srcPort == UDP_PORT_DHCP_CLIENT && dstPort == UDP_PORT_DHCP_SERVER) ||
                              (srcPort == UDP_PORT_DHCP_SERVER && dstPort == UDP_PORT_DHCP_CLIENT) ? "DHCP" :
                              (srcPort == UDP_PORT_DNS || dstPort == UDP_PORT_DNS) ? "DNS" : "UDP";
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 NET {direction}] {kind} {src}:{srcPort} -> {dst}:{dstPort} frame={length}");
                return;
            }

            if (proto == IP_PROTO_TCP && length >= ip + ihl + 4)
            {
                int tcp = ip + ihl;
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 NET {direction}] TCP {src}:{ReadBE16(frame, tcp)} -> {dst}:{ReadBE16(frame, tcp + 2)} frame={length}");
                return;
            }

            if (proto == IP_PROTO_ICMP)
            {
                byte type = length > ip + ihl ? frame[ip + ihl] : (byte)0xFF;
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 NET {direction}] ICMP {src} -> {dst} type={type} frame={length}");
                return;
            }

            ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[DEV9 NET {direction}] IPv4 proto={proto} {src} -> {dst} frame={length}");
        }

        private static bool TryGetIpv4Udp(byte[] frame, int length, out int ip, out int udp, out int payload, out int payloadLength)
        {
            ip = 14;
            udp = 0;
            payload = 0;
            payloadLength = 0;

            if (length < 14 + 20 + 8 || ReadBE16(frame, 12) != ETHER_TYPE_IPV4)
                return false;

            int ihl = (frame[ip] & 0x0F) * 4;
            if ((frame[ip] >> 4) != 4 || ihl < 20 || length < ip + ihl + 8 || frame[ip + 9] != IP_PROTO_UDP)
                return false;

            udp = ip + ihl;
            int udpLength = ReadBE16(frame, udp + 4);
            if (udpLength < 8 || udp + udpLength > length)
                return false;

            payload = udp + 8;
            payloadLength = udpLength - 8;
            return true;
        }

        private static bool TryReadDnsQuestion(byte[] frame, int dns, int dnsLength, out string host, out int questionEnd)
        {
            host = string.Empty;
            questionEnd = 0;

            int end = dns + dnsLength;
            if (dnsLength < 12 || ReadBE16(frame, dns + 4) == 0)
                return false;

            int pos = dns + 12;
            int hostStart = pos;
            int labelsLength = 0;

            while (pos < end)
            {
                byte labelLength = frame[pos++];
                if (labelLength == 0)
                    break;

                if ((labelLength & 0xC0) != 0 || labelLength > 63 || pos + labelLength > end)
                    return false;

                labelsLength += labelLength + (labelsLength == 0 ? 0 : 1);
                pos += labelLength;
            }

            if (pos + 4 > end || labelsLength == 0)
                return false;

            char[] chars = new char[labelsLength];
            int dst = 0;
            for (int src = hostStart; src < pos - 1;)
            {
                int len = frame[src++];
                if (dst != 0)
                    chars[dst++] = '.';

                for (int i = 0; i < len; i++)
                    chars[dst++] = (char)frame[src++];
            }

            host = new string(chars, 0, dst);
            questionEnd = pos + 4;
            return true;
        }

        private static int SkipDnsName(byte[] frame, int offset, int end)
        {
            int pos = offset;
            while (pos < end)
            {
                byte value = frame[pos++];
                if (value == 0)
                    return pos;

                if ((value & 0xC0) == 0xC0)
                    return pos < end ? pos + 1 : -1;

                if ((value & 0xC0) != 0 || pos + value > end)
                    return -1;

                pos += value;
            }

            return -1;
        }

        private static byte[] ParseIp(string value)
        {
            if (!IPAddress.TryParse(value, out IPAddress address))
                throw new ArgumentException($"Invalid IPv4 address: {value}", nameof(value));

            byte[] bytes = address.GetAddressBytes();
            if (bytes.Length != 4)
                throw new ArgumentException($"Invalid IPv4 address: {value}", nameof(value));

            return bytes;
        }

        private static byte[] CopyIpFrom(byte[] data, int offset)
        {
            return new[] { data[offset], data[offset + 1], data[offset + 2], data[offset + 3] };
        }

        private static void CopyIp(byte[] source, byte[] target)
        {
            Buffer.BlockCopy(source, 0, target, 0, 4);
        }

        private static bool IpEquals(byte[] left, byte[] right)
        {
            return left[0] == right[0] &&
                   left[1] == right[1] &&
                   left[2] == right[2] &&
                   left[3] == right[3];
        }

        private void PrintNetworkStatus(string header)
        {
            if (!Dev9.DEBUG_DEV9)
                return;

            string ps2 = Center("PS2", 15);
            string server = Center("NAT/ROUTER", 15);
            ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta,
                $"{header}\n" +
                $"{"",18}{ps2}        {"",14}{server}\n" +
                $"{NetworkRow("IP:", FormatIp(activePs2Ip), "IP:", FormatIp(activeServerIp))}\n" +
                $"{NetworkRow("Subnet Mask:", FormatIp(activeSubnetMask), "Subnet Mask:", FormatIp(activeSubnetMask))}\n" +
                $"{NetworkRow("Gateway:", FormatIp(activeGateway), "Gateway:", FormatIp(activeGateway))}\n" +
                $"{NetworkRow("DNS Target:", FormatIp(activeDns), "DHCP DNS:", FormatIp(activeServerDns))}");
        }

        private void PrintNetworkInitializing()
        {
            if (Dev9.DEBUG_DEV9)
                ConsoleOutput.PrintLine(ConsoleColor.DarkMagenta, $"[NETWORK] Initializing {NetworkModeName()}");
        }

        private string NetworkModeName()
        {
            return "NAT/Socket";
        }

        private static string FormatIp(byte[] ip)
        {
            return $"{ip[0]}.{ip[1]}.{ip[2]}.{ip[3]}";
        }

        private static string NetworkRow(string leftLabel, string leftValue, string rightLabel, string rightValue)
        {
            return $"{"",4}{leftLabel,13} {leftValue,-15}        {rightLabel,13} {rightValue,-15}";
        }

        private static string Center(string value, int width)
        {
            if (value.Length >= width)
                return value;

            int left = (width - value.Length) / 2;
            int right = width - value.Length - left;
            return new string(' ', left) + value + new string(' ', right);
        }

        private static bool MacEquals(byte[] frame, int offset, byte[] mac)
        {
            return frame[offset] == mac[0] &&
                   frame[offset + 1] == mac[1] &&
                   frame[offset + 2] == mac[2] &&
                   frame[offset + 3] == mac[3] &&
                   frame[offset + 4] == mac[4] &&
                   frame[offset + 5] == mac[5];
        }

        private static bool IsBroadcastMac(byte[] frame, int offset)
        {
            return frame[offset] == 0xFF &&
                   frame[offset + 1] == 0xFF &&
                   frame[offset + 2] == 0xFF &&
                   frame[offset + 3] == 0xFF &&
                   frame[offset + 4] == 0xFF &&
                   frame[offset + 5] == 0xFF;
        }

        private static bool IsMulticastMac(byte[] frame, int offset)
        {
            return (frame[offset] & 1) != 0;
        }

        private static ushort ReadBE16(byte[] data, int offset)
        {
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        private static uint ReadBE32(byte[] data, int offset)
        {
            return ((uint)data[offset] << 24) |
                   ((uint)data[offset + 1] << 16) |
                   ((uint)data[offset + 2] << 8) |
                   data[offset + 3];
        }

        private static void WriteBE16(byte[] data, int offset, ushort value)
        {
            data[offset] = (byte)(value >> 8);
            data[offset + 1] = (byte)value;
        }

        private static void WriteBE32(byte[] data, int offset, uint value)
        {
            data[offset] = (byte)(value >> 24);
            data[offset + 1] = (byte)(value >> 16);
            data[offset + 2] = (byte)(value >> 8);
            data[offset + 3] = (byte)value;
        }

        private static int AddDhcpOption(byte[] data, int offset, byte code, byte value)
        {
            data[offset++] = code;
            data[offset++] = 1;
            data[offset++] = value;
            return offset;
        }

        private static int AddDhcpOption(byte[] data, int offset, byte code, byte[] value)
        {
            data[offset++] = code;
            data[offset++] = (byte)value.Length;
            Buffer.BlockCopy(value, 0, data, offset, value.Length);
            return offset + value.Length;
        }

        private static int AddDhcpOption(byte[] data, int offset, byte code, uint value)
        {
            data[offset++] = code;
            data[offset++] = 4;
            WriteBE32(data, offset, value);
            return offset + 4;
        }

        private static bool IpEquals(byte[] data, int offset, byte[] ip)
        {
            return data[offset] == ip[0] &&
                   data[offset + 1] == ip[1] &&
                   data[offset + 2] == ip[2] &&
                   data[offset + 3] == ip[3];
        }

        private static ushort IpChecksum(byte[] data, int offset, int length)
        {
            uint sum = 0;
            int end = offset + length;
            for (int i = offset; i < end; i += 2)
                sum += (uint)((data[i] << 8) | (i + 1 < end ? data[i + 1] : 0));

            while ((sum >> 16) != 0)
                sum = (sum & 0xFFFFu) + (sum >> 16);

            return (ushort)~sum;
        }

        private static uint ExtractBySize(uint raw, int size)
        {
            if (size == 0)
                return raw & 0xFFu;
            if (size == 1)
                return raw & 0xFFFFu;
            return raw;
        }
    }
}
