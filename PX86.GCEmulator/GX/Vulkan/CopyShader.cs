using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.GCEmulator.GX
{
    // Shader compilation happens once during Vulkan initialization, never during GX execution.
    internal static class CopyShader
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CompilerInitialize();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CompilerRelease(nint compiler);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint OptionsInitialize();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OptionsRelease(nint options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OptionsSetTarget(nint options, int target, uint version);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CompileIntoSpv(nint compiler, byte[] source, nuint size, int kind, byte[] name, byte[] entry, nint options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ResultStatus(nint result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ResultError(nint result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nuint ResultLength(nint result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ResultBytes(nint result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ResultRelease(nint result);

        private static T Export<T>(nint library, string symbol) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, symbol));

        internal static int Compile(string source, out byte[] spirv, out string error)
        {
            spirv = Array.Empty<byte>();
            error = string.Empty;
            nint library = 0;
            nint compiler = 0, options = 0, result = 0;
            try
            {
                string basePath = AppContext.BaseDirectory;
                string? sdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
                string[] paths =
                [
                    Path.Combine(basePath, "shaderc_shared.dll"),
                    Path.Combine(basePath, "runtimes", "win-x64", "native", "shaderc_shared.dll"),
                    string.IsNullOrEmpty(sdk) ? string.Empty : Path.Combine(sdk, "Bin", "shaderc_shared.dll"),
                    "shaderc_shared.dll",
                    "shaderc_shared"
                ];
                foreach (string path in paths)
                {
                    if (path.Length != 0 && NativeLibrary.TryLoad(path, out library)) break;
                }
                if (library == 0)
                {
                    error = "GameCube GX requires shaderc_shared.dll for its Vulkan EFB conversion pipeline.";
                    return -2;
                }

                var initialize = Export<CompilerInitialize>(library, "shaderc_compiler_initialize");
                var releaseCompiler = Export<CompilerRelease>(library, "shaderc_compiler_release");
                var initializeOptions = Export<OptionsInitialize>(library, "shaderc_compile_options_initialize");
                var releaseOptions = Export<OptionsRelease>(library, "shaderc_compile_options_release");
                var setTarget = Export<OptionsSetTarget>(library, "shaderc_compile_options_set_target_env");
                var compile = Export<CompileIntoSpv>(library, "shaderc_compile_into_spv");
                var getStatus = Export<ResultStatus>(library, "shaderc_result_get_compilation_status");
                var getError = Export<ResultError>(library, "shaderc_result_get_error_message");
                var getLength = Export<ResultLength>(library, "shaderc_result_get_length");
                var getBytes = Export<ResultBytes>(library, "shaderc_result_get_bytes");
                var releaseResult = Export<ResultRelease>(library, "shaderc_result_release");
                compiler = initialize();
                options = initializeOptions();
                if (compiler == 0 || options == 0)
                {
                    error = "GameCube shaderc initialization failed.";
                    return -2;
                }
                setTarget(options, 0, (1u << 22) | (3u << 12));
                byte[] bytes = Encoding.UTF8.GetBytes(source);
                result = compile(compiler, bytes, (nuint)bytes.Length, 2,
                    "GameCubeCopy.comp\0"u8.ToArray(), "main\0"u8.ToArray(), options);
                if (result == 0 || getStatus(result) != 0)
                {
                    error = result == 0 ? "GameCube copy shader compilation returned no result." :
                        Marshal.PtrToStringUTF8(getError(result)) ?? "GameCube copy shader compilation failed.";
                    return -2;
                }
                int size = checked((int)getLength(result));
                if (size < 20 || (size & 3) != 0)
                {
                    error = "GameCube copy shader returned invalid SPIR-V.";
                    return -2;
                }
                spirv = new byte[size];
                Marshal.Copy(getBytes(result), spirv, 0, size);
                releaseResult(result);
                result = 0;
                releaseOptions(options);
                options = 0;
                releaseCompiler(compiler);
                compiler = 0;
                return 0;
            }
            catch (Exception ex)
            {
                error = "GameCube copy shader compilation: " + ex.Message;
                return -2;
            }
            finally
            {
                if (library != 0)
                {
                    if (result != 0) Export<ResultRelease>(library, "shaderc_result_release")(result);
                    if (options != 0) Export<OptionsRelease>(library, "shaderc_compile_options_release")(options);
                    if (compiler != 0) Export<CompilerRelease>(library, "shaderc_compiler_release")(compiler);
                    NativeLibrary.Free(library);
                }
            }
        }
    }
}
