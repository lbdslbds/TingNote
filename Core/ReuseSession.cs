using System.Runtime.InteropServices;
using System.Text;
using Google.Protobuf;
using static TingNote.Core.ReuseSpectrum;

namespace TingNote.Core;

internal sealed unsafe partial class OpenVino
{
    internal sealed class ReuseSession : IDisposable
    {
        private nint core;
        private readonly List<nint> models = [], requests = [], tensors = [];
        private readonly ReuseSpectrum spectrum = new();
        private readonly ReuseWeights weights;
        private readonly Stage encoder, time, frequency, merge, decoder;
        private readonly ReuseCompute? compute;
        public string Device { get; }

        private sealed class Stage(nint request)
        {
            internal readonly Dictionary<string, Tensor> Buffers = [];
            public Tensor this[string name] => Buffers[name];
            public void Run() => Check(ov_infer_request_infer(request));
        }

        public ReuseSession(string directory, string cache, InferenceDevice device)
        {
            try
            {
                Check(ov_core_create(out core));
                if (!Enum.IsDefined(device)) throw new ArgumentOutOfRangeException(nameof(device));
                if (device == InferenceDevice.NPU) CheckDevice(core, device);
                if (device != InferenceDevice.CPU)
                {
                    try { compute = new ReuseCompute(); }
                    catch (Exception ex) when (ex is InferenceException or DllNotFoundException or EntryPointNotFoundException)
                    {
                        // OpenCL is optional. Keep OpenVINO projections on
                        // the requested accelerator and run the scan on CPU.
                    }
                }
                if (device == InferenceDevice.GPU)
                {
                    try { CheckDevice(core, device); }
                    catch (InferenceException) when (compute != null)
                    {
                        // On a non-Intel GPU the OpenCL scan is available
                        // even when OpenVINO only lists the CPU plugin.
                        device = InferenceDevice.CPU;
                    }
                }
                Device = device switch
                {
                    InferenceDevice.NPU => compute == null ? "NPU + CPU" : "NPU + GPU",
                    InferenceDevice.GPU => compute == null ? "GPU + CPU" : "GPU",
                    _ => compute == null ? "CPU" : "GPU + CPU"
                };
                weights = new ReuseWeights(directory);
                cache = Directory.CreateDirectory(Path.Combine(cache, device.ToString())).FullName;
                encoder = Compile(new ReuseGraph(weights, "encoder").Encoder(), device, cache);
                time = Compile(new ReuseGraph(weights, "time").Project(compute != null ? 0 : Rows), device, cache);
                frequency = compute != null ? time : Compile(new ReuseGraph(weights, "frequency").Project(Columns), device, cache);
                bool scaled = device == InferenceDevice.NPU;
                merge = Compile(new ReuseGraph(weights, "merge").Merge(scaled), device, cache);
                decoder = Compile(new ReuseGraph(weights, "decoder").Decoder(), device, cache);
                // Compensate for the /64 in the scan at the next linear
                // projection. Scale both terms before NPU LayerNorm by
                // 1/8 and epsilon by 1/64 to avoid FP16 variance overflow.
                for (int i = 0; i < 30; i++)
                    foreach (var axis in new[] { "time", "freq" })
                    {
                        if (scaled)
                            foreach (string key in new[] { "output_proj.weight", "output_proj.bias" })
                            {
                                var values = weights[$"TSMamba.{i}.{axis}_mamba." + key];
                                for (int k = 0; k < values.Length; k++) values[k] /= 8;
                            }
                        foreach (var way in new[] { "forward", "backward" })
                        {
                            string path = $"TSMamba.{i}.{axis}_mamba.{way}_blocks.";
                            var a = weights[path + "A_log"];
                            for (int k = 0; k < a.Length; k++) a[k] = -MathF.Exp(a[k]);
                            var projection = weights[path + "out_proj.weight"];
                            for (int k = 0; k < projection.Length; k++) projection[k] *= 64;
                        }
                    }
            }
            catch { Dispose(); throw; }
        }

