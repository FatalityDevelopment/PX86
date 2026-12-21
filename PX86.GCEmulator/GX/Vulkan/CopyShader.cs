namespace PX86.GCEmulator.GX
{
    // Shader compilation happens once during Vulkan initialization, never during GX execution.
    internal static class CopyShader
    {
        // GX compute shaders, compiled during Vulkan initialization.
        internal static int Compile(string source, string name, out byte[] spirv, out string error) =>
            ShaderCompiler.Compile(source, "gc_" + name, ShaderKind.Compute, false, out spirv, out error);
    }
}
