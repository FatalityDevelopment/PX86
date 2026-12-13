using System.Buffers.Binary;

namespace PX86.XBOXEmulator.GPU
{
    internal static class SurfaceShader
    {
        // Static shader modules are compiled by MSBuild and embedded in this DLL.
        internal static int Load(string name, out byte[] spirv, out string error)
        {
            spirv = Array.Empty<byte>();
            error = string.Empty;
            using Stream? stream = typeof(SurfaceShader).Assembly.GetManifestResourceStream("PX86.XBOXEmulator.GPU.Vulkan." + name);
            if (stream == null || stream.Length < 20 || stream.Length > int.MaxValue || (stream.Length & 3) != 0)
            { error = "Xbox NV2A missing or invalid embedded SPIR-V: " + name; return -2; }
            spirv = new byte[(int)stream.Length];
            stream.ReadExactly(spirv);
            if (BinaryPrimitives.ReadUInt32LittleEndian(spirv) != 0x07230203)
            { error = "Xbox NV2A invalid SPIR-V magic: " + name; return -2; }
            return 0;
        }
    }
}