        private Stage Compile(ReuseGraph graph, InferenceDevice device, string cache)
        {
            var model = graph.Model;
            var data = model.ToByteArray();
            nint compiled;
            fixed (byte* bytes = data, key = "CACHE_DIR\0"u8, value = Encoding.UTF8.GetBytes(cache + '\0'),
                precision = "INFERENCE_PRECISION_HINT\0"u8, fp32 = "f32\0"u8)
            {
                Check(ov_core_read_model_from_memory_buffer(core, bytes, (nuint)data.Length, 0, out var native));
                try
                {
                    // GPU FP16 can overflow on high-energy speech before
                    // normalization. Prefer FP32 where the plugin supports it.
                    nint* props = stackalloc nint[] { (nint)key, (nint)value, (nint)precision, (nint)fp32 };
                    Check(ov_core_compile_model_props(core, native, device.ToString(),
                        device == InferenceDevice.GPU ? 2u : 1u, props, out compiled));
                    models.Add(compiled);
                }
                finally { ov_model_free(native); }
            }
            Check(ov_compiled_model_get_property(compiled, "EXECUTION_DEVICES", out var actual));
            try
            {
                if (Marshal.PtrToStringUTF8(actual)?.Split('.')[0] != device.ToString())
                    throw new InferenceException($"RE-USE 未使用指定设备 {device}。");
            }
            finally { ov_free(actual); }
            Check(ov_compiled_model_create_infer_request(compiled, out var request));
            requests.Add(request);
            Stage stage = new(request);
            foreach (var port in model.Graph.Input.Concat(model.Graph.Output))
            {
                Check(ov_infer_request_get_tensor(request, port.Name, out var tensor));
                tensors.Add(tensor);
                Check(ov_tensor_get_byte_size(tensor, out var size));
                long expected = port.Type.TensorType.Shape.Dim.Aggregate(4L, (n, d) => n * d.DimValue);
                if ((long)size != expected) throw new InferenceException($"RE-USE 张量大小异常 {port.Name}");
                Check(ov_tensor_data(tensor, out var ptr));
                stage.Buffers.Add(port.Name, new(ptr, checked((int)size)));
            }
            return stage;
        }

        public void Enhance(ReadOnlySpan<short> input, Span<short> output)
        {
            if (!input.ContainsAnyExcept((short)0)) { output.Clear(); return; }
            spectrum.Analyze(input, encoder["spectrum"].Floats);
            encoder.Run();
            Tensor x = encoder["encoded"];
            for (int i = 0; i < 30; i++)
            {
                x = Layer(x, time, Rows, $"TSMamba.{i}.time_mamba.");
                x = Layer(x, frequency, Columns, $"TSMamba.{i}.freq_mamba.");
            }
            foreach (float value in x.Floats)
                if (!float.IsFinite(value)) throw new InferenceException("RE-USE 中间特征异常。");
            x.Floats.CopyTo(decoder["latent"].Floats);
            decoder.Run();
            spectrum.Synthesize(decoder["magnitude"].Floats, decoder["real"].Floats,
                decoder["imaginary"].Floats, output);
        }

        private static readonly string[] ProjectKeys =
            ["in_proj.weight", "conv1d.bias", "conv1d.weight", "x_proj.weight", "dt_proj.weight", "dt_proj.bias"];
        private static readonly string[] MergeKeys = ["output_proj.weight", "output_proj.bias", "norm.weight", "norm.bias"];

        private Tensor Layer(Tensor input, Stage project, int length, string prefix)
        {
            const int points = Rows * Columns;
            string fw = prefix + "forward_blocks.", bw = prefix + "backward_blocks.";
            void Load(Tensor tensor, string key)
            {
                var values = weights[fw + key];
                values.CopyTo(tensor.Floats);
                weights[bw + key].CopyTo(tensor.Floats[values.Length..]);
            }

            if (compute != null) Load(project["in_proj.weight"], "in_proj.weight");
            else foreach (string key in ProjectKeys) Load(project[key], key);
            Load(merge["out_proj.weight"], "out_proj.weight");
            foreach (string key in MergeKeys) weights[prefix + key].CopyTo(merge[key].Floats);

            var x = project["x"].Floats;
            var skip = merge["skip"].Floats;
            for (int i = 0; i < points; i++)
            {
                int offset = ((i % length) * (points / length) + i / length) * 64;
                var features = input.Floats.Slice(offset, 64);
                features.CopyTo(skip[(i * 64)..]);
                features.CopyTo(x[(i * 64)..]);
                int reversed = i - 2 * (i % length) + length - 1;
                features.CopyTo(x[((points + reversed) * 64)..]);
            }
            project.Run();
            if (compute != null)
                compute.Run(weights, fw, bw, length, project["xz"], merge["state"]);
            else
                Scan(project, fw, bw, length);
            merge.Run();
            return merge["result"];
        }

        private void Scan(Stage project, string fw, string bw, int length)
        {
            const int points = Rows * Columns;
            var u = project["u"];
            var gate = project["gate"];
            var delta = project["delta"];
            var bc = project["bc"];
            var result = merge["state"];
            var a = weights[fw + "A_log"];
            var backA = weights[bw + "A_log"];
            var d = weights[fw + "D"];
            var backD = weights[bw + "D"];
            Parallel.For(0, 2 * points / length, seq =>
            {
                bool reverse = seq * length >= points;
                int start = seq * length;
                ReuseScan.Run(length, reverse, reverse ? backA : a, reverse ? backD : d,
                    u.Floats[(start * 256)..], gate.Floats[(start * 256)..], delta.Floats[(start * 256)..],
                    bc.Floats[(start * 32)..], result.Floats[(start * 256)..]);
            });
        }

        public void Dispose()
        {
            compute?.Dispose();
            foreach (var t in tensors) ov_tensor_free(t);
            foreach (var req in requests) ov_infer_request_free(req);
            foreach (var m in models) ov_compiled_model_free(m);
            tensors.Clear();
            requests.Clear();
            models.Clear();
            if (core != 0) ov_core_free(core);
            core = 0;
        }
    }
}
