using System;

namespace PX86.PS2Emulator.GS.Vulkan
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
        // Device capabilities the GS shaders compile against (VkHardwareRenderer.Initialize):
        // "#define GS_LARGE_POINTS 0|1". The scale itself is a runtime value.
        internal static string ScaleDefine = "#define GS_LARGE_POINTS 0";

        public static byte[] CompileCompute(string source, string name) => Compile(source, name, VkShaderKind.Compute);

        public static byte[] Compile(string source, string name, VkShaderKind kind)
        {
            // After the #version line (which must stay first).
            int eol = source.IndexOf('\n');
            if (source.StartsWith("#version", StringComparison.Ordinal) && eol > 0)
                source = source.Substring(0, eol + 1) + ScaleDefine + "\n" + source.Substring(eol + 1);
            // Not optimized here: the driver optimizes anyway, and takes 40% less time over a
            // draw pipeline without shaderc's inlined and unrolled form. Same picture and speed.
            if (ShaderCompiler.Compile(source, name, (ShaderKind)kind, false, out byte[] spirv, out string error) < 0)
                throw new InvalidOperationException(error);
            return spirv;
        }
    }
}
