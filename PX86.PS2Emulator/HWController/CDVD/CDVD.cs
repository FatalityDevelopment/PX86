using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd : IDisposable
    {
        public static Cdvd instance;

        public bool DebugCdvd = false;
        public static bool DnasTraceEnabled = false;
        public static bool DnasAuthSectorTraceEnabled = true;

        // Compatibility fields kept for old harness/Program references. Debug dumping is disabled.
        public bool debugDumpStreamFile = false;


        private readonly HWController hw;
        private readonly Action<ulong> abortCompleteEventCallback;
        private ulong abortGeneration;
        private bool abortPending;

        internal const uint NCOMMAND = 0x04;
        private const uint NDATAIN = 0x05;
        private const uint READY = 0x05;
        private const uint ERROR = 0x06;
        private const uint HOWTO = 0x06;
        private const uint BREAK = 0x07;
        private const uint INTR_STAT = 0x08;
        private const uint STATUS = 0x0A;
        private const uint STATUS_STICKY = 0x0B;
        private const uint NDATAOUT = 0x0C;
        private const uint DISC_TYPE = 0x0F;
        internal const uint SCOMMAND = 0x16;
        private const uint SDATAIN = 0x17;
        private const uint SREADY = 0x17;
        internal const uint SDATAOUT = 0x18;

        private const byte READY_READY = 0x4C;
        private const byte READY_BUSY = 0x8C;
        private const byte SREADY_READY = 0x40;
        private const byte SREADY_BUSY = 0x00;

        private const byte INTR_COMPLETE = 0x01;
        private const byte READY_FLAG_READY = 0x40;
        private const byte READY_FLAG_ERROR = 0x01;
        private const byte READY_FLAG_DEV9CON = 0x04;

        private static readonly byte[] NCommandParamLength = new byte[]
        {
            0, 0, 0, 0, 0, 4, 11, 11, 11, 1, 255, 255, 7, 2, 11, 1
        };

        // Disc types used by PS2 CDVDMAN-ish code.
        private const byte CDVD_DISC_NO_DISC = 0x00;
        private const byte CDVD_DISC_DETECT = 0x01;
        private const byte CDVD_DISC_DETECT_CD = 0x02;
        private const byte CDVD_DISC_DETECT_DVD_SINGLE = 0x03;
        private const byte CDVD_DISC_PS2_DVD = 0x14;
        private const byte CDVD_DISC_PS2_CD = 0x12;
        private const byte CDVD_DISC_INVALID = 0xFD;

        private const byte CDVD_STATUS_STOP = 0x00;
        private const byte CDVD_STATUS_TRAY_OPEN = 0x01;
        private const byte CDVD_STATUS_SPIN = 0x02;
        private const byte CDVD_STATUS_READ = 0x06;
        private const byte CDVD_STATUS_PAUSE = 0x0A;
        private const byte CDVD_STATUS_SEEK = 0x12;

        private const int N_DELAY_TICKS = 0;
        private const int S_DELAY_TICKS = 0;
        private const int SECTOR_SIZE = 2048;

        private readonly GCHandle regsHandle;
        internal readonly byte* CDVD_REGS8;

        internal readonly List<byte> nParam = new List<byte>();
        internal readonly Queue<byte> sParam = new Queue<byte>();
        private readonly Queue<byte> nResult = new Queue<byte>();
        internal readonly Queue<byte> sResult = new Queue<byte>();

        private readonly byte[] dmaSector = new byte[2368];
        private int dmaSectorSize;
        private int dmaSectorPos;
        private bool readActive;
        private bool readDvd;
        private uint readLsn;
        private uint readRemaining;
        private int readBlockSize;
        private int readDataDelay;
        private bool readDataReady;
        private ulong readDataReadyGeneration;
        private FileStream driveStream;
        private string drive;
        private string mountedRoot;
        private bool mountedDriveMode;
        private int rawSectorSize;
        private int rawSectorDataOffset;
        private long rawImageOffset;
        private CueSheet cue;
        private bool virtualIsoReady;
        private VirtualIsoEntry virtualRoot;
        private readonly Dictionary<uint, byte[]> virtualIsoSectors = new Dictionary<uint, byte[]>();
        private readonly List<VirtualFileExtent> virtualFileExtents = new List<VirtualFileExtent>();
        private readonly List<VirtualFileExtent> isoFileExtents = new List<VirtualFileExtent>();
        private FileStream virtualSectorStream;
        private string virtualSectorStreamPath;
        private readonly FileStream[] virtualSectorStreams = new FileStream[8];
        private readonly string[] virtualSectorPaths = new string[8];
        private readonly ulong[] virtualSectorUses = new ulong[8];
        private ulong virtualSectorUse;
        private bool driveOpen;
        private long driveLength;
        private uint dvdLayer1Start; // Mounted-media metadata; zero for single-layer discs.
        private byte discType;

        private byte activeNCommand;
        private byte activeSCommand;
        private int nDelay;
        private int sDelay;

        private uint pendingLsn;
        private uint pendingSectors;
        private uint pendingDest;
        private bool pendingRead;

        private byte howTo;

        private bool readCommandWaitingForDma3;
        private byte readCommandWaitingCommand;
        private bool readCommandParamError;

        private readonly byte[] sectorBuffer = new byte[SECTOR_SIZE];

        internal readonly byte[] key = new byte[16];
        internal byte keyXor;
        private byte decSet;

        // Final five-byte DNAS Disc ID owned by the currently mounted media.
        // It is resolved exactly once when the disc is mounted and remains stable
        // until that media is ejected or replaced. Database XX bytes are generated
        // once at mount time; a missing/invalid database entry generates all five.
        private readonly byte[] mountedDnasId = new byte[5];
        private bool mountedDnasIdValid;

        // A byte view of the authoritative RAM, never a separate NVM allocation.
        private static Span<byte> NvmBytes => MemoryMarshal.AsBytes(RAM.NVM.AsSpan());
        private string? nvmOverridePath;
        private bool nvmDirty;
        private uint mechaconVersion = 0x00020603;
        // CDVD RTC crystal: 32.768 kHz. The emulator's hardware second is the
        // cycle rate which produces 30 vblank frames from the current scanline
        // timing model, so RTC and timers stay phase-locked to emulated time.
        private const ulong RtcInputClockHz = EmulatedTiming.EeCyclesPerSecond;
        private const uint RtcCrystalTicksPerSecond = (uint)EmulatedTiming.CdvdRtcCrystalHz;
        private DateTime rtcBaseTime;
        private ulong rtcCrystalNumeratorRemainder;
        private uint rtcCrystalTickRemainder;
        private bool rtcClockValid;
        private bool configOpen;
        private int configReadOffset;
        private int configReadWrite;
        private int configOffset;
        private int configNumBlocks;
        private int configBlockIndex;

        // Mechacon Remote2 action-disable mask. S 0x1F writes this state and
        // S 0x26 reads it back. It is device state, not a model/identity value.
        private ushort remote2ActionMask;

        private readonly byte[] mgBuffer = new byte[65536];
        private readonly byte[] mgKbit = new byte[16];
        private readonly byte[] mgKcon = new byte[16];
        private int mgSize;
        private int mgMaxSize;
        private int mgDataType;

        private struct NvramLayout
        {
            public int BiosVersion;
            public int Config0Offset;
            public int Config1Offset;
            public int Config2Offset;
            public int ConsoleIdOffset;
            public int IlinkIdOffset;
            public int ModelNumOffset;
            public int RegParamsOffset;
            public int MacOffset;
        }

        private static readonly NvramLayout LayoutPreV170 = new NvramLayout
        {
            BiosVersion = 0x00000000,
            Config0Offset = 0x00000280,
            Config1Offset = 0x00000300,
            Config2Offset = 0x00000200,
            ConsoleIdOffset = 0x000001C8,
            IlinkIdOffset = 0x000001C0,
            ModelNumOffset = 0x000001A0,
            RegParamsOffset = 0x00000180,
            MacOffset = 0x00000198
        };

        private static readonly NvramLayout LayoutV170Plus = new NvramLayout
        {
            BiosVersion = 0x00000146, // v1.70, encoded as (major<<8)|minorDecimal
            Config0Offset = 0x00000270,
            Config1Offset = 0x000002B0,
            Config2Offset = 0x00000200,
            ConsoleIdOffset = 0x000001F0,
            IlinkIdOffset = 0x000001E0,
            ModelNumOffset = 0x000001B0,
            RegParamsOffset = 0x00000180,
            MacOffset = 0x00000198
        };

        // Active layout, chosen by SelectNvmLayout() once the BIOS is loaded. Defaults to
        // the pre-v1.70 table (correct for the SCPH-30001 v1.60 BIOS this build targets).
        private NvramLayout nvmLayout = LayoutPreV170;

        public string Drive
        {
            get => drive ?? string.Empty;
            set => SetDisc(value);
        }

        public bool HasDisc => driveOpen;

        public Cdvd(HWController HW)
        {
            abortCompleteEventCallback = AbortCompleteEvent;
            hw = HW;
            instance = this;

            regsHandle = GCHandle.Alloc(RAM.CDVD_REGS, GCHandleType.Pinned);
            CDVD_REGS8 = (byte*)regsHandle.AddrOfPinnedObject();

            InitializeRtcClock(DateTime.Now);
            Reset();

            // No hardcoded media path here. Set Drive to either an ISO/bin image path,
            // a mounted disc root, or a raw drive path. SetDisc() selects the backend.
        }

        public static uint ReadStatic(uint offset, int size)
        {
            if (instance == null)
                return 0;

            return size switch
            {
                0 => instance.Read8(offset),
                1 => instance.Read16(offset),
                2 => instance.Read32(offset),
                _ => instance.Read8(offset)
            };
        }

        public static void WriteStatic(uint offset, uint value, int size)
        {
            if (instance == null)
                return;

            switch (size)
            {
                case 0:
                    instance.Write8(offset, (byte)value);
                    break;
                case 1:
                    instance.Write16(offset, (ushort)value);
                    break;
                case 2:
                    instance.Write32(offset, value);
                    break;
                default:
                    instance.Write8(offset, (byte)value);
                    break;
            }
        }

    }
}
