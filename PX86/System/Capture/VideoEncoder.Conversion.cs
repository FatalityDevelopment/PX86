using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace PX86;

internal sealed unsafe partial class VideoEncoder
{
    private VkPipeline pipeline;
    private VkPipelineLayout layout;
    private VkDescriptorSetLayout descriptorLayout;
    private VkDescriptorPool descriptorPool;
    private VkDescriptorSet descriptor;
    private static readonly Dictionary<CaptureCursor.Shape, uint[]> CursorImages = new[] { CaptureCursor.Shape.Reticle, CaptureCursor.Shape.Stylus }
        .ToDictionary(kind => kind, CaptureCursor.Pixels);
    private CaptureCursor.Shape cursorLoaded;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public uint Srgb;
        public float CursorStep;        // cursor pixels for one video pixel, 0: no cursor
        public float CursorX, CursorY;  // its top left corner in the video
    }

    // One invocation owns four pixels in each of two rows. All stores
    // are whole words, including the two interleaved NV12 chroma samples.
    private const string Conversion = """
        #version 450
        layout(local_size_x=8,local_size_y=8) in;
        layout(binding=0,rgba8) readonly uniform image2D source;
        layout(binding=1,std430) writeonly buffer Output { uint words[]; };
        layout(binding=2,std430) readonly buffer Cursor { uint cursor[]; };
        layout(push_constant) uniform Params { uint srgb; float cursorStep; vec2 cursorAt; };
        vec4 cursorPixel(ivec2 p) {
            if(any(lessThan(p,ivec2(0)))||any(greaterThanEqual(p,ivec2(32)))) return vec4(0);
            return unpackUnorm4x8(cursor[p.y*32+p.x]);
        }
        vec3 sampleRgb(ivec2 p) {
            vec3 v=imageLoad(source,p).rgb;
            if (srgb!=0) v=mix(1.055*pow(v,vec3(1./2.4))-.055,12.92*v,lessThanEqual(v,vec3(.0031308)));
            if (cursorStep!=0) {
                vec2 at=(vec2(p)+.5-cursorAt)*cursorStep-.5;
                if (all(greaterThan(at,vec2(-1)))&&all(lessThan(at,vec2(32)))) {
                    ivec2 q=ivec2(floor(at)); vec2 f=at-vec2(q);
                    vec4 c=mix(mix(cursorPixel(q),cursorPixel(q+ivec2(1,0)),f.x),mix(cursorPixel(q+ivec2(0,1)),cursorPixel(q+ivec2(1,1)),f.x),f.y);
                    v=v*(1.-c.a)+c.rgb;
                }
            }
            return v;
        }
        uint luma(vec3 v) { return uint(round(16.+219.*dot(v,vec3(.2126,.7152,.0722)))); }
        uint chroma(vec3 v) {
            uint u=uint(round(128.+224.*dot(v,vec3(-.114572,-.385428,.5))));
            uint w=uint(round(128.+224.*dot(v,vec3(.5,-.454153,-.045847))));
            return u|(w<<8);
        }
        void main() {
            ivec2 size=imageSize(source);
            ivec2 p=ivec2(gl_GlobalInvocationID.xy)*ivec2(4,2);
            if(any(greaterThanEqual(p,size))) return;
            uint a=0,b=0,c=0;
            vec3 sum=vec3(0);
            for(int i=0;i<4;i++) {
                vec3 top=sampleRgb(p+ivec2(i,0)), bottom=sampleRgb(p+ivec2(i,1));
                a|=luma(top)<<(8*i);
                b|=luma(bottom)<<(8*i);
                sum+=top+bottom;
                if((i&1)!=0){ c|=chroma(sum*.25)<<(8*(i-1)); sum=vec3(0); }
            }
            int stride=size.x/4, pos=p.y*stride+p.x/4;
            words[pos]=a;
            words[pos+stride]=b;
            words[(size.y+p.y/2)*stride+p.x/4]=c;
        }
        """;

    private void CreateConversion()
    {
        if (ShaderCompiler.Compile(Conversion, "capture_nv12", ShaderKind.Compute, true, out byte[] code, out string error) < 0)
            throw new InvalidOperationException(error);
        var bindings = stackalloc VkDescriptorSetLayoutBinding[3];
        var sizes = stackalloc VkDescriptorPoolSize[3];
        for (uint i = 0; i < 3; i++)
        {
            var type = i == 0 ? VkDescriptorType.StorageImage : VkDescriptorType.StorageBuffer;
            bindings[i] = new() { binding = i, descriptorType = type, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute };
            sizes[i] = new() { type = type, descriptorCount = 1 };
        }
        var dl = new VkDescriptorSetLayoutCreateInfo { bindingCount = 3, pBindings = bindings };
        Check(api.vkCreateDescriptorSetLayout(&dl, out descriptorLayout));
        var setLayout = descriptorLayout;
        var push = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Compute, size = (uint)sizeof(Params) };
        var pl = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &push };
        Check(api.vkCreatePipelineLayout(&pl, out layout));
        var dp = new VkDescriptorPoolCreateInfo { maxSets = 1, poolSizeCount = 3, pPoolSizes = sizes };
        Check(api.vkCreateDescriptorPool(&dp, out descriptorPool));
        var da = new VkDescriptorSetAllocateInfo { descriptorPool = descriptorPool, descriptorSetCount = 1, pSetLayouts = &setLayout };
        Check(api.vkAllocateDescriptorSets(in da, out descriptor));
        var image = new VkDescriptorImageInfo { imageView = rgbaView, imageLayout = VkImageLayout.General };
        var buffer = new VkDescriptorBufferInfo { buffer = packed, range = ulong.MaxValue };
        var cursor = new VkDescriptorBufferInfo { buffer = cursorPixels, range = ulong.MaxValue };
        var writes = stackalloc VkWriteDescriptorSet[3];
        writes[0] = new() { dstSet = descriptor, descriptorCount = 1, descriptorType = VkDescriptorType.StorageImage, pImageInfo = &image };
        writes[1] = new() { dstSet = descriptor, dstBinding = 1, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffer };
        writes[2] = new() { dstSet = descriptor, dstBinding = 2, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &cursor };
        api.vkUpdateDescriptorSets(3, writes, 0, null);
        fixed (byte* data = code)
        fixed (byte* entry = "main\0"u8)
        {
            var info = new VkShaderModuleCreateInfo { pCode = (uint*)data, codeSize = (nuint)code.Length };
            Check(api.vkCreateShaderModule(in info, out VkShaderModule module));
            try
            {
                var build = new VkComputePipelineCreateInfo
                {
                    layout = layout, stage = new() { stage = VkShaderStageFlags.Compute, module = module, pName = entry }
                };
                Check(api.vkCreateComputePipeline(VkPipelineCache.Null, build, out pipeline));
            }
            finally { api.vkDestroyShaderModule(module); }
        }
    }

    private static VkPipelineStageFlags2 Stage(VkImageLayout layout) => layout switch
    {
        VkImageLayout.ColorAttachmentOptimal => VkPipelineStageFlags2.ColorAttachmentOutput,
        VkImageLayout.General => VkPipelineStageFlags2.ComputeShader,
        VkImageLayout.TransferSrcOptimal or VkImageLayout.TransferDstOptimal => VkPipelineStageFlags2.AllTransfer,
        VkImageLayout.VideoEncodeDpbKHR => VkPipelineStageFlags2.VideoEncodeKHR,
        _ => VkPipelineStageFlags2.None
    };
    private static VkAccessFlags2 Access(VkImageLayout layout) => layout switch
    {
        VkImageLayout.ColorAttachmentOptimal => VkAccessFlags2.ColorAttachmentWrite,
        VkImageLayout.General => VkAccessFlags2.ShaderStorageRead,
        VkImageLayout.TransferDstOptimal => VkAccessFlags2.TransferWrite,
        VkImageLayout.TransferSrcOptimal => VkAccessFlags2.TransferRead,
        VkImageLayout.VideoEncodeDpbKHR => VkAccessFlags2.VideoEncodeWriteKHR | VkAccessFlags2.VideoEncodeReadKHR,
        _ => VkAccessFlags2.None
    };

    private void Barrier(VkCommandBuffer cmd, VkImage image, VkImageLayout old, VkImageLayout next, uint layers = 1)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            image = image, oldLayout = old, newLayout = next,
            srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
            srcAccessMask = Access(old), srcStageMask = Stage(old), dstAccessMask = Access(next), dstStageMask = Stage(next),
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, layers)
        };
        var dep = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(cmd, &dep);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blit
    {
        public VkImageSubresourceLayers Source;
        public VkOffset3D Start, End;
        public VkImageSubresourceLayers Destination;
        public VkOffset3D Left, Right;
    }

    // One frame is in flight at a time (Record), so no earlier dispatch still reads the buffer.
    private void LoadCursor(VkCommandBuffer cmd, CaptureCursor.Shape kind)
    {
        fixed (uint* pixels = CursorImages[kind])
            api.vkCmdUpdateBuffer(cmd, cursorPixels, 0, CaptureCursor.Size * CaptureCursor.Size * 4, pixels);
        var written = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllTransfer, srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.ComputeShader, dstAccessMask = VkAccessFlags2.ShaderStorageRead
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &written };
        api.vkCmdPipelineBarrier2(cmd, &dependency);
        cursorLoaded = kind;
    }

    private void Convert(VkCommandBuffer cmd, VkImage source, VkExtent2D extent, VkFormat format, bool attachment, VkImageLayout finalLayout, in CaptureCursor cursor)
    {
        Barrier(cmd, source, attachment ? VkImageLayout.ColorAttachmentOptimal : VkImageLayout.TransferDstOptimal,
            VkImageLayout.TransferSrcOptimal);
        Barrier(cmd, rgba, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
        int w = (int)extent.width, h = (int)extent.height;
        double scale = Math.Min((double)Width / w, (double)height / h);
        int x = ((int)Width - (int)Math.Round(w * scale)) / 2;
        int y = ((int)height - (int)Math.Round(h * scale)) / 2;
        if (x != 0 || y != 0 || height != coded.height)
        {
            var black = new VkClearColorValue(0, 0, 0, 1);
            var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            api.vkCmdClearColorImage(cmd, rgba, VkImageLayout.TransferDstOptimal, &black, 1, &range);
            Barrier(cmd, rgba, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferDstOptimal);
        }
        var layers = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1);
        var region = new Blit { Source = layers, Destination = layers, End = new(w, h, 1),
            Left = new(x, y, 0), Right = new((int)Width - x, (int)height - y, 1) };
        api.vkCmdBlitImage(cmd, source, VkImageLayout.TransferSrcOptimal, rgba, VkImageLayout.TransferDstOptimal, 1,
            (VkImageBlit*)&region, VkFilter.Linear);
        Barrier(cmd, source, VkImageLayout.TransferSrcOptimal, finalLayout);
        Barrier(cmd, rgba, VkImageLayout.TransferDstOptimal, VkImageLayout.General);
        api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, pipeline);
        var set = descriptor;
        api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, layout, 0, 1, &set, 0, null);
        var values = new Params { Srgb = format is VkFormat.R8G8B8A8Srgb or VkFormat.B8G8R8A8Srgb ? 1u : 0 };
        if (cursor.Kind != CaptureCursor.Shape.None)
        {
            if (cursor.Kind != cursorLoaded) LoadCursor(cmd, cursor.Kind);
            // Window pixels, to the presented image's, to the video's.
            double size = scale * w / cursor.WindowWidth;
            values.CursorStep = (float)(1 / size);
            values.CursorX = (float)(x + cursor.Left * size);
            values.CursorY = (float)(y + cursor.Top * size);
        }
        api.vkCmdPushConstants(cmd, layout, VkShaderStageFlags.Compute, 0, (uint)sizeof(Params), &values);
        api.vkCmdDispatch(cmd, (coded.width + 31) / 32, (coded.height + 15) / 16, 1);
        var copyBarrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader, srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
            dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferRead
        };
        var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &copyBarrier };
        api.vkCmdPipelineBarrier2(cmd, &dep);
        Barrier(cmd, input, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
        var planes = stackalloc VkBufferImageCopy[2];
        planes[0] = new() { imageSubresource = new(VkImageAspectFlags.Plane0, 0, 0, 1), imageExtent = new(coded.width, coded.height, 1) };
        planes[1] = new() { bufferOffset = coded.width * coded.height, imageSubresource = new(VkImageAspectFlags.Plane1, 0, 0, 1),
            imageExtent = new(coded.width / 2, coded.height / 2, 1) };
        api.vkCmdCopyBufferToImage(cmd, packed, input, VkImageLayout.TransferDstOptimal, 2, planes);
        Barrier(cmd, input, VkImageLayout.TransferDstOptimal, VkImageLayout.VideoEncodeSrcKHR);
    }
}
