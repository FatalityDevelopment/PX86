using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private int LoadKelvinShader(string name, out VkShaderModule module)
        {
            module = VkShaderModule.Null;
            if (SurfaceShader.Load(name, out byte[] spirv, out string error) < 0)
            { ErrorContext = error; return -2; }
            fixed (byte* bytes = spirv)
            {
                var info = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)bytes };
                VkResult status = api.vkCreateShaderModule(in info, out module);
                if (status != VkResult.Success) { ErrorContext = $"Kelvin shader module: {status}."; return -2; }
            }
            return 0;
        }

        private int CreateKelvinDrawShaders()
        {
            if (kelvinVertexShader != VkShaderModule.Null && kelvinFragmentShaders[0] != VkShaderModule.Null) return 0;
            if (LoadKelvinShader("Kelvin.vert.spv", out kelvinVertexShader) < 0 ||
                LoadKelvinShader("Kelvin.frag.spv", out kelvinFragmentShaders[0]) < 0 ||
                LoadKelvinShader("KelvinSampled.frag.spv", out kelvinFragmentShaders[1]) < 0 ||
                LoadKelvinShader("KelvinSampledNoDepth.frag.spv", out kelvinFragmentShaders[2]) < 0 ||
                LoadKelvinShader("KelvinSampledUnchanged.frag.spv", out kelvinFragmentShaders[3]) < 0 ||
                LoadKelvinShader("KelvinPlain.frag.spv", out kelvinFragmentShaders[4]) < 0 ||
                LoadKelvinShader("KelvinPlainUnchanged.frag.spv", out kelvinFragmentShaders[5]) < 0 ||
                LoadKelvinShader("KelvinPlainDepth.frag.spv", out kelvinFragmentShaders[6]) < 0 ||
                LoadKelvinShader("KelvinDirect.frag.spv", out kelvinFragmentShaders[7]) < 0 ||
                LoadKelvinShader("KelvinDirectUnchanged.frag.spv", out kelvinFragmentShaders[8]) < 0 ||
                LoadKelvinShader("KelvinDirectDepth.frag.spv", out kelvinFragmentShaders[9]) < 0 ||
                LoadKelvinShader("KelvinShort.frag.spv", out kelvinFragmentShaders[10]) < 0 ||
                LoadKelvinShader("KelvinShortUnchanged.frag.spv", out kelvinFragmentShaders[11]) < 0 ||
                LoadKelvinShader("KelvinShortDepth.frag.spv", out kelvinFragmentShaders[12]) < 0) return -2;
            var info = new VkQueryPoolCreateInfo { queryType = VkQueryType.Occlusion, queryCount = (uint)kelvinQueryResults.Length };
            foreach (SurfaceSlot slot in surfaceSlots)
            {
                VkResult status = api.vkCreateQueryPool(in info, out slot.Queries);
                if (status != VkResult.Success) { ErrorContext = $"Kelvin occlusion query pool: {status}."; return -2; }
            }
            return 0;
        }
    }
}
