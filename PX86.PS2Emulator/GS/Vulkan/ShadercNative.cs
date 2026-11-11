using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.IO;
using System.Security.Cryptography;
using System.Linq;

namespace PX86.PS2Emulator.GS.Vulkan
{
    // shaderc_shader_kind values (shaderc.h).
    internal enum VkShaderKind
    {
        Vertex = 0,   // shaderc_glsl_vertex_shader
        Fragment = 1, // shaderc_glsl_fragment_shader
        Compute = 2,  // shaderc_glsl_compute_shader
    }

    internal static class ShadercNative
    {
        private const int ShadercTargetEnvVulkan = 0;
        private const uint ShadercEnvVersionVulkan13 = (1u << 22) | (3u << 12);
        private const int ShadercOptimizationPerformance = 2;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CompilerInitialize();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CompilerRelease(IntPtr compiler);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr OptionsInitialize();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OptionsRelease(IntPtr options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OptionsSetTargetEnv(IntPtr options, int target, uint version);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OptionsSetOptimization(IntPtr options, int level);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CompileIntoSpv(IntPtr compiler, byte[] sourceText, UIntPtr sourceTextSize, int shaderKind, byte[] inputFileName, byte[] entryPointName, IntPtr options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ResultGetStatus(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ResultGetError(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate UIntPtr ResultGetLength(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ResultGetBytes(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ResultRelease(IntPtr result);

        private static readonly object Sync = new();
        private static IntPtr library;
        private static string loadedPath;
        private static CompilerInitialize compilerInitialize;
        private static CompilerRelease compilerRelease;
        private static OptionsInitialize optionsInitialize;
        private static OptionsRelease optionsRelease;
        private static OptionsSetTargetEnv optionsSetTargetEnv;
        private static OptionsSetOptimization optionsSetOptimization;
        private static CompileIntoSpv compileIntoSpv;
        private static ResultGetStatus resultGetStatus;
        private static ResultGetError resultGetError;
        private static ResultGetLength resultGetLength;
        private static ResultGetBytes resultGetBytes;
        private static ResultRelease resultRelease;

        public static string LoadedPath => loadedPath;

        private static T LoadExport<T>(string name) where T : Delegate
        {
            IntPtr export = NativeLibrary.GetExport(library, name);
            return Marshal.GetDelegateForFunctionPointer<T>(export);
        }


        private static void AddSdkCandidates(List<string> candidates, string sdkRoot)
        {
            if (string.IsNullOrWhiteSpace(sdkRoot)) return;
            candidates.Add(Path.Combine(sdkRoot, "Bin", "shaderc_shared.dll"));
            candidates.Add(Path.Combine(sdkRoot, "Bin32", "shaderc_shared.dll"));
        }

        private static void AddInstalledSdkCandidates(List<string> candidates, string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
            try
            {
                foreach (string directory in Directory.GetDirectories(root).OrderByDescending(static value => value, StringComparer.OrdinalIgnoreCase))
                    AddSdkCandidates(candidates, directory);
            }
            catch
            {
                // A protected or partially installed SDK directory must not block the other search locations.
            }
        }

        private static void EnsureLoaded()
        {
            if (library != IntPtr.Zero) return;
            lock (Sync)
            {
                if (library != IntPtr.Zero) return;
                List<string> candidates = new();
                string baseDir = AppContext.BaseDirectory;
                candidates.Add(Path.Combine(baseDir, "shaderc_shared.dll"));
                candidates.Add(Path.Combine(baseDir, "runtimes", "win-x64", "native", "shaderc_shared.dll"));
                string sdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
                string sdkUser = Environment.GetEnvironmentVariable("VULKAN_SDK", EnvironmentVariableTarget.User);
                string sdkMachine = Environment.GetEnvironmentVariable("VULKAN_SDK", EnvironmentVariableTarget.Machine);

                AddSdkCandidates(candidates, sdk);
                AddSdkCandidates(candidates, sdkUser);
                AddSdkCandidates(candidates, sdkMachine);

                AddInstalledSdkCandidates(candidates, @"C:\VulkanSDK");
                AddInstalledSdkCandidates(candidates, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VulkanSDK"));
                AddInstalledSdkCandidates(candidates, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "VulkanSDK"));

                candidates.Add("shaderc_shared.dll");
                candidates.Add("shaderc_shared");

                List<string> failures = new();
                foreach (string candidate in candidates)
                {
                    try
                    {
                        if (Path.IsPathRooted(candidate) && !File.Exists(candidate))
                        {
                            failures.Add(candidate + " (not found)");
                            continue;
                        }
                        if (!NativeLibrary.TryLoad(candidate, out library) || library == IntPtr.Zero)
                        {
                            failures.Add(candidate + " (load failed)");
                            continue;
                        }
                        loadedPath = candidate;
                        break;
                    }
                    catch (Exception ex)
                    {
                        failures.Add(candidate + " (" + ex.Message + ")");
                    }
                }
                if (library == IntPtr.Zero)
                    throw new InvalidOperationException("shaderc_shared.dll could not be loaded. Process VULKAN_SDK='" + (sdk ?? "<unset>") + "', user='" + (sdkUser ?? "<unset>") + "', machine='" + (sdkMachine ?? "<unset>") + "'. Tried: " + string.Join("; ", failures));

                try
                {
                    compilerInitialize = LoadExport<CompilerInitialize>("shaderc_compiler_initialize");
                    compilerRelease = LoadExport<CompilerRelease>("shaderc_compiler_release");
                    optionsInitialize = LoadExport<OptionsInitialize>("shaderc_compile_options_initialize");
                    optionsRelease = LoadExport<OptionsRelease>("shaderc_compile_options_release");
                    optionsSetTargetEnv = LoadExport<OptionsSetTargetEnv>("shaderc_compile_options_set_target_env");
                    optionsSetOptimization = LoadExport<OptionsSetOptimization>("shaderc_compile_options_set_optimization_level");
                    compileIntoSpv = LoadExport<CompileIntoSpv>("shaderc_compile_into_spv");
                    resultGetStatus = LoadExport<ResultGetStatus>("shaderc_result_get_compilation_status");
                    resultGetError = LoadExport<ResultGetError>("shaderc_result_get_error_message");
                    resultGetLength = LoadExport<ResultGetLength>("shaderc_result_get_length");
                    resultGetBytes = LoadExport<ResultGetBytes>("shaderc_result_get_bytes");
                    resultRelease = LoadExport<ResultRelease>("shaderc_result_release");
                }
                catch
                {
                    NativeLibrary.Free(library);
                    library = IntPtr.Zero;
                    throw;
                }
            }
        }

        public static byte[] CompileCompute(string source, string name) => Compile(source, name, VkShaderKind.Compute);

        // Device capabilities the GS shaders compile against (VkHardwareRenderer.Initialize):
        // "#define GS_LARGE_POINTS 0|1". The scale itself is a runtime value.
        internal static string ScaleDefine = "#define GS_LARGE_POINTS 0";

        public static byte[] Compile(string source, string name, VkShaderKind kind)
        {
            // After the #version line (which must stay first).
            int eol = source.IndexOf('\n');
            if (source.StartsWith("#version", StringComparison.Ordinal) && eol > 0)
                source = source.Substring(0, eol + 1) + ScaleDefine + "\n" + source.Substring(eol + 1);
            byte[] sourceBytes = System.Text.Encoding.UTF8.GetBytes(source);
            string hash = Convert.ToHexString(SHA256.HashData(sourceBytes));
            string cacheDirectory = Path.Combine(AppContext.BaseDirectory, "vk_shader_cache");
            string cachePath = Path.Combine(cacheDirectory, name + "." + hash + ".spv");
            try
            {
                if (File.Exists(cachePath))
                {
                    byte[] cached = File.ReadAllBytes(cachePath);
                    if (cached.Length >= 4 && (cached.Length & 3) == 0) return cached;
                }
            }
            catch { }
            EnsureLoaded();
            IntPtr compiler = IntPtr.Zero, options = IntPtr.Zero, result = IntPtr.Zero;
            try
            {
                compiler = compilerInitialize();
                options = optionsInitialize();
                if (compiler == IntPtr.Zero || options == IntPtr.Zero)
                    throw new InvalidOperationException("shaderc initialization failed using '" + loadedPath + "'.");

                optionsSetTargetEnv(options, ShadercTargetEnvVulkan, ShadercEnvVersionVulkan13);
                optionsSetOptimization(options, ShadercOptimizationPerformance);
                byte[] text = System.Text.Encoding.UTF8.GetBytes(source);
                byte[] file = System.Text.Encoding.UTF8.GetBytes(name + "\0");
                byte[] entry = System.Text.Encoding.UTF8.GetBytes("main\0");
                result = compileIntoSpv(compiler, text, (UIntPtr)text.Length, (int)kind, file, entry, options);
                if (result == IntPtr.Zero)
                    throw new InvalidOperationException("shaderc returned no compilation result using '" + loadedPath + "'.");
                int status = resultGetStatus(result);
                if (status != 0)
                    throw new InvalidOperationException("Vulkan shader compilation failed (shaderc status " + status + "):\n" + Marshal.PtrToStringUTF8(resultGetError(result)));
                int length = checked((int)resultGetLength(result));
                if (length < 4 || (length & 3) != 0)
                    throw new InvalidOperationException("shaderc returned invalid SPIR-V length " + length + ".");
                byte[] spirv = new byte[length];
                Marshal.Copy(resultGetBytes(result), spirv, 0, length);
                try { Directory.CreateDirectory(cacheDirectory); File.WriteAllBytes(cachePath, spirv); } catch { }
                return spirv;
            }
            finally
            {
                if (result != IntPtr.Zero) resultRelease(result);
                if (options != IntPtr.Zero) optionsRelease(options);
                if (compiler != IntPtr.Zero) compilerRelease(compiler);
            }
        }
    }
}
