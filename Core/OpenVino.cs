using System.Runtime.InteropServices;
using System.Text;
using Google.Protobuf;

namespace TingNote.Core;

internal sealed class InferenceException(string message) : Exception(message);

// The ORT distributed with sherpa-onnx has no OpenVINO EP. Use the OpenVINO
// C runtime directly so a failed NPU compile cannot silently select the CPU.
internal sealed unsafe partial class OpenVino : IDisposable
{
    private nint core;
    private readonly List<nint> requests = [];
    private readonly List<nint> tensors = [];

    internal OpenVino()
    {
        Check(ov_core_create(out core));
        try
        {
            Check(ov_core_get_property(core, "NPU", "FULL_DEVICE_NAME", out var name));
            ov_free(name);
        }
        catch { Dispose(); throw; }
    }

    internal readonly record struct Request(nint Handle)
    {
        public void Run() => Check(ov_infer_request_infer(Handle));
    }

    internal Request Npu(string path, string cache)
    {
        fixed (byte* key = "CACHE_DIR\0"u8, value = Encoding.UTF8.GetBytes(cache + '\0'))
        {
            nint* property = stackalloc nint[2] { (nint)key, (nint)value };
            Check(ov_core_compile_model_from_file_unicode_props(core, path, "NPU\0"u8, 1, property, out var compiled));
            return CreateRequest(compiled, requireNpu: true);
        }
    }

    internal Request Cpu(string path)
    {
        var data = EncoderGraph.Prepare(path, false).ToByteArray();
        fixed (byte* bytes = data, key = "INFERENCE_NUM_THREADS\0"u8, value = "1\0"u8)
        {
            Check(ov_core_read_model_from_memory_buffer(core, bytes, (nuint)data.Length, 0, out var model));
            try
            {
                nint* property = stackalloc nint[2] { (nint)key, (nint)value };
                Check(ov_core_compile_model_props(core, model, "CPU", 1, property, out var compiled));
                return CreateRequest(compiled);
            }
            finally { ov_model_free(model); }
        }
    }

    private Request CreateRequest(nint compiled, bool requireNpu = false)
    {
        try
        {
            if (requireNpu)
            {
                Check(ov_compiled_model_get_property(compiled, "EXECUTION_DEVICES", out var value));
                try
                {
                    string? devices = Marshal.PtrToStringUTF8(value);
                    if (devices is null || !devices.Contains("NPU", StringComparison.OrdinalIgnoreCase))
                        throw new InferenceException("未能确认编码器正在使用 NPU。");
                }
                finally { ov_free(value); }
            }
            Check(ov_compiled_model_create_infer_request(compiled, out var request));
            requests.Add(request);
            return new(request);
        }
        finally { ov_compiled_model_free(compiled); }
    }

    // Requests are static-shape and synchronous. Keep their tensor handles alive
    // for the entire session so state transfers do not allocate per frame.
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

    internal readonly record struct Tensor(nint Data, int Size)
    {
        public Span<byte> Bytes => new((void*)Data, Size);
        public Span<float> Floats => MemoryMarshal.Cast<byte, float>(Bytes);
    }

    public void Dispose()
    {
        foreach (var tensor in tensors) ov_tensor_free(tensor);
        tensors.Clear();
        foreach (var request in requests) ov_infer_request_free(request);
        requests.Clear();
        if (core != 0) ov_core_free(core);
        core = 0;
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
