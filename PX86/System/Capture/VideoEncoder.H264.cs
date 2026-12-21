using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace PX86;

internal sealed unsafe partial class VideoEncoder
{
    // The StdVideo C ABI packs flags into one 32-bit word. The bindings in
    // this tree expand each bit into a separate field, so use the wire layout.
    [StructLayout(LayoutKind.Sequential)]
    private struct Sps
    {
        public uint Flags;
        public StdVideoH264ProfileIdc Profile;
        public StdVideoH264LevelIdc Level;
        public StdVideoH264ChromaFormatIdc Chroma;
        public byte Id, LumaDepth, ChromaDepth, LogFrame;
        public StdVideoH264PocType Poc;
        public int Offset, Top;
        public byte LogPoc, Cycle, References, Reserved;
        public uint Width, Height, Left, Right, CropTop, Bottom, Reserved2;
        public nint Offsets, Scaling, Vui;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Pps
    {
        public uint Flags, Ids, Weighted, Qp;
        public nint Scaling;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Lists
    {
        public uint Flags;
        public byte L0, L1;
        public fixed byte Indices[64];
        public fixed byte Operations[10];
        public nint Mod0, Mod1, Mark;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Picture
    {
        public uint Flags;
        public ushort Ids, Idr;
        public StdVideoH264PictureType Type;
        public uint Frame;
        public int Order;
        public uint Temporal;
        public Lists* References;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Reference
    {
        public uint Flags;
        public StdVideoH264PictureType Type;
        public uint Frame;
        public int Order;
        public uint LongTerm, Temporal;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Slice
    {
        public uint Flags, First;
        public StdVideoH264SliceType Type;
        public uint Offsets, Cabac, Deblock;
        public nint Weights;
    }

    private VkVideoSessionKHR session;
    private VkVideoSessionParametersKHR parameters;
    private VkQueryPool feedback;
    internal byte[] Headers { get; private set; } = [];
    private int frameNumber, idrId;
    private bool initialized;
    private Reference previous;
    private int previousIndex;
    private VkVideoEncodeRateControlModeFlagsKHR mode;

    private void CreateSession(VkVideoProfileInfoKHR* profile)
    {
        var std = support.Caps.stdHeaderVersion;
        var info = new VkVideoSessionCreateInfoKHR
        {
            queueFamilyIndex = support.EncodeFamily, pVideoProfile = profile,
            pictureFormat = VideoSupport.Nv12, referencePictureFormat = VideoSupport.Nv12,
            maxCodedExtent = coded, maxDpbSlots = 2, maxActiveReferencePictures = 1,
            pStdHeaderVersion = &std
        };
        VkVideoSessionKHR created;
        Check(api.vkCreateVideoSessionKHR(&info, &created));
        session = created;
        uint count = 0;
        Check(api.vkGetVideoSessionMemoryRequirementsKHR(session, &count, null));
        var requirements = stackalloc VkVideoSessionMemoryRequirementsKHR[(int)count];
        var bind = stackalloc VkBindVideoSessionMemoryInfoKHR[(int)count];
        for (int i = 0; i < count; i++) requirements[i] = new();
        Check(api.vkGetVideoSessionMemoryRequirementsKHR(session, &count, requirements));
        for (int i = 0; i < count; i++)
        {
            var r = requirements[i];
            bind[i] = new VkBindVideoSessionMemoryInfoKHR
            {
                memoryBindIndex = r.memoryBindIndex, memorySize = r.memoryRequirements.size,
                memory = Allocate(r.memoryRequirements, VkMemoryPropertyFlags.None)
            };
        }
        if (count > 0) Check(api.vkBindVideoSessionMemoryKHR(session, count, bind));

        var sps = new Sps
        {
            // progressive, direct 8x8 inference and optional 4:2:0 crop
            Flags = (1u << 8) | (1u << 6) | (height != coded.height ? 1u << 13 : 0),
            Profile = support.Profile, Chroma = StdVideoH264ChromaFormatIdc.Idc420,
            Level = height > 720 ? (fps > 30 ? StdVideoH264LevelIdc.Idc42 : StdVideoH264LevelIdc.Idc40)
                                 : (fps > 30 ? StdVideoH264LevelIdc.Idc32 : StdVideoH264LevelIdc.Idc31),
            LogFrame = 4, LogPoc = 5, Poc = StdVideoH264PocType.Type0, References = 1,
            Width = coded.width / 16 - 1, Height = coded.height / 16 - 1, Bottom = (coded.height - height) / 2
        };
        if (sps.Level > support.H264.maxLevelIdc) throw new NotSupportedException("H.264 level unavailable.");
        var pps = new Pps { Flags = 1u << 3 };
        if (support.Profile != StdVideoH264ProfileIdc.Baseline &&
            (support.H264.stdSyntaxFlags & VkVideoEncodeH264StdFlagsKHR.EntropyCodingModeFlagSet) != 0) pps.Flags |= 1u << 6;
        var add = new VkVideoEncodeH264SessionParametersAddInfoKHR
        {
            stdSPSCount = 1, pStdSPSs = (StdVideoH264SequenceParameterSet*)&sps,
            stdPPSCount = 1, pStdPPSs = (StdVideoH264PictureParameterSet*)&pps
        };
        var h264 = new VkVideoEncodeH264SessionParametersCreateInfoKHR
            { maxStdSPSCount = 1, maxStdPPSCount = 1, pParametersAddInfo = &add };
        var create = new VkVideoSessionParametersCreateInfoKHR { videoSession = session, pNext = &h264 };
        VkVideoSessionParametersKHR result;
        Check(api.vkCreateVideoSessionParametersKHR(&create, &result));
        parameters = result;
        var get = new VkVideoEncodeH264SessionParametersGetInfoKHR { writeStdSPS = true, writeStdPPS = true };
        var request = new VkVideoEncodeSessionParametersGetInfoKHR { pNext = &get, videoSessionParameters = parameters };
        nuint size = 0;
        Check(api.vkGetEncodedVideoSessionParametersKHR(&request, null, &size, null));
        Headers = new byte[size];
        fixed (byte* data = Headers)
            Check(api.vkGetEncodedVideoSessionParametersKHR(&request, null, &size, data));
        if (size == 0) throw new InvalidDataException("Missing H.264 headers.");

        var query = new VkQueryPoolVideoEncodeFeedbackCreateInfoKHR { pNext = profile, encodeFeedbackFlags = VideoSupport.Feedback };
        var pool = new VkQueryPoolCreateInfo { pNext = &query, queryType = VkQueryType.VideoEncodeFeedbackKHR, queryCount = 1 };
        Check(api.vkCreateQueryPool(&pool, out feedback));
        var modes = support.Encode.rateControlModes;
        mode = (modes & VkVideoEncodeRateControlModeFlagsKHR.Cbr) != 0 ? VkVideoEncodeRateControlModeFlagsKHR.Cbr :
            (modes & VkVideoEncodeRateControlModeFlagsKHR.Vbr) != 0 ? VkVideoEncodeRateControlModeFlagsKHR.Vbr :
            VkVideoEncodeRateControlModeFlagsKHR.Default;
    }

    private void Encode(VkCommandBuffer command, bool idr)
    {
        if (idr) frameNumber = 0;
        api.vkCmdResetQueryPool(command, feedback, 0, 1);
        if (!initialized)
            Barrier(command, dpb, VkImageLayout.Undefined, VkImageLayout.VideoEncodeDpbKHR, 2);
        else
            Barrier(command, dpb, VkImageLayout.VideoEncodeDpbKHR, VkImageLayout.VideoEncodeDpbKHR, 2);

        int index = 1 - previousIndex;
        var current = new Reference
        {
            Type = idr ? StdVideoH264PictureType.Idr : StdVideoH264PictureType.P,
            Frame = (uint)frameNumber, Order = frameNumber * 2
        };
        var prior = previous;
        var refInfo = new VkVideoEncodeH264DpbSlotInfoKHR { pStdReferenceInfo = (StdVideoEncodeH264ReferenceInfo*)&prior };
        var newInfo = new VkVideoEncodeH264DpbSlotInfoKHR { pStdReferenceInfo = (StdVideoEncodeH264ReferenceInfo*)&current };
        var target = new VkVideoPictureResourceInfoKHR { codedExtent = coded, imageViewBinding = dpbView, baseArrayLayer = (uint)index };
        var reference = target;
        reference.baseArrayLayer = (uint)previousIndex;
        var slots = stackalloc VkVideoReferenceSlotInfoKHR[2];
        slots[0] = new() { slotIndex = -1, pPictureResource = &target };
        slots[1] = new() { pNext = &refInfo, slotIndex = previousIndex, pPictureResource = &reference };

        uint gop = fps * 2;
        var layerH = new VkVideoEncodeH264RateControlLayerInfoKHR();
        var layer = new VkVideoEncodeRateControlLayerInfoKHR
        {
            pNext = &layerH, frameRateNumerator = fps, frameRateDenominator = 1,
            averageBitrate = bitrate, maxBitrate = bitrate
        };
        var remaining = new VkVideoEncodeH264GopRemainingFrameInfoKHR
        {
            useGopRemainingFrames = true, gopRemainingI = idr ? 1u : 0,
            gopRemainingP = gop - (uint)Math.Max(frameNumber, 1)
        };
        var control = new VkVideoEncodeH264RateControlInfoKHR
            { gopFrameCount = gop, idrPeriod = gop, temporalLayerCount = 1, flags = VkVideoEncodeH264RateControlFlagsKHR.RegularGop };
        var rate = new VkVideoEncodeRateControlInfoKHR
        {
            pNext = &control, rateControlMode = mode, layerCount = 1, pLayers = &layer,
            virtualBufferSizeInMs = 1000, initialVirtualBufferSizeInMs = 500
        };
        bool useRate = mode != VkVideoEncodeRateControlModeFlagsKHR.Default;
        var begin = new VkVideoBeginCodingInfoKHR
        {
            videoSession = session, videoSessionParameters = parameters,
            referenceSlotCount = idr ? 1u : 2, pReferenceSlots = slots,
            pNext = initialized && useRate ? &rate : null
        };
        if (support.H264.requiresGopRemainingFrames || support.H264.prefersGopRemainingFrames)
        {
            remaining.pNext = begin.pNext;
            begin.pNext = &remaining;
        }
        api.vkCmdBeginVideoCodingKHR(command, &begin);
        if (!initialized)
        {
            var reset = new VkVideoCodingControlInfoKHR
            {
                flags = VkVideoCodingControlFlagsKHR.Reset | (useRate ? VkVideoCodingControlFlagsKHR.EncodeRateControl : 0),
                pNext = useRate ? &rate : null
            };
            api.vkCmdControlVideoCodingKHR(command, &reset);
        }

        Lists lists = default;
        new Span<byte>(lists.Indices, 64).Fill(0xff);
        lists.Indices[0] = (byte)previousIndex;
        var picture = new Picture
        {
            Flags = idr ? 3u : 2u, Type = current.Type, Frame = current.Frame, Order = current.Order,
            Idr = (ushort)(idr ? idrId++ & 1 : 0), References = idr ? null : &lists
        };
        var slice = new Slice { Flags = 1, Type = idr ? StdVideoH264SliceType.I : StdVideoH264SliceType.P };
        var nalu = new VkVideoEncodeH264NaluSliceInfoKHR { pStdSliceHeader = (StdVideoEncodeH264SliceHeader*)&slice };
        var codec = new VkVideoEncodeH264PictureInfoKHR
            { naluSliceEntryCount = 1, pNaluSliceEntries = &nalu, pStdPictureInfo = (StdVideoEncodeH264PictureInfo*)&picture };
        var setup = new VkVideoReferenceSlotInfoKHR { pNext = &newInfo, slotIndex = index, pPictureResource = &target };
        var encode = new VkVideoEncodeInfoKHR
        {
            pNext = &codec, dstBuffer = bitstream, dstBufferRange = capacity,
            srcPictureResource = new() { codedExtent = coded, imageViewBinding = inputView },
            pSetupReferenceSlot = &setup, referenceSlotCount = idr ? 0u : 1, pReferenceSlots = idr ? null : slots + 1
        };
        api.vkCmdBeginQuery(command, feedback, 0, 0);
        api.vkCmdEncodeVideoKHR(command, &encode);
        api.vkCmdEndQuery(command, feedback, 0);
        var end = new VkVideoEndCodingInfoKHR();
        api.vkCmdEndVideoCodingKHR(command, &end);
        initialized = true;
        previous = current;
        previousIndex = index;
        frameNumber++;
    }
}
