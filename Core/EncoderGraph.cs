using Google.Protobuf;
using Onnx;
using System.Security.Cryptography;

namespace TingNote.Core;

internal static class EncoderGraph
{
    // SHA-256 of the batch-one graph generated from the pinned 480 ms model.
    private const string ConvertedHash = "E85988DF67F19319AAFCA5A7EB28AEABFF45C26AC9F9E041B9556186EF9AAEB8";
    // Only called after ModelStore.Verify. All three graphs have batch N,
    // including the time-major caches where N is not the first axis.
    internal static ModelProto Prepare(string path, bool encoder)
    {
        using var input = File.OpenRead(path);
        var model = ModelProto.Parser.ParseFrom(input);
        var graph = model.Graph;
        foreach (var tensor in graph.Input)
            foreach (var dimension in tensor.Type.TensorType.Shape.Dim)
                if (dimension.DimParam == "N") dimension.DimValue = 1;

        if (encoder) ConvertProjections(graph);
        return model;
    }

    internal static string CachePath(string cache) => Path.Combine(cache, "encoder-v1.onnx");

    internal static string CachedEncoder(string directory, string cache)
    {
        Directory.CreateDirectory(cache);
        string path = CachePath(cache);
        if (File.Exists(path))
        {
            using var existing = File.OpenRead(path);
            if (Convert.ToHexString(SHA256.HashData(existing)) == ConvertedHash) return path;
        }
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var graph = Prepare(Path.Combine(directory, "encoder.int8.onnx"), true);
            using (var stream = File.Create(temp)) graph.WriteTo(stream);
            using (var check = File.OpenRead(temp))
                if (Convert.ToHexString(SHA256.HashData(check)) != ConvertedHash)
                    throw new InvalidDataException("X-ASR 编码器转换结果与指定模型不符。");
            File.Move(temp, path, overwrite: true);
            return path;
        }
        finally { File.Delete(temp); }
    }

    // DynamicQuantizeLinear -> MatMulInteger -> Cast -> scale gives blank
    // predictions on Intel NPU. Keep the original signed INT8 weights and
    // per-tensor scales, but let the compiler choose activation precision.
    private static void ConvertProjections(GraphProto graph)
    {
        var producer = graph.Node.SelectMany(n => n.Output.Select(o => (o, n))).ToDictionary(x => x.o, x => x.n);
        var consumers = graph.Node.SelectMany(n => n.Input.Select(i => (i, n))).ToLookup(x => x.i, x => x.n);
        var remove = new HashSet<NodeProto>(ReferenceEqualityComparer.Instance);
        var replacements = new Dictionary<NodeProto, (NodeProto Weights, NodeProto Multiply)>(ReferenceEqualityComparer.Instance);
        foreach (var op in graph.Node.Where(n => n.OpType == "MatMulInteger"))
        {
            var activation = producer[op.Input[0]];
            var cast = consumers[op.Output[0]].Single();
            var result = consumers[cast.Output[0]].Single();
            var scale = producer[result.Input[1]];
            if (activation.OpType != "DynamicQuantizeLinear" || cast.OpType != "Cast" ||
                result.OpType != "Mul" || scale.OpType != "Mul" || activation.Output[1] != scale.Input[0])
                throw new InvalidDataException("X-ASR 量化结构不匹配。");
            remove.UnionWith([activation, cast, result, scale]);
            string weights = op.Input[1] + "_deq";
            replacements.Add(op, (
                new NodeProto { OpType = "DequantizeLinear", Input = { op.Input[1], scale.Input[1], op.Input[3] }, Output = { weights } },
                new NodeProto { OpType = "MatMul", Input = { activation.Input[0], weights }, Output = { result.Output[0] } }));
        }
        if (replacements.Count != 344) throw new InvalidDataException("X-ASR 编码器版本不匹配。");
        var original = graph.Node.ToArray();
        graph.Node.Clear();
        foreach (var node in original)
        {
            if (remove.Contains(node)) continue;
            if (replacements.TryGetValue(node, out var pair))
            {
                graph.Node.Add(pair.Weights);
                graph.Node.Add(pair.Multiply);
            }
            else graph.Node.Add(node);
        }
    }
}
