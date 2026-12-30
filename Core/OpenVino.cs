using System.Runtime.InteropServices;
using System.Text;
using Google.Protobuf;

namespace TingNote.Core;

internal sealed class InferenceException(string message) : Exception(message);

// The ORT distributed with sherpa-onnx has no OpenVINO EP. Use the OpenVINO
// C runtime directly and verify the encoder's actual execution device.
internal sealed unsafe partial class OpenVino : SafeHandle
{
    private readonly nint encoder, decoder, joiner;
    private readonly InferenceDevice device;
    public override bool IsInvalid => handle == 0;

    // Retain the previous NPU cache location. OpenVINO validates its own
    // device-specific blobs when a session actually opens the graph.
    private static string Cache => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "TingNote", "NpuCache");
    private static string EncoderCache(InferenceDevice device) =>
        device == InferenceDevice.NPU ? Cache : Path.Combine(Cache, "GPU");
    private static string CpuCache => Path.Combine(Cache, "CPU");

    internal static bool HasDiskCache(InferenceDevice device)
    {
        static bool HasBlobs(string path, int count) => Directory.Exists(path) &&
            new DirectoryInfo(path).EnumerateFiles("*.blob").Where(f => f.Length > 0).Take(count).Count() == count;
        return File.Exists(EncoderGraph.CachePath(Cache)) && HasBlobs(EncoderCache(device), 1) && HasBlobs(CpuCache, 2);
    }

    // Query availability without opening a model or allocating inference tensors.
    internal static void Probe(InferenceDevice device)
    {
        Check(ov_core_create(out var core));
        try { CheckDevice(core, device); }
        finally { ov_core_free(core); }
    }

    private static void CheckDevice(nint core, InferenceDevice device)
    {
        Check(ov_core_get_property(core, device.ToString(), "FULL_DEVICE_NAME", out var name));
        ov_free(name);
    }

    private OpenVino(string directory, InferenceDevice device) : base(0, true)
    {
        if (device is not (InferenceDevice.NPU or InferenceDevice.GPU))
            throw new ArgumentOutOfRangeException(nameof(device));
        this.device = device;
        Check(ov_core_create(out var core));
        SetHandle(core);
        try
        {
            string target = device.ToString();
            CheckDevice(core, device);
            string graph = EncoderGraph.CachedEncoder(directory, Cache);
            encoder = Encoder(graph, EncoderCache(device));
            Check(ov_compiled_model_get_property(encoder, "EXECUTION_DEVICES", out var value));
            try
            {
                string? devices = Marshal.PtrToStringUTF8(value);
                if (devices != target && devices?.StartsWith(target + ".", StringComparison.Ordinal) != true)
                    throw new InferenceException($"编码器需要 {target}，实际执行设备为 {devices ?? "未知"}。");
            }
            finally { ov_free(value); }

            // Small sequential decoder and joiner requests stay on CPU.
            string cpuCache = Directory.CreateDirectory(CpuCache).FullName;
            decoder = Cpu(Path.Combine(directory, "decoder.onnx"), cpuCache);
            joiner = Cpu(Path.Combine(directory, "joiner.int8.onnx"), cpuCache);
        }
        catch { Dispose(); throw; }
    }

    private nint Encoder(string path, string cache)
    {
        Directory.CreateDirectory(cache);
        fixed (byte* key = "CACHE_DIR\0"u8, value = Encoding.UTF8.GetBytes(cache + '\0'))
        {
            nint* property = stackalloc nint[2] { (nint)key, (nint)value };
            Check(ov_core_compile_model_from_file_unicode_props(handle, path,
                device == InferenceDevice.NPU ? "NPU\0"u8 : "GPU\0"u8, 1, property, out var compiled));
            return compiled;
        }
    }

    private nint Cpu(string path, string cache)
    {
        var data = EncoderGraph.Prepare(path, false).ToByteArray();
        fixed (byte* bytes = data, key = "INFERENCE_NUM_THREADS\0"u8, value = "1\0"u8,
            cacheKey = "CACHE_DIR\0"u8, cacheValue = Encoding.UTF8.GetBytes(cache + '\0'))
        {
            Check(ov_core_read_model_from_memory_buffer(handle, bytes, (nuint)data.Length, 0, out var model));
            try
            {
                nint* property = stackalloc nint[4] { (nint)key, (nint)value, (nint)cacheKey, (nint)cacheValue };
                Check(ov_core_compile_model_props(handle, model, "CPU", 2, property, out var compiled));
                return compiled;
            }
            finally { ov_model_free(model); }
        }
    }

    protected override bool ReleaseHandle()
    {
        if (joiner != 0) ov_compiled_model_free(joiner);
        if (decoder != 0) ov_compiled_model_free(decoder);
        if (encoder != 0) ov_compiled_model_free(encoder);
        ov_core_free(handle);
        return true;
    }

    internal readonly record struct Request(nint Handle)
    {
        public void Run() => Check(ov_infer_request_infer(Handle));
    }

    internal readonly record struct Tensor(nint Data, int Size)
    {
        public Span<byte> Bytes => new((void*)Data, Size);
        public Span<float> Floats => MemoryMarshal.Cast<byte, float>(Bytes);
    }

    internal sealed class Session : IDisposable
    {
        private readonly OpenVino model;
        private readonly List<nint> requests = [];
        private readonly List<nint> tensors = [];
        internal Request Encoder { get; }
        internal Request Decoder { get; }
        internal Request Joiner { get; }

        internal Session(string directory, InferenceDevice device)
        {
            model = new OpenVino(directory, device);
            try
            {
                Encoder = CreateRequest(model.encoder);
                Decoder = CreateRequest(model.decoder);
                Joiner = CreateRequest(model.joiner);
            }
            catch { Dispose(); throw; }
        }

        private Request CreateRequest(nint compiled)
        {
            Check(ov_compiled_model_create_infer_request(compiled, out var request));
            requests.Add(request);
            return new(request);
        }

        internal Tensor Buffer(Request request, int index, bool output = false)
        {
            nint tensor;
            Check(output ? ov_infer_request_get_output_tensor_by_index(request.Handle, (nuint)index, out tensor)
                         : ov_infer_request_get_input_tensor_by_index(request.Handle, (nuint)index, out tensor));
            tensors.Add(tensor);
            Check(ov_tensor_data(tensor, out var data));
            Check(ov_tensor_get_byte_size(tensor, out var length));
            return new(data, checked((int)length));
        }

        public void Dispose()
        {
            foreach (var tensor in tensors) ov_tensor_free(tensor);
            tensors.Clear();
            foreach (var request in requests) ov_infer_request_free(request);
            requests.Clear();
            model.Dispose();
        }
    }

    private static void Check(int status)
    {
        if (status != 0) throw new InferenceException(Marshal.PtrToStringUTF8(ov_get_last_err_msg()) ?? $"OpenVINO {status}");
    }

    private const string Lib = "openvino_c";
    [LibraryImport(Lib)] private static partial int ov_core_create(out nint core);
    [LibraryImport(Lib)] private static partial void ov_core_free(nint core);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial int ov_core_get_property(nint core, string device, string key, out nint value);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf16)] private static partial int ov_core_compile_model_from_file_unicode_props(nint core, string path, ReadOnlySpan<byte> device, nuint count, nint* props, out nint compiled);
    [LibraryImport(Lib)] private static partial int ov_core_read_model_from_memory_buffer(nint core, byte* bytes, nuint length, nint weights, out nint model);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial int ov_core_compile_model_props(nint core, nint model, string device, nuint count, nint* props, out nint compiled);
    [LibraryImport(Lib)] private static partial void ov_model_free(nint model);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial int ov_compiled_model_get_property(nint compiled, string key, out nint value);
    [LibraryImport(Lib)] private static partial int ov_compiled_model_create_infer_request(nint compiled, out nint request);
    [LibraryImport(Lib)] private static partial void ov_compiled_model_free(nint compiled);
    [LibraryImport(Lib)] private static partial int ov_infer_request_get_input_tensor_by_index(nint request, nuint index, out nint tensor);
    [LibraryImport(Lib)] private static partial int ov_infer_request_get_output_tensor_by_index(nint request, nuint index, out nint tensor);
    [LibraryImport(Lib)] private static partial int ov_infer_request_infer(nint request);
    [LibraryImport(Lib)] private static partial void ov_infer_request_free(nint request);
    [LibraryImport(Lib)] private static partial int ov_tensor_data(nint tensor, out nint data);
    [LibraryImport(Lib)] private static partial int ov_tensor_get_byte_size(nint tensor, out nuint size);
    [LibraryImport(Lib)] private static partial void ov_tensor_free(nint tensor);
    [LibraryImport(Lib)] private static partial nint ov_get_last_err_msg();
    [LibraryImport(Lib)] private static partial void ov_free(nint text);
}
