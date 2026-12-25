using PX86;
using System;
using PX86.PS2Emulator.Memory;

using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class Dev9
    {
        public static Dev9 instance;

        private HWController hw;

        public static bool DEBUG_DEV9 = false;
        public static bool DEBUG_DEV9_READ = false;
        public static bool DEBUG_DEV9_WRITE = false;

        // Legacy DEV9/SPEED mirror used by the current IOP dispatcher.
        private const uint DEV9_LEGACY_BASE = 0x0460;
        private const uint DEV9_LEGACY_END = 0x047F;
        private const uint DEV9_R_1460 = 0x0460;
        private const uint DEV9_R_1462 = 0x0462;
        private const uint DEV9_R_1464 = 0x0464;
        private const uint DEV9_R_1466 = 0x0466;
        private const uint DEV9_R_1468 = 0x0468;
        private const uint DEV9_R_146A = 0x046A;
        private const uint DEV9_R_146C = 0x046C;
        private const uint DEV9_R_REV = 0x046E;
        private const uint DEV9_R_POWER = 0x0470;
        private const uint DEV9_R_1474 = 0x0474;
        private const uint DEV9_R_1476 = 0x0476;
        private const uint DEV9_R_147A = 0x047A;
        private const uint DEV9_R_147C = 0x047C;
        private const uint DEV9_R_147E = 0x047E;

        private const uint SPD_R_REV_1 = 0x00;
        private const uint SPD_R_REV_2 = 0x02;
        private const uint SPD_R_REV_3 = 0x04;
        private const uint SPD_R_20 = 0x20;
        private const uint SPD_R_DMA_CTRL = 0x24;
        private const uint SPD_R_INTR_STAT = 0x28;
        private const uint SPD_R_INTR_MASK = 0x2A;
        private const uint SPD_R_PIO_DIR = 0x2C;
        private const uint SPD_R_PIO_DATA = 0x2E;
        private const uint SPD_R_XFR_CTRL = 0x32;
        private const uint SPD_R_DBUF_STAT = 0x38;
        private const uint SPD_R_IF_CTRL = 0x64;
        private const uint SPD_R_PIO_MODE = 0x70;
        private const uint SPD_R_MDMA_MODE = 0x72;
        private const uint SPD_R_UDMA_MODE = 0x74;

        // SPEED PIO pins used by the serial EEPROM attached to the network adapter.
        private const ushort SPD_PP_DOUT = 1 << 4;
        private const ushort SPD_PP_DIN = 1 << 5;
        private const ushort SPD_PP_SCLK = 1 << 6;
        private const ushort SPD_PP_CSEL = 1 << 7;
        private const byte SPD_PP_OP_READ = 2;
        private const byte SPD_PP_OP_WRITE = 1;

        private const byte EEPROM_READY = 0;
        private const byte EEPROM_OPCD0 = 1;
        private const byte EEPROM_OPCD1 = 2;
        private const byte EEPROM_ADDR0 = 3;
        private const byte EEPROM_ADDR5 = 8;
        private const byte EEPROM_TDATA = 9;

        // ATA/ATAD window: absolute 0x1F808400 -> relative 0x7400.
        private const uint ATA_SPEED_BASE = 0x0040;
        private const uint ATA_SPEED_END = 0x005F;
        private const uint ATA_EXPANSION_BASE = 0x7040;
        private const uint ATA_EXPANSION_END = 0x705F;
        private const uint ATA_BASE = 0x7400;
        private const uint ATA_END = 0x74FF;

        // FLASH/SMAP windows. SMAP register behavior lives in NetworkAdapter.
        private const uint SMAP_BASE = 0x0100;
        private const uint FLASH_BASE = 0x4000;
        private const uint FLASH_END = 0x5FFF;

        private const ushort SPD_CAPS_SMAP = 1 << 0;
        private const ushort SPD_CAPS_ATA = 1 << 1;
        private const ushort SPD_CAPS_FLASH = 1 << 5;

        private const ushort ATA_INTR_INTRQ = 1 << 0;
        private const ushort SPD_INTR_ATA_FIFO_DATA = 1 << 1;
        private const ushort SPD_INTR_ATA_FIFO_EMPTY = 1 << 14;
        private const ushort SPD_INTR_ATA_FIFO_FULL = 1 << 15;
        private const ushort SMAP_INTR_BITMSK = 0x7C;

        private const ushort SPD_DMA_TO_SMAP = 1 << 0;
        private const ushort SPD_XFR_WRITE = 1 << 0;
        private const ushort SPD_XFR_DMAEN = 1 << 7;
        private const ushort SPD_IF_UDMA = 1 << 0;
        private const ushort SPD_IF_READ = 1 << 1;
        private const ushort SPD_IF_ATA_DMAEN = 1 << 2;
        private const ushort SPD_IF_HDD_RESET = 1 << 6;
        private const ushort SPD_IF_ATA_RESET = 1 << 7;

        private const int FifoCapacityBytes = 0x10 * 512;
        private const uint DefaultTotalSectors = HardDrive.DefaultTotalSectors;

        private readonly byte[] regs = new byte[0x8000];
        private readonly byte[] fifo = new byte[FifoCapacityBytes];
        private readonly byte[] flash = new byte[0x2000];
        private readonly ushort[] eeprom = new ushort[32];
        private static readonly ushort[] DefaultEeprom =
        {
            0x6D76, 0x6361, 0x3130, 0x0207, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0010, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x1000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0010, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000
        };
        internal readonly HardDrive hardDrive;
        private readonly NetworkAdapter networkAdapter;

        public bool pluggedIn = true;
        public bool hddPresent;
        public bool networkPresent;
        public bool networkConnected;
        public bool flashPresent;
        public bool eepromPresent;

        // The DEV9/SPEED register window is always decoded by the emulator.
        // Network adapter presence is separate from whether HDD media is attached.

        // SPEED state.
        private ushort speedIntrStat;
        private ushort speedIntrMask;
        private ushort speedDmaCtrl;
        private ushort speedXfrCtrl;
        private ushort speedIfCtrl;
        private ushort speedPioDir;
        private ushort speedPioData;
        private ushort speedPioMode;
        private ushort speedMdmaMode;
        private ushort speedUdmaMode;
        private byte eepromState;
        private byte eepromCommand;
        private byte eepromAddress;
        private byte eepromBit;
        private byte eepromDir;
        private int fifoReadBytes;
        private int fifoWriteBytes;

        public Dev9(HWController HW)
        {
            raiseScheduledSmapInterrupt = RaiseScheduledSmapInterrupt;
            hw = HW;
            instance = this;
            hardDrive = new HardDrive(RaiseAtaIntrq, ClearAtaIntrq);
            networkAdapter = new NetworkAdapter(RaiseSmapInterrupt, ScheduleSmapInterrupt, ClearSmapInterrupt);
            Reset(preserveConfiguration: false);
        }

        public bool PluggedIn
        {
            get => pluggedIn;
            set
            {
                if (pluggedIn == value)
                    return;

                pluggedIn = value;

                if (value && !hardDrive.Present && !networkAdapter.Present && !flashPresent && !eepromPresent)
                {
                    networkAdapter.Present = true;
                    networkPresent = true;
                    eepromPresent = true;
                }

                networkAdapter.Reset();
                ResetSpeedRuntimeState(clearFifo: true);
                hardDrive.ResetIdleState();
                CheckDev9Irq();
            }
        }

        public bool HddPresent
        {
            get => hardDrive.Present;
            set
            {
                if (value)
                    AttachHdd();
                else
                    DetachHdd();
            }
        }

        public bool NetworkPresent
        {
            get => networkAdapter.Present;
            set
            {
                if (value && !pluggedIn)
                    PluggedIn = true;

                if (!value)
                    networkAdapter.CloseLan();

                if (networkAdapter.Present == value)
                    return;

                networkAdapter.Present = value;
                networkPresent = value;
                if (value)
                    eepromPresent = true;
                else if (!hardDrive.Present && !flashPresent)
                    eepromPresent = false;
                ResetSpeedRuntimeState(clearFifo: true);
            }
        }

        public bool FlashPresent
        {
            get => flashPresent;
            set
            {
                flashPresent = value;
                if (value)
                    PluggedIn = true;
            }
        }

        public bool EepromPresent
        {
            get => eepromPresent;
            set
            {
                eepromPresent = value;
                if (value)
                    PluggedIn = true;
            }
        }

        public void AttachHdd(bool clearSectors = false)
        {
            PluggedIn = true;
            hardDrive.Attach(clearSectors);
            hddPresent = true;
            flashPresent = true;
            eepromPresent = true;
            ResetSpeedRuntimeState(clearFifo: true);
        }

        public void DetachHdd(bool clearSectors = false)
        {
            hardDrive.Detach(clearSectors);
            hddPresent = false;
            if (!networkAdapter.Present)
            {
                flashPresent = false;
                eepromPresent = false;
            }
            ResetSpeedRuntimeState(clearFifo: true);
        }

        // totalSectors: the size the drive reports; 0 keeps the one it has.
        public void AttachHddFolder(string path, uint totalSectors = 0)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                DetachHdd();
                return;
            }

            PluggedIn = true;
            hardDrive.AttachFolder(path, totalSectors);
            hddPresent = hardDrive.Present;
            flashPresent = true;
            eepromPresent = true;
            ResetSpeedRuntimeState(clearFifo: true);
        }

        public void AttachHddImage(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                DetachHdd();
                return;
            }

            PluggedIn = true;
            hardDrive.AttachImage(path);
            hddPresent = true;
            flashPresent = true;
            eepromPresent = true;
            ResetSpeedRuntimeState(clearFifo: true);
        }

        public void PlugIn() => PluggedIn = true;
        public void Unplug() => PluggedIn = false;
        public void AttachNetwork()
        {
            PluggedIn = true;
            NetworkPresent = true;
        }
        public void DetachNetwork() => NetworkPresent = false;
        public void AttachFlash() => FlashPresent = true;
        public void DetachFlash() => FlashPresent = false;
        public void AttachEeprom() => EepromPresent = true;
        public void DetachEeprom() => EepromPresent = false;

        public bool OpenLan()
        {
            PluggedIn = true;
            NetworkPresent = true;
            return networkAdapter.OpenLan();
        }

        public void CloseLan()
        {
            networkAdapter.CloseLan();
        }


        public void SetNetworkConfigurationOverride(bool enabled, string ip = null, string netmask = null, string gateway = null, string dns1 = null, string dns2 = null)
        {
            networkAdapter.SetConfigurationOverride(enabled, ip, netmask, gateway, dns1, dns2);
        }

        public void Configure(bool hdd, bool network, bool flash = false, bool eepromEnabled = false, bool clearHddSectors = false)
        {
            pluggedIn = hdd || network || flash || eepromEnabled;

            if (hdd)
                hardDrive.Attach(clearHddSectors);
            else
                hardDrive.Detach(clearHddSectors);

            hddPresent = hardDrive.Present;
            if (!network)
                networkAdapter.CloseLan();
            networkAdapter.Present = network;
            networkPresent = network;
            flashPresent = flash || hddPresent;
            eepromPresent = eepromEnabled || network || hddPresent;

            ResetSpeedRuntimeState(clearFifo: true);
            hardDrive.ResetIdleState();
        }

        public static void AttachHddStatic(bool clearSectors = false)
        {
            instance.AttachHdd(clearSectors);
        }

        public static void AttachHddFolderStatic(string path, uint totalSectors = 0)
        {
            instance.AttachHddFolder(path, totalSectors);
        }

        public static void AttachHddImageStatic(string path)
        {
            instance.AttachHddImage(path);
        }

        public static void DetachHddStatic(bool clearSectors = false)
        {
            instance.DetachHdd(clearSectors);
        }

        public static bool HddPresentStatic => instance.hardDrive.Present;
        public static bool HddIsFolderStatic => instance.hardDrive.IsFolderDrive;
        public static int HddRecordCountStatic => instance.hardDrive.RecordCount;
        public static int HddNewRecordCountStatic => instance.hardDrive.NewRecordCount;
        public static uint HddSectorCountStatic => instance.hardDrive.SectorCount;

        public static void AttachNetworkStatic()
        {
            instance.AttachNetwork();
        }

        public static void PlugInStatic()
        {
            instance.PlugIn();
        }

        public static void UnplugStatic()
        {
            instance.Unplug();
        }

        public static void DetachNetworkStatic()
        {
            instance.DetachNetwork();
        }

        public static bool OpenLanStatic()
        {
            return instance.OpenLan();
        }

        public static void CloseLanStatic()
        {
            instance.CloseLan();
        }


        public static void SetNetworkConfigurationOverrideStatic(bool enabled, string ip = null, string netmask = null, string gateway = null, string dns1 = null, string dns2 = null)
        {
            instance.SetNetworkConfigurationOverride(enabled, ip, netmask, gateway, dns1, dns2);
        }

        public static void ConfigureStatic(bool hdd, bool network, bool flash = false, bool eepromEnabled = false, bool clearHddSectors = false)
        {
            instance.Configure(hdd, network, flash, eepromEnabled, clearHddSectors);
        }

        public void Reset(bool preserveConfiguration = true)
        {
            Array.Clear(regs, 0, regs.Length);
            networkAdapter.Reset();

            if (preserveConfiguration)
            {
                // Device attachments, HDD sectors/images, LAN choice and EEPROM
                // configuration belong to the host, not the running game.
                ResetSpeedRuntimeState(clearFifo: true);
                hardDrive.ResetIdleState();
                return;
            }

            Array.Fill<byte>(flash, 0xFF);
            hardDrive.Reset();

            // Cold boot default: expose the Ethernet/network adapter. The PS2
            // network adapter presents as an expansion-bay DEV9 device even
            // when no HDD media is configured.
            hddPresent = false;
            networkPresent = pluggedIn;
            networkAdapter.Present = pluggedIn;
            flashPresent = false;
            eepromPresent = pluggedIn;

            Array.Copy(DefaultEeprom, eeprom, eeprom.Length);

            ResetSpeedRuntimeState(clearFifo: true);
            hardDrive.ResetIdleState();
        }

        public void CheckNetworkQueue()
        {
            networkAdapter.lanBackend.CheckNetworkQueue();
        }

        public static uint ReadStatic(uint offset, int size)
        {
            return instance.Read(offset, size);
        }

        public static void WriteStatic(uint offset, uint value, int size)
        {
            instance.Write(offset, value, size);
        }

        public uint Read(uint offset, int size)
        {
            offset = NormalizeOffset(offset);

            uint value;
            if (!pluggedIn && ShouldLogDisabled(offset))
                value = ReadUnplugged(offset, size);
            else if (!Dev9AdapterPresent() && ShouldLogDisabled(offset))
                value = 0;
            else if (IsAta(offset))
                value = hardDrive.Read(offset, size);
            else if (IsLegacyDev9(offset))
                value = ReadLegacyDev9(offset, size);
            else if (IsCanonicalSpeed(offset) || IsExpansionSpeed(offset))
                value = ReadSpeed(offset, size);
            else if (IsSmap(offset))
                value = ReadSmap(offset, size);
            else if (IsFlash(offset))
                value = flashPresent ? ReadFlash(offset, size) : ReadAbsentFlash(offset, size);
            else
                value = ReadBacking(offset, size);

            if (DEBUG_DEV9 && DEBUG_DEV9_READ && ShouldLogRead(offset))
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[DEV9 READ] off=0x{offset:X4} size={size} => 0x{value:X8}");

            return value;
        }

        public void Write(uint offset, uint value, int size)
        {
            offset = NormalizeOffset(offset);

            if (DEBUG_DEV9 && DEBUG_DEV9_WRITE)
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[DEV9 WRITE] off=0x{offset:X4} size={size} val=0x{value:X8}");

            if (!pluggedIn && ShouldLogDisabled(offset))
                return;

            if (!Dev9AdapterPresent() && ShouldLogDisabled(offset))
                return;

            if (IsAta(offset))
            {
                hardDrive.Write(offset, value, size);
                UpdateFifoInterrupts();
                return;
            }

            if (IsLegacyDev9(offset))
            {
                WriteLegacyDev9(offset, value, size);
                return;
            }

            if (IsCanonicalSpeed(offset) || IsExpansionSpeed(offset))
            {
                WriteSpeed(offset, value, size);
                return;
            }

            if (IsSmap(offset))
            {
                WriteSmap(offset, value, size);
                return;
            }

            if (IsFlash(offset))
            {
                if (flashPresent)
                    WriteFlash(offset, value, size);
                else
                    WriteAbsentFlash(offset, value, size);
                return;
            }

            WriteBacking(offset, value, size);
        }

        private uint ReadUnplugged(uint offset, int size)
        {
            uint raw = offset switch
            {
                // No expansion-bay card inserted. ps2sdk's expbay_device_probe()
                // treats bit 0 clear as present, so this cannot be flattened to 0.
                DEV9_R_1462 => 0x0001u,
                _ => 0x0000u
            };

            return ExtractBySize(raw, offset, size);
        }

        private uint ReadSpeed(uint offset, int size)
        {
            uint spd = ToSpeedOffset(offset);

            uint raw = spd switch
            {
                SPD_R_REV_1 => 0x0000u,
                SPD_R_REV_2 => Dev9AdapterPresent() ? 0x0011u : 0x0000u,
                SPD_R_REV_3 => SpeedCaps(),
                0x0E => Dev9AdapterPresent() ? 0x0002u : 0x0000u,
                SPD_R_20 => Dev9AdapterPresent() ? 0x0001u : 0x0000u, // expansion bay SSBUS mode; writes are ignored
                SPD_R_DMA_CTRL => speedDmaCtrl,
                SPD_R_INTR_STAT => speedIntrStat,
                SPD_R_INTR_MASK => speedIntrMask,
                SPD_R_PIO_DIR => speedPioDir,
                SPD_R_PIO_DATA => ReadPioDataRegister(),
                SPD_R_XFR_CTRL => speedXfrCtrl,
                SPD_R_DBUF_STAT => DbufStat(),
                SPD_R_IF_CTRL => speedIfCtrl,
                SPD_R_PIO_MODE => speedPioMode,
                SPD_R_MDMA_MODE => speedMdmaMode,
                SPD_R_UDMA_MODE => speedUdmaMode,
                _ => ReadBacking(offset, size)
            };

            return ExtractBySize(raw, offset, size);
        }

        private uint ReadLegacyDev9(uint offset, int size)
        {
            uint raw = offset switch
            {
                // CXD9611 expansion-bay adapter revision.
                DEV9_R_REV => Dev9AdapterPresent() ? 0x0032u : 0x0000u,

                // Card status. ps2sdk's expbay_device_probe() fails when bit 0 is set.
                // Network/HDD/flash/eeprom presence means the expansion adapter/card is inserted.
                DEV9_R_1462 => Dev9AdapterPresent() ? 0x0000u : 0x0001u,

                DEV9_R_1460 => ReadBacking(offset, 1),
                DEV9_R_1464 => ReadBacking(offset, 1),
                DEV9_R_1466 => ReadBacking(offset, 1),
                DEV9_R_1468 => ReadBacking(offset, 1),
                DEV9_R_146A => ReadBacking(offset, 1),
                DEV9_R_146C => ReadBacking(offset, 1),
                DEV9_R_POWER => ReadBacking(offset, 1),
                DEV9_R_1474 => ReadBacking(offset, 1),
                DEV9_R_1476 => ReadBacking(offset, 1),
                DEV9_R_147A => ReadBacking(offset, 1),
                DEV9_R_147C => ReadBacking(offset, 1),
                DEV9_R_147E => ReadBacking(offset, 1),
                _ => ReadBacking(offset, size)
            };

            return ExtractBySize(raw, offset, size);
        }

        private void WriteLegacyDev9(uint offset, uint value, int size)
        {
            switch (offset)
            {
                case DEV9_R_REV:
                case DEV9_R_1462:
                    return;

                default:
                    WriteBacking(offset, value, size);
                    return;
            }
        }

        private void WriteSpeed(uint offset, uint value, int size)
        {
            uint spd = ToSpeedOffset(offset);
            ushort v = (ushort)value;

            switch (spd)
            {
                case SPD_R_REV_1:
                case SPD_R_REV_2:
                case SPD_R_REV_3:
                case 0x0E:
                case SPD_R_20:
                    return;

                case SPD_R_DMA_CTRL:
                    speedDmaCtrl = v;
                    return;

                case SPD_R_INTR_STAT:
                    speedIntrStat = v;
                    CheckDev9Irq();
                    return;

                case SPD_R_INTR_MASK:
                    speedIntrMask = v;
                    CheckDev9Irq();
                    return;

                case SPD_R_PIO_DIR:
                    speedPioDir = v;
                    UpdateEepromDirection(v);
                    return;

                case SPD_R_PIO_DATA:
                    WritePioDataRegister(v);
                    return;

                case SPD_R_XFR_CTRL:
                    speedXfrCtrl = v;
                    UpdateFifoInterrupts();
                    return;

                case SPD_R_DBUF_STAT:
                    if ((v & 0x01) != 0) fifoReadBytes = 0;
                    if ((v & 0x02) != 0) fifoWriteBytes = 0;
                    UpdateFifoInterrupts();
                    return;

                case SPD_R_IF_CTRL:
                    speedIfCtrl = v;

                    if ((v & SPD_IF_HDD_RESET) == 0)
                        hardDrive.ResetIdleState();

                    if ((v & SPD_IF_ATA_RESET) != 0)
                    {
                        speedIfCtrl = 0x001A;
                        speedPioMode = 0x0024;
                        speedMdmaMode = 0x0045;
                        speedUdmaMode = 0x0083;
                        hardDrive.ResetIdleState();
                    }

                    return;

                case SPD_R_PIO_MODE:
                    speedPioMode = v;
                    return;

                case SPD_R_MDMA_MODE:
                    speedMdmaMode = v;
                    return;

                case SPD_R_UDMA_MODE:
                    speedUdmaMode = v;
                    return;

                default:
                    WriteBacking(offset, value, size);
                    return;
            }
        }

        private bool Dev9AdapterPresent()
        {
            // Legacy DEV9_R_REV is the adapter probe used by ps2sdk DEV9/ATAD.
            // PluggedIn is the expansion-bay master switch; sub-devices decide
            // whether that plugged adapter exposes a usable backend.
            return pluggedIn && (hardDrive.Present || networkAdapter.Present || flashPresent || eepromPresent);
        }

        private ushort SpeedCaps()
        {
            ushort caps = 0;

            if (Dev9AdapterPresent())
                caps |= SPD_CAPS_ATA | SPD_CAPS_FLASH;
            if (pluggedIn && networkAdapter.Present)
                caps |= SPD_CAPS_SMAP;

            return caps;
        }

        private ushort DbufStat()
        {
            int unread = Math.Clamp(fifoWriteBytes - fifoReadBytes, 0, FifoCapacityBytes);
            if (hardDrive.Present) unread = hardDrive.DmaReadAvailable;
            int count = unread / 512;
            ushort stat;

            if ((speedXfrCtrl & SPD_XFR_WRITE) != 0)
            {
                // IOP -> SPEED: count is free blocks.
                stat = (ushort)(0x10 - count);
                if (count == 0) stat |= 1 << 5;
                if (count > 0) stat |= 1 << 6;
            }
            else
            {
                // SPEED -> IOP: count is available blocks.
                stat = (ushort)count;
                if (count < 0x10) stat |= 1 << 5;
                if (count == 0) stat |= 1 << 6;
            }

            if (count == 0x10)
                stat |= 1 << 7;

            return stat;
        }

        private void UpdateFifoInterrupts()
        {
            int unread = fifoWriteBytes - fifoReadBytes;
            if (hardDrive.Present) unread = hardDrive.DmaReadAvailable;

            if (unread <= 0)
            {
                speedIntrStat &= unchecked((ushort)~SPD_INTR_ATA_FIFO_DATA);
                speedIntrStat |= SPD_INTR_ATA_FIFO_EMPTY;
            }
            else
            {
                speedIntrStat &= unchecked((ushort)~SPD_INTR_ATA_FIFO_EMPTY);
                speedIntrStat |= SPD_INTR_ATA_FIFO_DATA;
            }

            if (unread >= FifoCapacityBytes)
                speedIntrStat |= SPD_INTR_ATA_FIFO_FULL;
            else
                speedIntrStat &= unchecked((ushort)~SPD_INTR_ATA_FIFO_FULL);

            CheckDev9Irq();
        }

        private uint ReadPioDataRegister()
        {
            if (!eepromPresent)
                return 0;

            ushort dout = 0;

            if (eepromState == EEPROM_TDATA && eepromCommand == SPD_PP_OP_READ)
            {
                if (eepromBit != 0xFF)
                {
                    ushort word = eeprom[eepromAddress & 0x1F];
                    dout = (ushort)(((word << eepromBit) & 0x8000) >> 11);
                }

                unchecked
                {
                    eepromBit++;
                }

                if (eepromBit == 16)
                {
                    eepromAddress++;
                    eepromBit = 0;
                }
            }

            return dout;
        }

        private void WritePioDataRegister(ushort value)
        {
            speedPioData = value;

            if (!eepromPresent)
                return;

            if ((value & (SPD_PP_SCLK | SPD_PP_CSEL)) != (SPD_PP_SCLK | SPD_PP_CSEL))
                return;

            switch (eepromState)
            {
                case EEPROM_READY:
                    eepromCommand = 0;
                    eepromState = EEPROM_OPCD0;
                    break;

                case EEPROM_OPCD0:
                    eepromCommand = (byte)((value >> 4) & 2);
                    eepromBit = 0xFF;
                    eepromState = EEPROM_OPCD1;
                    break;

                case EEPROM_OPCD1:
                    eepromCommand |= (byte)((value >> 5) & 1);
                    eepromAddress = 0;
                    eepromState = EEPROM_ADDR0;
                    break;

                case >= EEPROM_ADDR0 and <= EEPROM_ADDR5:
                {
                    int bit = eepromState - EEPROM_ADDR0;
                    eepromAddress = (byte)((eepromAddress & (0x3F ^ (1 << bit))) |
                                            ((value >> bit) & (0x20 >> bit)));
                    eepromState++;
                    break;
                }

                case EEPROM_TDATA:
                    if (eepromCommand == SPD_PP_OP_WRITE)
                    {
                        int bit = eepromBit == 0xFF ? 0 : eepromBit;
                        int mask = 0x8000 >> bit;
                        ref ushort word = ref eeprom[eepromAddress & 0x1F];
                        word = (ushort)((word & ~mask) | ((value & SPD_PP_DIN) != 0 ? mask : 0));

                        eepromBit = (byte)(bit + 1);
                        if (eepromBit == 16)
                        {
                            eepromAddress++;
                            eepromBit = 0;
                        }
                    }
                    break;
            }
        }

        private void UpdateEepromDirection(ushort value)
        {
            if (!eepromPresent)
                return;

            if ((value & (SPD_PP_SCLK | SPD_PP_CSEL)) != (SPD_PP_SCLK | SPD_PP_CSEL))
                return;

            if ((value & (SPD_PP_DIN | SPD_PP_DOUT)) == SPD_PP_DIN)
                ResetEepromSerialState();

            eepromDir = (byte)((value >> 4) & 3);
        }

        private void ResetEepromSerialState()
        {
            eepromState = EEPROM_READY;
            eepromCommand = 0;
            eepromAddress = 0;
            eepromBit = 0;
            eepromDir = 0;
        }

        private void ResetSpeedRuntimeState(bool clearFifo)
        {
            if (clearFifo)
            {
                Array.Clear(fifo, 0, fifo.Length);
                fifoReadBytes = 0;
                fifoWriteBytes = 0;
            }

            speedIntrStat = 0;
            speedIntrMask = 0;
            speedDmaCtrl = 0;
            speedXfrCtrl = 0;
            speedIfCtrl = 0x001A;
            speedPioDir = 0;
            speedPioData = 0;
            speedPioMode = 0x0024;
            speedMdmaMode = 0x0045;
            speedUdmaMode = 0x0083;
            ResetEepromSerialState();
        }

        private void RaiseAtaIntrq()
        {
            speedIntrStat |= ATA_INTR_INTRQ;
            CheckDev9Irq();
        }

        private void ClearAtaIntrq()
        {
            speedIntrStat &= unchecked((ushort)~ATA_INTR_INTRQ);
            CheckDev9Irq();
        }

        private void CheckDev9Irq()
        {
            if ((speedIntrStat & speedIntrMask) != 0)
                IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.PCMCIA);
        }

        public static ulong DecodeDma8BytesStatic(uint bcr)
        {
            return DecodeDma8Bytes(bcr);
        }

        public uint PumpDma8Chunk(uint madr, uint chunk, uint chcr, bool finalChunk)
        {
            if (chunk == 0)
                return 0;

            if (!pluggedIn)
                return chunk;

            if ((speedDmaCtrl & SPD_DMA_TO_SMAP) != 0)
            {
                if ((chcr & 0x01000201u) == 0x01000201u)
                {
                    // DmaIopToSmap returns 0 specifically when SMAP_TXFIFO_CTRL's DMAEN bit
                    // isn't set yet -- real hardware backpressure ("not ready this tick"),
                    // not an error. The caller (DMAC_IOP.cs channel 8) already has correct
                    // retry handling for this (if (copied == 0) return; -- resume next
                    // scheduler tick without advancing). Masking it into "chunk" here made
                    // the DMA request silently report success with ZERO bytes actually
                    // copied and no SMAP register touched, so the IOP-side network driver
                    // was told its transfer completed for a packet that was never really
                    // sent -- it then waits forever for a reply to that phantom send. Only
                    // !pluggedIn (no adapter at all) fakes completion; a present-but-
                    // temporarily-not-ready adapter must be retried honestly.
                    return networkAdapter.DmaIopToSmap(madr, chunk, finalChunk, NativeHelpers.IopRamPtr);
                }
                else
                {
                    uint copied = networkAdapter.DmaSmapToIop(madr, chunk, finalChunk, NativeHelpers.IopRamPtr);
                    if (copied != 0)
                        InvalidateIopRange(madr, copied);
                    return copied;
                }
            }

            if (hardDrive.Present)
                return TransferHddDma(madr, chunk, (chcr & 1) != 0);

            switch (chcr & 0x01000201u)
            {
                case 0x01000201u:
                    Dma8IopToDev9(madr, chunk);
                    return chunk;
                case 0x01000200u:
                    Dma8Dev9ToIop(madr, chunk);
                    return chunk;
            }

            return 0;
        }

        public static uint PumpDma8ChunkStatic(uint madr, uint chunk, uint chcr, bool finalChunk)
        {
            return instance.PumpDma8Chunk(madr, chunk, chcr, finalChunk);
        }

        public bool PumpDma8(uint madr, uint bcr, uint chcr, ref ulong byteBudget)
        {
            uint sizeBytes = DecodeDma8Bytes(bcr);
            if (sizeBytes == 0)
                return true;

            uint chunk = (uint)Math.Min(sizeBytes, Math.Min(byteBudget, (ulong)uint.MaxValue));
            if (chunk == 0)
                return false;

            if (!pluggedIn)
            {
                RAM.IOP_HW_REGS[0x510u >> 2] = madr + chunk;
                byteBudget -= chunk;
                RetireDma8Bcr(chunk);
                return DecodeDma8Bytes(RAM.IOP_HW_REGS[0x514u >> 2]) == 0;
            }

            if ((speedDmaCtrl & SPD_DMA_TO_SMAP) != 0)
            {
                bool finalChunk = chunk >= sizeBytes;
                if ((chcr & 0x01000201u) == 0x01000201u)
                    networkAdapter.DmaIopToSmap(madr, chunk, finalChunk, NativeHelpers.IopRamPtr);
                else
                {
                    uint copied = networkAdapter.DmaSmapToIop(madr, chunk, finalChunk, NativeHelpers.IopRamPtr);
                    if (copied != 0)
                        InvalidateIopRange(madr, copied);
                }

                byteBudget -= chunk;
                RetireDma8Bcr(chunk);
                return DecodeDma8Bytes(RAM.IOP_HW_REGS[0x514u >> 2]) == 0;
            }

            if (hardDrive.Present)
            {
                uint copied = TransferHddDma(madr, chunk, (chcr & 1) != 0);
                if (copied == 0) return false;
                RAM.IOP_HW_REGS[0x510u >> 2] = madr + copied;
                RetireDma8Bcr(copied);
                byteBudget -= copied;
                return DecodeDma8Bytes(RAM.IOP_HW_REGS[0x514u >> 2]) == 0;
            }

            switch (chcr & 0x01000201u)
            {
                case 0x01000201u:
                    Dma8IopToDev9(madr, chunk);
                    break;
                case 0x01000200u:
                    Dma8Dev9ToIop(madr, chunk);
                    break;
                default:
                    byteBudget -= chunk;
                    RetireDma8Bcr(chunk);
                    return DecodeDma8Bytes(RAM.IOP_HW_REGS[0x514u >> 2]) == 0;
            }

            RAM.IOP_HW_REGS[0x510u >> 2] = madr + chunk;
            RetireDma8Bcr(chunk);
            byteBudget -= chunk;
            return DecodeDma8Bytes(RAM.IOP_HW_REGS[0x514u >> 2]) == 0;
        }

        public static bool PumpDma8Static(uint madr, uint bcr, uint chcr, ref ulong byteBudget)
        {
            return instance.PumpDma8(madr, bcr, chcr, ref byteBudget);
        }

        private static void RetireDma8Bcr(uint bytes)
        {
            uint idx = 0x514u >> 2;
            uint bcr = RAM.IOP_HW_REGS[idx];
            uint blocks = (bcr >> 16) & 0xFFFFu;
            uint words = bcr & 0xFFFFu;
            if (blocks == 0 || words == 0)
            {
                RAM.IOP_HW_REGS[idx] = 0;
                return;
            }

            ulong total = (ulong)blocks * words * 4ul;
            total = total > bytes ? total - bytes : 0;
            if (total == 0)
            {
                RAM.IOP_HW_REGS[idx] = 0;
                return;
            }
            ulong remainingUnits = (total + 3ul) >> 2;
            uint newBlocks = (uint)((remainingUnits + words - 1ul) / words);
            RAM.IOP_HW_REGS[idx] = (newBlocks << 16) | words;
        }

        public bool Dma8(uint madr, uint bcr, uint chcr)
        {
            uint sizeBytes = DecodeDma8Bytes(bcr);

            if (!pluggedIn)
                return true;

            // DEV9 DMA8 is also bus-visible even when no SMAP/HDD backend is attached.
            // Detached devices complete deterministically through the same DMA path.
            if ((speedDmaCtrl & SPD_DMA_TO_SMAP) != 0)
            {
                if ((chcr & 0x01000201u) == 0x01000201u)
                    networkAdapter.DmaIopToSmap(madr, sizeBytes, finalChunk: true, NativeHelpers.IopRamPtr);
                else
                {
                    uint copied = networkAdapter.DmaSmapToIop(madr, sizeBytes, finalChunk: true, NativeHelpers.IopRamPtr);
                    if (copied != 0)
                        InvalidateIopRange(madr, copied);
                }
                return true;
            }

            if (hardDrive.Present)
                return TransferHddDma(madr, sizeBytes, (chcr & 1) != 0) == sizeBytes;

            switch (chcr & 0x01000201u)
            {
                case 0x01000201u: // IOP -> DEV9/SPEED FIFO
                    Dma8IopToDev9(madr, sizeBytes);
                    return true;

                case 0x01000200u: // DEV9/SPEED FIFO -> IOP
                    Dma8Dev9ToIop(madr, sizeBytes);
                    return true;

                default:
                    return true;
            }
        }

        public static bool Dma8Static(uint madr, uint bcr, uint chcr)
        {
            return instance.Dma8(madr, bcr, chcr);
        }

        private static uint DecodeDma8Bytes(uint bcr)
        {
            uint blocks = (bcr >> 16) & 0xFFFFu;
            uint words = bcr & 0xFFFFu;

            if (blocks == 0 || words == 0)
                return 0;

            return blocks * words * 4u;
        }

        private unsafe uint TransferHddDma(uint madr, uint bytes, bool write)
        {
            if ((speedXfrCtrl & SPD_XFR_DMAEN) == 0 || (speedIfCtrl & SPD_IF_ATA_DMAEN) == 0 ||
                ((speedXfrCtrl & SPD_XFR_WRITE) != 0) != write) return 0;
            uint done = 0;
            while (done < bytes)
            {
                uint address = (madr + done) & 0x1FFFFF;
                int count = (int)Math.Min(bytes - done, 0x200000u - address);
                uint copied = hardDrive.TransferDma(new Span<byte>((void*)(NativeHelpers.IopRamPtr + address), count), write);
                global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((void*)(NativeHelpers.IopRamPtr + address), copied, !write);
                done += copied;
                if (copied < count) break;
            }
            if (!write && done != 0) InvalidateIopRange(madr, done);
            UpdateFifoInterrupts();
            return done;
        }

        private unsafe void Dma8IopToDev9(uint madr, uint sizeBytes)
        {
            if (sizeBytes == 0)
                return;

            fixed (byte* fifoPtr = fifo)
            {
                NativeHelpers.CopyWrapped(
                    NativeHelpers.IopRamPtr,
                    0x00200000u,
                    madr & 0x001FFFFFu,
                    (nuint)fifoPtr,
                    FifoCapacityBytes,
                    (uint)(fifoWriteBytes % FifoCapacityBytes),
                    sizeBytes);
            }

            fifoWriteBytes += (int)sizeBytes;
            if (fifoWriteBytes - fifoReadBytes > FifoCapacityBytes)
                fifoReadBytes = fifoWriteBytes - FifoCapacityBytes;

            UpdateFifoInterrupts();
        }

        private unsafe void Dma8Dev9ToIop(uint madr, uint sizeBytes)
        {
            if (sizeBytes == 0)
                return;

            uint available = fifoReadBytes < fifoWriteBytes ? (uint)(fifoWriteBytes - fifoReadBytes) : 0u;
            uint copied = Math.Min(sizeBytes, available);

            if (copied != 0)
            {
                fixed (byte* fifoPtr = fifo)
                {
                    NativeHelpers.CopyWrapped(
                        (nuint)fifoPtr,
                        FifoCapacityBytes,
                        (uint)(fifoReadBytes % FifoCapacityBytes),
                        NativeHelpers.IopRamPtr,
                        0x00200000u,
                        madr & 0x001FFFFFu,
                        copied);
                }

                fifoReadBytes += (int)copied;
            }

            uint remaining = sizeBytes - copied;
            if (remaining != 0)
                NativeHelpers.ZeroFillWrapped(NativeHelpers.IopRamPtr, 0x00200000u, (madr + copied) & 0x001FFFFFu, remaining);

            InvalidateIopRange(madr, sizeBytes);

            if (fifoReadBytes > fifoWriteBytes)
                fifoWriteBytes = fifoReadBytes;

            UpdateFifoInterrupts();
        }

        private static void InvalidateIopRange(uint addr, uint byteCount)
        {
            if (byteCount == 0)
                return;

            const uint ramBytes = 0x00200000u;
            uint startByte = addr & (ramBytes - 1u);
            uint firstBytes = Math.Min(byteCount, ramBytes - startByte);
            int start = (int)(startByte >> 2);
            int words = (int)((firstBytes + 3u) >> 2);
            instance.hw.iop.InvalidateICacheWriteRange(start, words, RAM.IOP);

            uint remaining = byteCount - firstBytes;
            if (remaining != 0)
            {
                words = (int)((remaining + 3u) >> 2);
                instance.hw.iop.InvalidateICacheWriteRange(0, words, RAM.IOP);
            }
        }

        private uint ReadSmap(uint offset, int size)
        {
            return networkAdapter.Read(offset, size);
        }

        private void WriteSmap(uint offset, uint value, int size)
        {
            networkAdapter.Write(offset, value, size);
        }

        private void RaiseSmapInterrupt(ushort bits)
        {
            speedIntrStat |= (ushort)(bits & SMAP_INTR_BITMSK);
            CheckDev9Irq();
        }

        private void ScheduleSmapInterrupt(ushort bits, uint delayTicks)
        {
            if (delayTicks == 0)
            {
                RaiseSmapInterrupt(bits);
                return;
            }

            hw.ScheduleEvent(delayTicks, raiseScheduledSmapInterrupt, (ulong)(bits & SMAP_INTR_BITMSK));
        }

        // Built once in the constructor: a method group here is a new delegate per event.
        private readonly Action<ulong> raiseScheduledSmapInterrupt;

        private void RaiseScheduledSmapInterrupt(ulong bits)
        {
            RaiseSmapInterrupt((ushort)bits);
        }

        private void ClearSmapInterrupt(ushort bits)
        {
            speedIntrStat &= unchecked((ushort)~(bits & SMAP_INTR_BITMSK));
            CheckDev9Irq();
        }

        private uint ReadAbsentFlash(uint offset, int size)
        {
            return ReadBacking(offset, size);
        }

        private void WriteAbsentFlash(uint offset, uint value, int size)
        {
            WriteBacking(offset, value, size);
        }

        private uint ReadFlash(uint offset, int size)
        {
            uint baseOffset = offset >= 0x7000u ? 0x7000u + FLASH_BASE : FLASH_BASE;
            uint off = (offset - baseOffset) & 0x1FFFu;
            uint b0 = flash[off];
            if (size == 0) return b0;
            uint b1 = flash[(off + 1) & 0x1FFFu];
            if (size == 1) return b0 | (b1 << 8);
            uint b2 = flash[(off + 2) & 0x1FFFu];
            uint b3 = flash[(off + 3) & 0x1FFFu];
            return b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
        }

        private void WriteFlash(uint offset, uint value, int size)
        {
            uint baseOffset = offset >= 0x7000u ? 0x7000u + FLASH_BASE : FLASH_BASE;
            uint off = (offset - baseOffset) & 0x1FFFu;
            flash[off] = (byte)value;
            if (size >= 1) flash[(off + 1) & 0x1FFFu] = (byte)(value >> 8);
            if (size >= 2)
            {
                flash[(off + 2) & 0x1FFFu] = (byte)(value >> 16);
                flash[(off + 3) & 0x1FFFu] = (byte)(value >> 24);
            }
        }

        private uint ReadBacking(uint offset, int size)
        {
            offset &= 0x7FFFu;
            uint b0 = regs[offset];
            if (size == 0) return b0;
            uint b1 = regs[(offset + 1) & 0x7FFFu];
            if (size == 1) return b0 | (b1 << 8);
            uint b2 = regs[(offset + 2) & 0x7FFFu];
            uint b3 = regs[(offset + 3) & 0x7FFFu];
            return b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
        }

        private void WriteBacking(uint offset, uint value, int size)
        {
            offset &= 0x7FFFu;
            regs[offset] = (byte)value;
            if (size >= 1) regs[(offset + 1) & 0x7FFFu] = (byte)(value >> 8);
            if (size >= 2)
            {
                regs[(offset + 2) & 0x7FFFu] = (byte)(value >> 16);
                regs[(offset + 3) & 0x7FFFu] = (byte)(value >> 24);
            }
        }

        private static uint NormalizeOffset(uint offset)
        {
            if ((offset & 0xFFFF0000u) == 0x1F800000u)
                return offset - 0x1F801000u; // 0x1F808000 DEV9 becomes 0x7000 expansion-relative

            if ((offset & 0xFFFF0000u) == 0xBF800000u)
                return offset - 0xBF801000u;

            if ((offset & 0xFF000000u) == 0x1E000000u || (offset & 0xFF000000u) == 0xBE000000u)
                return offset & 0x00FFFFFFu;

            if ((offset & 0xFFFF0000u) == 0x10000000u)
                return offset - 0x10000000u;

            if ((offset & 0xFF000000u) == 0x90000000u || (offset & 0xFF000000u) == 0xB0000000u)
                return offset & 0x00FFFFFFu;

            return offset & 0xFFFFu;
        }

        private static bool IsAta(uint offset) =>
            (offset >= ATA_SPEED_BASE && offset <= ATA_SPEED_END) ||
            (offset >= ATA_EXPANSION_BASE && offset <= ATA_EXPANSION_END) ||
            (offset >= ATA_BASE && offset <= ATA_END);
        private static bool IsSmap(uint offset) =>
            (offset >= SMAP_BASE && offset < FLASH_BASE) ||
            (offset >= (0x7000u + SMAP_BASE) && offset < (0x7000u + FLASH_BASE));

        private static bool IsFlash(uint offset) =>
            (offset >= FLASH_BASE && offset <= FLASH_END) ||
            (offset >= (0x7000u + FLASH_BASE) && offset <= (0x7000u + FLASH_END));

        private static bool IsLegacyDev9(uint offset) => offset >= DEV9_LEGACY_BASE && offset <= DEV9_LEGACY_END;
        private static bool IsCanonicalSpeed(uint offset) => offset <= 0x007F;
        private static bool IsExpansionSpeed(uint offset) => offset >= 0x7000u && offset <= 0x707Fu;
        private static bool IsSpeedOrLegacyDev9(uint offset) => IsLegacyDev9(offset) || IsCanonicalSpeed(offset) || IsExpansionSpeed(offset);

        private static uint ToSpeedOffset(uint offset)
        {
            if (IsLegacyDev9(offset))
                return offset - DEV9_LEGACY_BASE;

            if (IsExpansionSpeed(offset))
                return offset - 0x7000u;

            return offset;
        }

        private bool ShouldLogDisabled(uint offset) => IsAta(offset) || IsSpeedOrLegacyDev9(offset) || IsSmap(offset) || IsFlash(offset);

        private bool ShouldLogRead(uint offset)
        {
            if (IsAta(offset))
            {
                uint a = (offset - ATA_BASE) & 0x0Fu;
                return a == 0x07u || a == 0x01u || a == 0x0Eu || a == 0x00u;
            }

            return IsSpeedOrLegacyDev9(offset) || IsSmap(offset) || IsFlash(offset);
        }

        private static uint ExtractBySize(uint raw, uint off, int size)
        {
            if (size == 0)
                return raw & 0xFFu;

            if (size == 1)
                return raw & 0xFFFFu;

            return raw;
        }

        // Scoped to this class's own core register/protocol state. NetworkAdapter
        // (live TCP/pcap sockets) and HardDrive (a live ATA image file handle) hold
        // OS-level resources that can't be meaningfully serialized into bytes and
        // get re-established fresh on load, same as any live external connection
        // in a save-state system -- not a gap specific to this codebase.
        public byte[] DumpState()
        {
            using var deviceState = new System.IO.MemoryStream();
            using (var writer = new System.IO.BinaryWriter(deviceState, System.Text.Encoding.UTF8, true))
            {
                hardDrive.WriteState(writer);
                networkAdapter.WriteState(writer);
                foreach (ushort value in eeprom) writer.Write(value);
            }
            byte[] data = new byte[38 + regs.Length + fifo.Length + flash.Length + deviceState.Length];
            int offset = 0;

            data[offset++] = (byte)(pluggedIn ? 1 : 0);
            data[offset++] = (byte)(hddPresent ? 1 : 0);
            data[offset++] = (byte)(networkPresent ? 1 : 0);
            data[offset++] = (byte)(flashPresent ? 1 : 0);
            data[offset++] = (byte)(eepromPresent ? 1 : 0);

            data[offset++] = (byte)speedIntrStat;
            data[offset++] = (byte)(speedIntrStat >> 8);
            data[offset++] = (byte)speedIntrMask;
            data[offset++] = (byte)(speedIntrMask >> 8);
            data[offset++] = (byte)speedDmaCtrl;
            data[offset++] = (byte)(speedDmaCtrl >> 8);
            data[offset++] = (byte)speedXfrCtrl;
            data[offset++] = (byte)(speedXfrCtrl >> 8);
            data[offset++] = (byte)speedIfCtrl;
            data[offset++] = (byte)(speedIfCtrl >> 8);
            data[offset++] = (byte)speedPioDir;
            data[offset++] = (byte)(speedPioDir >> 8);
            data[offset++] = (byte)speedPioData;
            data[offset++] = (byte)(speedPioData >> 8);
            data[offset++] = (byte)speedPioMode;
            data[offset++] = (byte)(speedPioMode >> 8);
            data[offset++] = (byte)speedMdmaMode;
            data[offset++] = (byte)(speedMdmaMode >> 8);
            data[offset++] = (byte)speedUdmaMode;
            data[offset++] = (byte)(speedUdmaMode >> 8);

            data[offset++] = eepromState;
            data[offset++] = eepromCommand;
            data[offset++] = eepromAddress;
            data[offset++] = eepromBit;
            data[offset++] = eepromDir;

            data[offset++] = (byte)fifoReadBytes;
            data[offset++] = (byte)(fifoReadBytes >> 8);
            data[offset++] = (byte)(fifoReadBytes >> 16);
            data[offset++] = (byte)(fifoReadBytes >> 24);
            data[offset++] = (byte)fifoWriteBytes;
            data[offset++] = (byte)(fifoWriteBytes >> 8);
            data[offset++] = (byte)(fifoWriteBytes >> 16);
            data[offset++] = (byte)(fifoWriteBytes >> 24);

            for (int i = 0; i < regs.Length; i++)
                data[offset++] = regs[i];
            for (int i = 0; i < fifo.Length; i++)
                data[offset++] = fifo[i];
            for (int i = 0; i < flash.Length; i++)
                data[offset++] = flash[i];

            deviceState.GetBuffer().AsSpan(0, (int)deviceState.Length).CopyTo(data.AsSpan(offset));
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            pluggedIn = stateData[offset++] != 0;
            hddPresent = stateData[offset++] != 0;
            networkPresent = stateData[offset++] != 0;
            flashPresent = stateData[offset++] != 0;
            eepromPresent = stateData[offset++] != 0;

            speedIntrStat = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;
            speedIntrMask = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;
            speedDmaCtrl = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;
            speedXfrCtrl = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;
            speedIfCtrl = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;
            speedPioDir = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;
            speedPioData = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;
            speedPioMode = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;
            speedMdmaMode = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;
            speedUdmaMode = (ushort)(stateData[offset] | (stateData[offset + 1] << 8)); offset += 2;

            eepromState = stateData[offset++];
            eepromCommand = stateData[offset++];
            eepromAddress = stateData[offset++];
            eepromBit = stateData[offset++];
            eepromDir = stateData[offset++];

            fifoReadBytes = stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24);
            offset += 4;

            fifoWriteBytes = stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24);
            offset += 4;

            for (int i = 0; i < regs.Length; i++)
                regs[i] = stateData[offset++];
            for (int i = 0; i < fifo.Length; i++)
                fifo[i] = stateData[offset++];
            for (int i = 0; i < flash.Length; i++)
                flash[i] = stateData[offset++];            using var deviceState = new System.IO.MemoryStream(stateData, offset, stateData.Length - offset, false);
            using var reader = new System.IO.BinaryReader(deviceState);
            hardDrive.ReadState(reader);
            networkAdapter.ReadState(reader);
            for (int i = 0; i < eeprom.Length; i++) eeprom[i] = reader.ReadUInt16();
        }
    }
}
