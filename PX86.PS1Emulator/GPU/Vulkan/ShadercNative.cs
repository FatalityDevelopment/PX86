using System;

namespace PX86.PS1Emulator.GPU.Vulkan
{
    // Shader stages, as ShaderKind numbers them.
    internal enum VkShaderKind
    {
        Vertex = (int)ShaderKind.Vertex,
        Fragment = (int)ShaderKind.Fragment,
        Compute = (int)ShaderKind.Compute
    }

    internal static class ShadercNative
    {
        public static byte[] CompileCompute(string source, string name) => Compile(source, name, VkShaderKind.Compute);

        public static byte[] Compile(string source, string name, VkShaderKind kind)
        {
            if (ShaderCompiler.Compile(source, name, (ShaderKind)kind, true, out byte[] spirv, out string error) < 0)
                throw new InvalidOperationException(error);
            return spirv;
        }
    }
}
