using System.Runtime.InteropServices;
using System.Text;

namespace TingNote.Core;

internal sealed unsafe partial class OpenVino
{
    // The native rank is an ov_dimension_t, two int64 bounds.
    [StructLayout(LayoutKind.Sequential)]
    private struct PartialShape { public long Min, Max; public nint Dimensions; }

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ov_core_read_model_unicode(nint core, string path, string? weights, out nint model);
    [LibraryImport(Lib)]
    private static partial int ov_model_reshape_by_port_indexes(nint model, nuint* indexes, PartialShape* shapes, nuint size);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int ov_infer_request_get_tensor(nint request, string name, out nint tensor);

    internal sealed class HorizonSession : IDisposable
    {
        private const int Length = 192;
        private nint core, compiled, request;
        private readonly List<nint> tensors = [];
        private readonly Tensor ids, mask, logits;

        public HorizonSession(string path, string cache, InferenceDevice device)
        {
            try
            {
                Check(ov_core_create(out core));
                CheckDevice(core, device);
                Check(ov_core_read_model_unicode(core, path, null, out var model));
                try
                {
                    // The ONNX graph has two [batch, tokens] inputs. Fix them
                    // before compilation so the same graph works on the NPU.
                    long* dims = stackalloc long[] { 1, 1, Length, Length };
                    PartialShape shape = new() { Min = 2, Max = 2, Dimensions = (nint)dims };
                    PartialShape* shapes = stackalloc PartialShape[] { shape, shape };
                    nuint* indexes = stackalloc nuint[] { 0, 1 };
                    Check(ov_model_reshape_by_port_indexes(model, indexes, shapes, 2));
                    Directory.CreateDirectory(cache);
                    fixed (byte* key = "CACHE_DIR\0"u8, value = Encoding.UTF8.GetBytes(cache + '\0'))
                    {
                        nint* props = stackalloc nint[] { (nint)key, (nint)value };
                        Check(ov_core_compile_model_props(core, model, device.ToString(), 1, props, out compiled));
                    }
                }
                finally { ov_model_free(model); }
                Check(ov_compiled_model_get_property(compiled, "EXECUTION_DEVICES", out var valuePtr));
                try
                {
                    string? actual = Marshal.PtrToStringUTF8(valuePtr);
                    if (actual?.Split('.')[0] != device.ToString())
                        throw new InferenceException($"Horizon 需要 {device}，实际设备为 {actual}。");
                }
                finally { ov_free(valuePtr); }
                Check(ov_compiled_model_create_infer_request(compiled, out request));
                ids = Buffer("input_ids", Length * sizeof(long));
                mask = Buffer("attention_mask", Length * sizeof(long));
                logits = Buffer("logits", 2 * sizeof(float));
            }
            catch { Dispose(); throw; }
        }

        private Tensor Buffer(string name, int size)
        {
            Check(ov_infer_request_get_tensor(request, name, out var tensor));
            tensors.Add(tensor);
            Check(ov_tensor_get_byte_size(tensor, out var length));
            if (length != (nuint)size) throw new InferenceException($"Horizon 输入输出大小异常 {name}");
            Check(ov_tensor_data(tensor, out var data));
            return new(data, size);
        }

        public double Probability(ReadOnlySpan<int> text, ReadOnlySpan<int> hypothesis)
        {
            // Pair template <bos> A <eos> B <eos>. Only trim the oldest
            // tokens of A, retaining the complete hypothesis and latest speech.
            int limit = Length - 3 - hypothesis.Length;
            if (text.Length > limit) text = text[^limit..];
            var input = MemoryMarshal.Cast<byte, long>(ids.Bytes);
            var attention = MemoryMarshal.Cast<byte, long>(mask.Bytes);
            int i = 0;
            input[i++] = 2;
            foreach (int id in text) input[i++] = id;
            input[i++] = 1;
            foreach (int id in hypothesis) input[i++] = id;
            input[i++] = 1;
            input[i..].Clear();
            attention[..i].Fill(1);
            attention[i..].Clear();
            Check(ov_infer_request_infer(request));
            var output = logits.Floats;
            if (!float.IsFinite(output[0]) || !float.IsFinite(output[1]))
                throw new InferenceException("Horizon 返回无效分数。");
            // id2label: 0 = not_entailment, 1 = entailment. Each
            // hypothesis is independent so events can occur together.
            return 1 / (1 + Math.Exp((double)output[0] - output[1]));
        }

        public void Dispose()
        {
            foreach (var tensor in tensors) ov_tensor_free(tensor);
            tensors.Clear();
            if (request != 0) ov_infer_request_free(request);
            if (compiled != 0) ov_compiled_model_free(compiled);
            if (core != 0) ov_core_free(core);
            request = compiled = core = 0;
        }
    }
}
