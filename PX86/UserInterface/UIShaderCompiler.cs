using System;

namespace PX86
{
    // Shader stages, as ShaderKind numbers them.
    internal enum UIShaderKind
    {
        Vertex = (int)ShaderKind.Vertex,
        Fragment = (int)ShaderKind.Fragment,
        Compute = (int)ShaderKind.Compute
    }

    internal static class UIShaderCompiler
    {
        public static byte[] CompileCompute(string source, string name) => Compile(source, name, UIShaderKind.Compute);

        public static byte[] Compile(string source, string name, UIShaderKind kind)
        {
            if (ShaderCompiler.Compile(source, name, (ShaderKind)kind, true, out byte[] spirv, out string error) < 0)
                throw new InvalidOperationException(error);
            return spirv;
        }
    }
}
