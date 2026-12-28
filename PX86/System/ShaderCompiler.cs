using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PX86
{
    // shaderc_shader_kind values (shaderc.h).
    public enum ShaderKind
    {
        Vertex = 0,
        Fragment = 1,
        Compute = 2
    }

    // GLSL to SPIR-V for every renderer. A source is compiled once: the result is kept in
    // vk_shader_cache under the hash of the text and options that made it. Callable from
    // several threads at once.
    public static class ShaderCompiler
    {
        private const int TargetVulkan = 0;
        private const uint Vulkan13 = (1u << 22) | (3u << 12);
        private const int OptimizePerformance = 2;
        private const uint SpirvMagic = 0x07230203;

        // Raise with every new shaderc_shared.dll: cached shaders with another stamp are built again.
        private const uint CompilerStamp = 1;
        private const uint CacheMagic = 0x43535850; // "PXSC", then the stamp, then the SPIR-V
        private const int CacheHeader = 8;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CompilerInitialize();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CompilerRelease(IntPtr compiler);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr OptionsInitialize();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OptionsRelease(IntPtr options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OptionsSetTarget(IntPtr options, int target, uint version);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OptionsSetOptimization(IntPtr options, int level);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CompileIntoSpv(IntPtr compiler, byte[] source, UIntPtr length, int kind, byte[] file, byte[] entry, IntPtr options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ResultStatus(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ResultPointer(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate UIntPtr ResultLength(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ResultRelease(IntPtr result);

        // The loaded library; it stays for the life of the process.
        private sealed class Library
        {
            public readonly CompilerInitialize CreateCompiler;
            public readonly CompilerRelease FreeCompiler;
            public readonly OptionsInitialize CreateOptions;
            public readonly OptionsRelease FreeOptions;
            public readonly OptionsSetTarget SetTarget;
            public readonly OptionsSetOptimization SetOptimization;
            public readonly CompileIntoSpv Compile;
            public readonly ResultStatus Status;
            public readonly ResultPointer Error, Bytes;
            public readonly ResultLength Length;
            public readonly ResultRelease FreeResult;

            public Library(IntPtr module)
            {
                T Export<T>(string name) where T : Delegate =>
                    Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
                CreateCompiler = Export<CompilerInitialize>("shaderc_compiler_initialize");
                FreeCompiler = Export<CompilerRelease>("shaderc_compiler_release");
                CreateOptions = Export<OptionsInitialize>("shaderc_compile_options_initialize");
                FreeOptions = Export<OptionsRelease>("shaderc_compile_options_release");
                SetTarget = Export<OptionsSetTarget>("shaderc_compile_options_set_target_env");
                SetOptimization = Export<OptionsSetOptimization>("shaderc_compile_options_set_optimization_level");
                Compile = Export<CompileIntoSpv>("shaderc_compile_into_spv");
                Status = Export<ResultStatus>("shaderc_result_get_compilation_status");
                Error = Export<ResultPointer>("shaderc_result_get_error_message");
                Bytes = Export<ResultPointer>("shaderc_result_get_bytes");
                Length = Export<ResultLength>("shaderc_result_get_length");
                FreeResult = Export<ResultRelease>("shaderc_result_release");
            }
        }

        private static readonly object sync = new();
        private static Library? loaded;

        // Zero, or -2 with the reason in 'error'. 'name' only labels the cache file and messages.
        public static int Compile(string source, string name, ShaderKind kind, bool optimize, out byte[] spirv, out string error)
        {
            error = string.Empty;
            byte[] text = Encoding.UTF8.GetBytes(source);
            string path = CachePath(text, name, kind, optimize);
            if (ReadCached(path, out spirv)) return 0;
            ShaderBuild.Building();

            IntPtr compiler = IntPtr.Zero, options = IntPtr.Zero, result = IntPtr.Zero;
            Library? shaderc = null;
            try
            {
                shaderc = Load();
                compiler = shaderc.CreateCompiler();
                options = shaderc.CreateOptions();
                if (compiler == IntPtr.Zero || options == IntPtr.Zero)
                {
                    error = "The Vulkan shader compiler could not be initialized.";
                    return -2;
                }
                shaderc.SetTarget(options, TargetVulkan, Vulkan13);
                if (optimize) shaderc.SetOptimization(options, OptimizePerformance);
                result = shaderc.Compile(compiler, text, (UIntPtr)text.Length, (int)kind,
                    Encoding.UTF8.GetBytes(name + "\0"), "main\0"u8.ToArray(), options);
                if (result == IntPtr.Zero || shaderc.Status(result) != 0)
                {
                    error = $"Shader {name}: " + (result == IntPtr.Zero ? "the compiler returned no result."
                        : Marshal.PtrToStringUTF8(shaderc.Error(result)) ?? "compilation failed.");
                    return -2;
                }
                ulong length = (ulong)shaderc.Length(result);
                if (length < 20 || (length & 3) != 0 || length > 64 * 1024 * 1024)
                {
                    error = $"Shader {name}: invalid SPIR-V length {length}.";
                    return -2;
                }
                spirv = new byte[(int)length];
                Marshal.Copy(shaderc.Bytes(result), spirv, 0, spirv.Length);
            }
            catch (Exception exception) when (exception is InvalidOperationException or EntryPointNotFoundException)
            {
                error = $"Shader {name}: {exception.Message}";
                return -2;
            }
            finally
            {
                if (result != IntPtr.Zero) shaderc!.FreeResult(result);
                if (options != IntPtr.Zero) shaderc!.FreeOptions(options);
                if (compiler != IntPtr.Zero) shaderc!.FreeCompiler(compiler);
            }
            WriteCached(path, spirv);
            return 0;
        }

        private static string CachePath(byte[] text, string name, ShaderKind kind, bool optimize)
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData([(byte)kind, optimize ? (byte)1 : (byte)0]);
            hash.AppendData(text);
            return Path.Combine(ProgramFolder.Files, "vk_shader_cache",
                name + "." + Convert.ToHexString(hash.GetHashAndReset()) + ".spv");
        }

        private static bool ReadCached(string path, out byte[] spirv)
        {
            spirv = [];
            try
            {
                if (!File.Exists(path)) return false;
                byte[] data = File.ReadAllBytes(path);
                if (data.Length < CacheHeader + 20 || (data.Length & 3) != 0 || BitConverter.ToUInt32(data) != CacheMagic ||
                    BitConverter.ToUInt32(data, 4) != CompilerStamp || BitConverter.ToUInt32(data, CacheHeader) != SpirvMagic)
                {
                    File.Delete(path);
                    return false;
                }
                spirv = data[CacheHeader..];
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
        }

        // A cache that cannot be written only costs the compile again next time.
        private static void WriteCached(string path, byte[] spirv)
        {
            string temporary = path + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var data = new byte[CacheHeader + spirv.Length];
                BitConverter.TryWriteBytes(data, CacheMagic);
                BitConverter.TryWriteBytes(data.AsSpan(4), CompilerStamp);
                spirv.CopyTo(data, CacheHeader);
                File.WriteAllBytes(temporary, data);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { PipelineCacheFile.Delete(temporary); }
        }

        private static Library Load()
        {
            lock (sync)
            {
                if (loaded != null) return loaded;
                foreach (string candidate in Candidates())
                    if ((!Path.IsPathRooted(candidate) || File.Exists(candidate)) && NativeLibrary.TryLoad(candidate, out IntPtr module))
                        return loaded = new Library(module);
                throw new InvalidOperationException("shaderc_shared.dll was not found beside PX86, in VULKAN_SDK or in an installed Vulkan SDK.");
            }
        }

        private static IEnumerable<string> Candidates()
        {
            const string File = "shaderc_shared.dll";
            yield return Path.Combine(ProgramFolder.Files, File);
            yield return Path.Combine(ProgramFolder.Files, "runtimes", "win-x64", "native", File);
            var sdks = new List<string?>
            {
                Environment.GetEnvironmentVariable("VULKAN_SDK"),
                Environment.GetEnvironmentVariable("VULKAN_SDK", EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable("VULKAN_SDK", EnvironmentVariableTarget.Machine)
            };
            foreach (string root in new[]
            {
                @"C:\VulkanSDK",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VulkanSDK"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "VulkanSDK")
            })
            {
                try
                {
                    if (Directory.Exists(root))
                        sdks.AddRange(Directory.GetDirectories(root).OrderByDescending(static sdk => sdk, StringComparer.OrdinalIgnoreCase));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            foreach (string? sdk in sdks)
                if (!string.IsNullOrWhiteSpace(sdk))
                    yield return Path.Combine(sdk, "Bin", File);
            yield return File;
        }
    }
}
