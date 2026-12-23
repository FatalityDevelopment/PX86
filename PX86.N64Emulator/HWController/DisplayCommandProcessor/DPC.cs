using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    // The display command processor owns command decoding and RDP state.
    // RDP rasterization and texture-memory operations execute on Vulkan.
    public sealed unsafe partial class DPC
    {
        public struct TileDescriptor
        {
            public uint Format, Size, Line, Tmem, Palette;
            public uint ClampT, MirrorT, MaskT, ShiftT;
            public uint ClampS, MirrorS, MaskS, ShiftS;
            public uint Uls, Ult, Lrs, Lrt;
        }

        public readonly TileDescriptor[] Tiles = new TileDescriptor[8];

        public const int MaximumOperations = 4096;
        // Decoded operations accumulate across DPC_END writes until the renderer
        // submits them. The renderer points this at its GPU staging memory; the
        // block allocated here serves until then (and a renderer-less host).
        public readonly DrawOperation* OwnedOperations = (DrawOperation*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc(
            (nuint)(MaximumOperations * sizeof(DrawOperation)), 64);
        public DrawOperation* Operations;
        public int OperationCount;
        // Commands decoded since power-on (the metrics window's RDP rate).
        public long Commands;
        public bool startRec = false;
        public bool SubmissionPending;
        private bool awaitingPacket;
        // DMA reads 64-bit units independently of RDP packet decoding. A command
        // may cross DPC_END submissions (or a wrapped XBUS command buffer).
        private uint activeEnd;
        private readonly uint[] pendingWords = new uint[44];
        private int pendingWordCount;
        private uint pendingCommandAddress;
        public string Error = string.Empty;

        public const uint OperationFill = 1;
        public const uint OperationTriangle = 2;
        public const uint OperationLoad = 3;
        public const uint OperationRectangle = 4;

        // One entry corresponds to one hardware draw/load command, in stream order.
        // Triangle coefficients are copied once at decode time so SP DMA can safely
        // reuse its output buffer after completion, including the XBUS DMEM path.
        // The layout is the GPU's: 128 words, fields at the word indices the RDP
        // shaders read (Kind = 0 ... SecondTilePalette = 48, TmemVersion = 49,
        // TmemWrite = 50, NextTmemEvent = 51, decoded edges = 52..60,
        // DrawFlags = 61, Packet = 64).
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public unsafe struct DrawOperation
        {
            public uint Kind, Command, CommandBytes, Opcode;
            public uint Address, Width, Size, Depth;
            public uint Left, Top, Right, Bottom;
            public uint ScissorLeft, ScissorTop, ScissorRight, ScissorBottom;
            public uint FillColor, PrimitiveColor, PrimitiveDepth, EnvironmentColor, BlendColor, FogColor;
            public uint OtherModesHigh, OtherModesLow, CombineHigh, CombineLow;
            public uint TextureAddress, TextureWidth, TextureSize, TextureFormat;
            public uint TileFormat, TileSize, TileLine, TileTmem, TilePalette;
            public uint TileS, TileT, LoadDxt, TileBoundsS, TileBoundsT;
            public uint SecondTileLine, SecondTileTmem, SecondTileFormat, SecondTileSize;
            public uint SecondTileS, SecondTileT, SecondTileBoundsS, SecondTileBoundsT, SecondTilePalette;
            // Set by the renderer: the TMEM state this draw samples, and whether
            // the load pass stores that state at this draw.
            public uint TmemVersion, TmemWrite;
            public uint NextTmemEvent;
            public int YH, YM, YL;
            public int XH, XM, XL;
            public int DxH, DxM, DxL;
            // Bit 0: left major edge; 1: second texel; 2: noise; 3: LOD.
            public uint DrawFlags;
            public fixed uint Reserved[2];
            public fixed uint Packet[64];
        }

        public DPC()
        {
            Registers = new RegisterFile();
            Operations = OwnedOperations;
        }

        public void Reset()
        {
            Start = End = Current = Clock = BufferBusy = PipeBusy = TmemBusy = 0;
            Status = 0x80;
            ImageAddress = ImageWidth = ImageSize = DepthAddress = 0;
            TextureAddress = TextureWidth = TextureSize = TextureFormat = 0;
            FillColor = PrimitiveColor = PrimitiveLodFraction = PrimitiveDepth = PrimitiveDelta = EnvironmentColor = BlendColor = FogColor = CombineHigh = CombineLow = 0;
            KeyCenter = KeyScale = KeyWidthGB = KeyWidthR = ConvertK0 = ConvertK1 = ConvertK2 = ConvertK3 = ConvertK4 = ConvertK5 = 0;
            OtherModes = OtherModesLow = 0;
            ScissorLeft = ScissorTop = 0;
            ScissorRight = ScissorBottom = 1024;
            Tiles.AsSpan().Clear();
            OperationCount = 0;
            SubmissionPending = false;
            awaitingPacket = false;
            activeEnd = 0;
            pendingWordCount = 0;
            pendingCommandAddress = 0;
            Error = string.Empty;
        }

        // DP clock increments in RCP cycles even while no commands are active.
        public void Advance(long rcpCycles)
        {
            if (rcpCycles > 0)
                Clock = (uint)((Clock + (ulong)rcpCycles) & 0x00ffffffu);
        }

        public uint Read(uint address)
        {
            return (address & 0x1f) switch
            {
                0x00 => Start, 0x04 => End, 0x08 => Current, 0x0c => Status,
                0x10 => Clock, 0x14 => BufferBusy, 0x18 => PipeBusy, 0x1c => TmemBusy,
                _ => 0
            };
        }

        // The written START/END values are pending DMA pointers. The active
        // range remains intact until its last 64-bit unit has been fetched.
        private void AcceptPointers()
        {
            if ((Status & 2u) != 0 || Current < activeEnd)
                return;
            if ((Status & 0x400u) != 0)
            {
                Current = Start;
                activeEnd = Start;
                Status &= ~0x400u;
            }
            if ((Status & 0x200u) != 0)
            {
                activeEnd = End;
                Status &= ~0x200u;
            }
        }

        private void RefreshSubmission()
        {
            SubmissionPending = (Status & 2u) == 0 && Current < activeEnd;
        }

        public void Write(uint address, uint value)
        {
            switch (address & 0x1f)
            {
                case 0x00:
                    Start = value & 0x00fffff8;
                    Status |= 0x400;
                    AcceptPointers();
                    RefreshSubmission();
                    break;
                case 0x04:
                    End = value & 0x00fffff8;
                    Status |= 0x200;
                    AcceptPointers();
                    RefreshSubmission();
                    break;
                case 0x0c:
                    if ((value & 0x0001) != 0) Status &= ~1u;
                    if ((value & 0x0002) != 0) Status |= 1;
                    if ((value & 0x0004) != 0) Status &= ~2u;
                    if ((value & 0x0008) != 0) Status |= 2;
                    if ((value & 0x0010) != 0) Status &= ~4u;
                    if ((value & 0x0020) != 0) Status |= 4;
                    if ((value & 0x0040) != 0) TmemBusy = 0;
                    if ((value & 0x0080) != 0) PipeBusy = 0;
                    if ((value & 0x0100) != 0) BufferBusy = 0;
                    if ((value & 0x0200) != 0) Clock = 0;
                    AcceptPointers();
                    RefreshSubmission();
                    break;
            }
        }

        private uint ReadCommandWord(uint position)
        {
            if ((Status & 1u) != 0)
                return *(uint*)(RAM.SPDMEMPtr + (position & 0xfff));
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.DeviceAccess(position, 4, false);
            return position <= RAM.InstalledRDRAMSize - 4
                ? *(uint*)(RAM.RDRAMPtr + position) : 0;
        }

        // DMA fetches data in 8-byte units, even if the RDP has not yet received
        // the entire packet. This keeps CURRENT usable by FIFO microcode and
        // preserves partial commands across DPC_END submissions and XBUS wraps.
        // The renderer submits when the 4096-operation buffer is full.
        public int Prepare(out uint completedAddress, out bool fullSync, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            awaitingPacket = false;
            Error = string.Empty;
            fullSync = false;
            completedAddress = Current;
            if ((Status & 2u) != 0 || Current >= activeEnd)
                return 0;

            uint position = Current;
            while (position < activeEnd)
            {
                bool buffered = pendingWordCount != 0;
                uint commandAddress = buffered ? pendingCommandAddress : position;
                uint word0 = buffered ? pendingWords[0] : ReadCommandWord(position);
                uint word1 = buffered ? pendingWords[1] : ReadCommandWord(position + 4);
                uint opcode = (word0 >> 24) & 0x3f;
                uint commandBytes = opcode switch
                {
                    >= 0x08 and <= 0x0f => (uint)(32 + ((opcode & 4) != 0 ? 64 : 0) +
                        ((opcode & 2) != 0 ? 64 : 0) + ((opcode & 1) != 0 ? 16 : 0)),
                    0x24 or 0x25 => 16u,
                    _ => 8u
                };

                bool drawing = opcode is 0x30 or 0x33 or 0x34 or 0x24 or 0x25 or 0x36 or >= 0x08 and <= 0x0f;
                if (drawing && OperationCount == MaximumOperations &&
                    (ImageWidth != 0 || opcode is 0x30 or 0x33 or 0x34))
                {
                    completedAddress = position;
                    return 1;
                }

                uint bufferedBytes = (uint)pendingWordCount * 4;
                uint remaining = commandBytes - bufferedBytes;
                uint available = activeEnd - position;
                if (remaining > available)
                {
                    if (!buffered)
                        pendingCommandAddress = position;
                    uint words = available / 4;
                    for (uint i = 0; i < words; i++)
                        pendingWords[pendingWordCount + (int)i] = ReadCommandWord(position + i * 4);
                    pendingWordCount += (int)words;
                    position += available;
                    completedAddress = position;
                    awaitingPacket = true;
                    return 0;
                }
                if (buffered)
                {
                    for (uint i = 0; i < remaining / 4; i++)
                        pendingWords[pendingWordCount + (int)i] = ReadCommandWord(position + i * 4);
                }
                // Snapshot the exact RDP packet and pre-command state, not the later GPU submission.
                if (sRec != null)
                {
                    sRec.Tick(1, commandAddress, word0, word1);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, commandAddress, word0, word1);
                        if (sRec.LimitReached())
                        {
                            sRec.Reset();
                            startRec = false;
                        }
                    }
                    else if (sRec.IsRecording)
                    {
                        sRec.Stop(1);
                        sRec.Reset();
                    }
                }
                Commands++;
                switch (opcode)
                {
                    case 0x00:
                    case 0x26:
                    case 0x27:
                    case 0x28:
                        break;
                    case 0x29:
                        fullSync = true;
                        break;
                    case 0x2a:
                        KeyWidthGB = word0 & 0x00ffffffu;
                        KeyCenter = (KeyCenter & 0xff0000ffu) | (word1 & 0xff000000u) >> 8 |
                            (word1 & 0x0000ff00u);
                        KeyScale = (KeyScale & 0xff0000ffu) | (word1 & 0x00ff0000u) |
                            (word1 & 0x000000ffu) << 8;
                        break;
                    case 0x2b:
                        KeyWidthR = (word1 >> 16) & 0xfffu;
                        KeyCenter = (KeyCenter & 0x00ffffffu) | (word1 & 0x0000ff00u) << 16;
                        KeyScale = (KeyScale & 0x00ffffffu) | (word1 & 255u) << 24;
                        break;
                    case 0x2c:
                        ConvertK0 = (word0 >> 13) & 0x1ffu;
                        ConvertK1 = (word0 >> 4) & 0x1ffu;
                        ConvertK2 = ((word0 & 15u) << 5) | (word1 >> 27);
                        ConvertK3 = (word1 >> 18) & 0x1ffu;
                        ConvertK4 = (word1 >> 9) & 0x1ffu;
                        ConvertK5 = word1 & 0x1ffu;
                        break;
                    case 0x2d:
                        ScissorLeft = (word0 >> 14) & 0x3ff;
                        ScissorTop = (word0 >> 2) & 0x3ff;
                        ScissorRight = (word1 >> 14) & 0x3ff;
                        ScissorBottom = (word1 >> 2) & 0x3ff;
                        break;
                    case 0x2e:
                        PrimitiveDepth = (word1 >> 16) & 0xffff;
                        PrimitiveDelta = word1 & 0xffff;
                        break;
                    case 0x2f:
                        OtherModes = word0;
                        OtherModesLow = word1;
                        break;
                    case 0x37:
                        FillColor = word1;
                        break;
                    case 0x39:
                        BlendColor = word1;
                        break;
                    case 0x38:
                        FogColor = word1;
                        break;
                    case 0x3a:
                        PrimitiveColor = word1;
                        PrimitiveLodFraction = word0 & 255u;
                        break;
                    case 0x3b:
                        EnvironmentColor = word1;
                        break;
                    case 0x3c:
                        CombineHigh = word0;
                        CombineLow = word1;
                        break;
                    case 0x3e:
                        DepthAddress = word1 & 0x00ffffff;
                        break;
                    case 0x3d:
                        TextureAddress = word1 & 0x00ffffff;
                        TextureWidth = (word0 & 0x3ff) + 1;
                        TextureSize = (word0 >> 19) & 3;
                        TextureFormat = (word0 >> 21) & 7;
                        break;
                    case 0x3f:
                    {
                        uint format = (word0 >> 21) & 7;
                        ImageAddress = word1 & 0x00ffffff;
                        ImageSize = (word0 >> 19) & 3;
                        // Format values 5-7 are not RDP color-image formats.
                        // The renderer has no format field in DrawOperation and would
                        // otherwise treat an invalid 32-bit target as RGBA8888,
                        // allowing malformed command data to paint guest RDRAM.
                        // Keep the image registers but do not enqueue draws until
                        // another valid SetColorImage selects a framebuffer.
                        ImageWidth = format <= 4 ? (word0 & 0x3ff) + 1 : 0;
                        break;
                    }
                    case 0x35:
                    {
                        ref TileDescriptor tile = ref Tiles[(int)((word1 >> 24) & 7)];
                        tile.Format = (word0 >> 21) & 7;
                        tile.Size = (word0 >> 19) & 3;
                        tile.Line = (word0 >> 9) & 0x1ff;
                        tile.Tmem = word0 & 0x1ff;
                        tile.Palette = (word1 >> 20) & 0xf;
                        tile.ClampT = (word1 >> 19) & 1;
                        tile.MirrorT = (word1 >> 18) & 1;
                        tile.MaskT = (word1 >> 14) & 0xf;
                        tile.ShiftT = (word1 >> 10) & 0xf;
                        tile.ClampS = (word1 >> 9) & 1;
                        tile.MirrorS = (word1 >> 8) & 1;
                        tile.MaskS = (word1 >> 4) & 0xf;
                        tile.ShiftS = word1 & 0xf;
                        break;
                    }
                    case 0x32:
                    {
                        ref TileDescriptor tile = ref Tiles[(int)((word1 >> 24) & 7)];
                        tile.Uls = (word0 >> 12) & 0xfff;
                        tile.Ult = word0 & 0xfff;
                        tile.Lrs = (word1 >> 12) & 0xfff;
                        tile.Lrt = word1 & 0xfff;
                        break;
                    }
                    case 0x30:
                    case 0x33:
                    case 0x34:
                    case 0x24:
                    case 0x25:
                    case >= 0x08 and <= 0x0f:
                    case 0x36:
                    {
                        // Images past RDRAM and drawing before any color image write
                        // nothing (the GPU passes bound every access to RDRAM).
                        if (ImageWidth == 0 && opcode != 0x30 && opcode != 0x33 && opcode != 0x34)
                            break;
                        if (OperationCount == MaximumOperations)
                        {
                            completedAddress = position;
                            return 1;
                        }
                        ref DrawOperation op = ref Operations[OperationCount++];
                        op = default;
                        op.Command = commandAddress;
                        op.CommandBytes = commandBytes;
                        op.Opcode = opcode;
                        op.Kind = opcode == 0x36 ? OperationFill :
                            opcode is >= 0x08 and <= 0x0f ? OperationTriangle :
                            opcode is 0x24 or 0x25 ? OperationRectangle : OperationLoad;
                        op.Address = ImageAddress;
                        op.Width = ImageWidth;
                        op.Size = ImageSize;
                        op.Depth = DepthAddress;
                        op.ScissorLeft = ScissorLeft;
                        op.ScissorTop = ScissorTop;
                        op.ScissorRight = ScissorRight;
                        op.ScissorBottom = ScissorBottom;
                        op.FillColor = FillColor;
                        op.PrimitiveColor = PrimitiveColor;
                        op.PrimitiveDepth = PrimitiveDepth;
                        op.EnvironmentColor = EnvironmentColor;
                        op.BlendColor = BlendColor;
                        op.FogColor = FogColor;
                        op.CombineHigh = CombineHigh;
                        op.CombineLow = CombineLow;
                        op.OtherModesHigh = OtherModes;
                        op.OtherModesLow = OtherModesLow;
                        uint cycleType = (OtherModes >> 20) & 3u;
                        if (cycleType == 1u)
                            op.DrawFlags |= 2u;
                        if (cycleType < 2u)
                        {
                            // These selectors are invariant for every pixel of this draw.
                            uint rgbA = (CombineHigh >> 5) & 15u;
                            uint rgbB = (CombineLow >> 24) & 15u;
                            uint rgbC = CombineHigh & 31u;
                            uint rgbD = (CombineLow >> 6) & 7u;
                            uint alphaA = (CombineLow >> 21) & 7u;
                            uint alphaB = (CombineLow >> 3) & 7u;
                            uint alphaC = (CombineLow >> 18) & 7u;
                            uint alphaD = CombineLow & 7u;
                            if (rgbA == 2u || rgbB == 2u || rgbC is 2u or 9u || rgbD == 2u ||
                                alphaA == 2u || alphaB == 2u || alphaC == 2u || alphaD == 2u)
                                op.DrawFlags |= 2u;
                            if (rgbA == 7u || (cycleType == 1u && ((CombineHigh >> 20) & 15u) == 7u))
                                op.DrawFlags |= 4u;
                            if (rgbC == 13u || alphaC == 0u ||
                                (cycleType == 1u && (((CombineHigh >> 15) & 31u) == 13u || ((CombineHigh >> 9) & 7u) == 0u)))
                                op.DrawFlags |= 8u;
                        }
                        op.TextureAddress = TextureAddress;
                        op.TextureWidth = TextureWidth;
                        op.TextureFormat = TextureFormat;
                        op.TextureSize = TextureSize;
                        ref TileDescriptor sourceTile = ref Tiles[(int)((opcode is >= 0x08 and <= 0x0f ? word0 >> 16 : word1 >> 24) & 7)];
                        op.TileFormat = sourceTile.Format;
                        op.TileSize = sourceTile.Size;
                        op.TileLine = sourceTile.Line;
                        op.TileTmem = sourceTile.Tmem;
                        op.TilePalette = sourceTile.Palette;
                        op.TileS = sourceTile.ShiftS | (sourceTile.MaskS << 4) | (sourceTile.MirrorS << 8) | (sourceTile.ClampS << 9);
                        op.TileT = sourceTile.ShiftT | (sourceTile.MaskT << 4) | (sourceTile.MirrorT << 8) | (sourceTile.ClampT << 9);
                        ref TileDescriptor nextTile = ref Tiles[(int)(((opcode is >= 0x08 and <= 0x0f ? word0 >> 16 : word1 >> 24) + 1) & 7)];
                        op.SecondTileFormat = nextTile.Format;
                        op.SecondTileSize = nextTile.Size;
                        op.SecondTileLine = nextTile.Line;
                        op.SecondTileTmem = nextTile.Tmem;
                        op.SecondTilePalette = nextTile.Palette;
                        op.SecondTileS = nextTile.ShiftS | (nextTile.MaskS << 4) | (nextTile.MirrorS << 8) | (nextTile.ClampS << 9);
                        op.SecondTileT = nextTile.ShiftT | (nextTile.MaskT << 4) | (nextTile.MirrorT << 8) | (nextTile.ClampT << 9);
                        op.SecondTileBoundsS = nextTile.Uls | (nextTile.Lrs << 12);
                        op.SecondTileBoundsT = nextTile.Ult | (nextTile.Lrt << 12);
                        op.LoadDxt = opcode == 0x33 ? word1 & 0xfffu : 0u;
                        op.TileBoundsS = sourceTile.Uls | (sourceTile.Lrs << 12);
                        op.TileBoundsT = sourceTile.Ult | (sourceTile.Lrt << 12);
                        if (opcode == 0x36 || opcode == 0x24 || opcode == 0x25 || opcode is 0x30 or 0x33 or 0x34)
                        {
                            // Rectangle edges are 10.2. In 1-cycle and 2-cycle modes a
                            // pixel is drawn when its sample point x (y) lies in
                            // [UL, LR): both edges round up to whole pixels. Copy and
                            // fill modes draw whole spans with LR inclusive.
                            uint xl = (word0 >> 12) & 0xfff, yl = word0 & 0xfff;
                            uint xh = (word1 >> 12) & 0xfff, yh = word1 & 0xfff;
                            if (((OtherModes >> 20) & 3) >= 2)
                            {
                                op.Left = xh >> 2;
                                op.Top = yh >> 2;
                                op.Right = (xl >> 2) + 1;
                                op.Bottom = (yl >> 2) + 1;
                            }
                            else
                            {
                                op.Left = (xh + 3) >> 2;
                                op.Top = (yh + 3) >> 2;
                                op.Right = (xl + 3) >> 2;
                                op.Bottom = (yl + 3) >> 2;
                            }
                            if (opcode is 0x30 or 0x33 or 0x34)
                            {
                                op.Left = (word0 >> 12) & 0xfff;
                                op.Top = word0 & 0xfff;
                                op.Right = (word1 >> 12) & 0xfff;
                                // LoadBlock's last field is DXT, not the bottom
                                // coordinate. LoadDxt already holds its value.
                                op.Bottom = opcode == 0x33 ? op.Top : word1 & 0xfff;
                            }
                        }
                        else
                        {
                            // Triangle Y is signed 11.2 fixed-point.
                            int yh = ((int)(word1 << 18)) >> 18;
                            int yl = ((int)(word0 << 18)) >> 18;
                            op.Top = Math.Max(ScissorTop, (uint)Math.Clamp(yh >> 2, 0, 1024));
                            op.Bottom = Math.Min(ScissorBottom, (uint)Math.Clamp((yl + 3) >> 2, 0, 1024));

                            // Every horizontal span is between the major edge and
                            // one of the two minor edges. Their extrema occur at
                            // YH, YM, or YL (the edges are linear on each segment).
                            // Expand by two pixels for fixed-point rounding and the
                            // RDP's subpixel coverage samples, then intersect scissor.
                            op.Left = ScissorLeft;
                            op.Right = Math.Min(ScissorRight, ImageWidth);
                        }
                        if (op.Kind == OperationLoad && (op.Right < op.Left || op.Bottom < op.Top))
                        {
                            // Reversed coordinates load no texels; the tile still takes them.
                            sourceTile.Uls = op.Left;
                            sourceTile.Ult = op.Top;
                            sourceTile.Lrs = op.Right;
                            sourceTile.Lrt = opcode == 0x33 ? word1 & 0xfffu : op.Bottom;
                            OperationCount--;
                            break;
                        }
                        fixed (uint* packet = op.Packet)
                        {
                            for (uint i = 0; i < commandBytes / 4; i++)
                            {
                                packet[i] = buffered ? pendingWords[(int)i] : ReadCommandWord(position + i * 4);
                            }
                            packet[44] = op.SecondTileLine;
                            packet[45] = op.SecondTileTmem;
                            packet[46] = op.SecondTileFormat;
                            packet[47] = op.SecondTileSize;
                            packet[48] = op.SecondTileS;
                            packet[49] = op.SecondTileT;
                            packet[50] = op.SecondTileBoundsS;
                            packet[51] = op.SecondTileBoundsT;
                            packet[52] = op.SecondTilePalette;
                            packet[53] = op.FogColor;
                            packet[54] = op.BlendColor;
                            packet[55] = (PrimitiveLodFraction & 255u) | (PrimitiveDelta << 8);
                            packet[56] = KeyCenter;
                            packet[57] = KeyScale;
                            packet[58] = KeyWidthGB;
                            packet[59] = ConvertK4;
                            packet[60] = ConvertK5;
                            packet[61] = KeyWidthR;
                            packet[62] = ConvertK0 | (ConvertK1 << 9);
                            packet[63] = ConvertK2 | (ConvertK3 << 9);

                            if (op.Kind == OperationTriangle)
                            {
                                // Decode signed edge coefficients once. CPU binning and
                                // both GPU passes consume these same fixed-point values.
                                op.YH = (int)(packet[1] << 18) >> 18;
                                op.YM = (int)(packet[1] >> 16) << 18 >> 18;
                                op.YL = (int)(packet[0] << 18) >> 18;
                                op.XH = ((int)(packet[4] << 4) >> 4) & ~1;
                                op.XM = ((int)(packet[6] << 4) >> 4) & ~1;
                                op.XL = ((int)(packet[2] << 4) >> 4) & ~1;
                                op.DxH = ((int)(packet[5] << 2) >> 4) & ~1;
                                op.DxM = ((int)(packet[7] << 2) >> 4) & ~1;
                                op.DxL = ((int)(packet[3] << 2) >> 4) & ~1;
                                if ((packet[0] & 0x00800000u) != 0)
                                    op.DrawFlags |= 1u;
                                int ym = op.YM;
                                int yh = op.YH;
                                int yl = op.YL;
                                double top = (yh & ~3) / 4.0;
                                double middle = ym / 4.0;
                                double bottom = yl / 4.0;
                                double xh = ((int)(packet[4] << 4) >> 4) / 65536.0;
                                double xm = ((int)(packet[6] << 4) >> 4) / 65536.0;
                                double xl = ((int)(packet[2] << 4) >> 4) / 65536.0;
                                double majorSlope = ((int)(packet[5] << 2) >> 4) / 65536.0 * 4.0;
                                double middleSlope = ((int)(packet[7] << 2) >> 4) / 65536.0 * 4.0;
                                double lowSlope = ((int)(packet[3] << 2) >> 4) / 65536.0 * 4.0;
                                double majorAtMiddle = xh + (middle - top) * majorSlope;
                                double majorAtBottom = xh + (bottom - top) * majorSlope;
                                double minorAtMiddle = xm + (middle - top) * middleSlope;
                                double minorAtBottom = xl + (bottom - middle) * lowSlope;
                                double minimum = Math.Min(xh, Math.Min(xm, xl));
                                minimum = Math.Min(minimum, Math.Min(majorAtMiddle, majorAtBottom));
                                minimum = Math.Min(minimum, Math.Min(minorAtMiddle, minorAtBottom));
                                double maximum = Math.Max(xh, Math.Max(xm, xl));
                                maximum = Math.Max(maximum, Math.Max(majorAtMiddle, majorAtBottom));
                                maximum = Math.Max(maximum, Math.Max(minorAtMiddle, minorAtBottom));
                                op.Left = Math.Max(ScissorLeft, (uint)Math.Clamp(Math.Floor(minimum) - 2, 0, 1024));
                                op.Right = Math.Min(Math.Min(ScissorRight, ImageWidth), (uint)Math.Clamp(Math.Ceiling(maximum) + 3, 0, 1024));
                            }
                        }
                        if (opcode is 0x30 or 0x33 or 0x34)
                        {
                            sourceTile.Uls = op.Left;
                            sourceTile.Ult = op.Top;
                            sourceTile.Lrs = op.Right;
                            // LoadBlock writes DXT into the tile's TH field;
                            // it is not a second texture-row coordinate.
                            sourceTile.Lrt = opcode == 0x33 ? word1 & 0xfffu : op.Bottom;
                        }
                        break;
                    }
                    default:
                        // Unassigned opcodes do nothing.
                        break;
                }
                position += remaining;
                pendingWordCount = 0;
                // Complete this batch before consuming commands after SyncFull.
                if (fullSync)
                    break;
            }
            completedAddress = position;
            return 0;
        }

        public void Complete(uint completedAddress)
        {
            Current = completedAddress;
            AcceptPointers();
            RefreshSubmission();
        }
    }
}
