using System.Runtime.InteropServices;
using System.Text.Json;
using Google.Protobuf;
using Onnx;
using static TingNote.Core.ReuseSpectrum;

namespace TingNote.Core;

// Only the pinned, verified F32 checkpoint is accepted. No repository code,
// external data paths or Python deserialization are involved.
internal sealed class ReuseWeights
{
    private readonly Dictionary<string, (long[] Shape, float[] Values)> tensors = [];

    internal ReuseWeights(string directory)
    {
        ReuseStore.Verify(directory);
        using var file = File.OpenRead(Path.Combine(directory, ReuseStore.Weights));
        using var reader = new BinaryReader(file);
        int length = checked((int)reader.ReadInt64());
        using var header = JsonDocument.Parse(reader.ReadBytes(length));
        foreach (var item in header.RootElement.EnumerateObject())
        {
            var spec = item.Value;
            long[] shape = spec.GetProperty("shape").EnumerateArray().Select(d => d.GetInt64()).ToArray();
            var range = spec.GetProperty("data_offsets");
            int offset = range[0].GetInt32(), bytes = range[1].GetInt32() - offset;
            if (spec.GetProperty("dtype").GetString() != "F32" || bytes != shape.Aggregate(4L, (a, b) => checked(a * b)))
                throw new InvalidDataException($"RE-USE 权重格式错误 {item.Name}");
            file.Position = 8L + length + offset;
            var values = new float[bytes / sizeof(float)];
            file.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
            tensors.Add(item.Name, (shape, values));
        }
    }

    public float[] this[string name] => tensors[name].Values;
    public long[] Shape(string name) => tensors[name].Shape;
}

// Specialize SEMamba to a fixed window so OpenVINO can compile it for
// static-shape accelerators. Keep graphs in memory, cache only device blobs.
internal sealed class ReuseGraph(ReuseWeights weights, string name)
{
    private const int Points = Rows * Columns;
    private readonly GraphProto graph = new() { Name = name };
    private int id;
    private string Next() => "v" + id++;
    public ModelProto Model => new() { IrVersion = 8, OpsetImport = { new OperatorSetIdProto { Version = 17 } }, Graph = graph };

    private static ValueInfoProto Port(string name, long[] shape)
    {
        var type = new TypeProto.Types.Tensor { ElemType = 1, Shape = new() };
        foreach (long d in shape) type.Shape.Dim.Add(new TensorShapeProto.Types.Dimension { DimValue = d });
        return new() { Name = name, Type = new() { TensorType = type } };
    }

    private string Input(string key, params long[] shape)
    {
        graph.Input.Add(Port(key, shape));
        return key;
    }

    private void Output(string value, string key, params long[] shape)
    {
        graph.Node.Add(new NodeProto { OpType = "Identity", Input = { value }, Output = { key } });
        graph.Output.Add(Port(key, shape));
    }

    private string Weight(string key, params long[] shape)
    {
        graph.Initializer.Add(new TensorProto
        {
            Name = key, DataType = 1, Dims = { shape.Length > 0 ? shape : weights.Shape(key) },
            RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(weights[key].AsSpan()))
        });
        return key;
    }

    private string Ints(params long[] values)
    {
        string key = Next();
        graph.Initializer.Add(new TensorProto { Name = key, DataType = 7, Dims = { values.Length }, Int64Data = { values } });
        return key;
    }

    private static AttributeProto Attr(string name, long value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };
    private static AttributeProto ListAttr(string name, params long[] values) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Ints, Ints = { values } };
    private string Op(string op, string[] inputs, params AttributeProto[] attributes)
    {
        string result = Next();
        graph.Node.Add(new NodeProto { OpType = op, Input = { inputs }, Output = { result }, Attribute = { attributes } });
        return result;
    }

    private string Transpose(string x, params long[] axes) => Op("Transpose", [x], ListAttr("perm", axes));
    private string Reshape(string x, params long[] shape) => Op("Reshape", [x, Ints(shape)]);
    private string Slice(string x, int axis, int from, int to) => Op("Slice", [x, Ints(from), Ints(to), Ints(axis)]);
    private string Add(string x, string y) => Op("Add", [x, y]);
    private string Mul(string x, string y) => Op("Mul", [x, y]);
    private string Silu(string x) => Mul(x, Op("Sigmoid", [x]));

    private string Conv(string x, string path, int pad = 0, int freq = 0, bool down = false) =>
        Op("Conv", [x, Weight(path + ".weight"), Weight(path + ".bias")],
            ListAttr("pads", pad, freq, pad, freq), ListAttr("dilations", Math.Max(1, pad), 1),
            ListAttr("strides", down ? 4 : 1, down ? 2 : 1));

    private string Activate(string x, string path)
    {
        x = Op("InstanceNormalization", [x, Weight(path + ".1.weight"), Weight(path + ".1.bias")]);
        return Op("PRelu", [x, Weight(path + ".2.weight", 64, 1, 1)]);
    }

    private string Dense(string x, string path)
    {
        string skip = x;
        for (int i = 0; i < 4; i++)
        {
            string prefix = $"{path}.dense_block.dense_block.{i}";
            x = Activate(Conv(skip, prefix + ".0", 1 << i, 1), prefix);
            if (i < 3) skip = Op("Concat", [x, skip], Attr("axis", 1));
        }
        return x;
    }

    public ReuseGraph Encoder()
    {
        const string path = "dense_encoder", first = path + ".dense_conv_1", last = path + ".dense_conv_2";
        string x = Input("spectrum", 1, 2, Height, Width);
        x = Activate(Conv(x, first + ".0"), first);
        x = Activate(Conv(Dense(x, path), last + ".0", down: true), last);
        Output(Transpose(x, 0, 2, 3, 1), "encoded", 1, Rows, Columns, 64);
        return this;
    }

    private string Upsample(string x, string path, int height, int width, int factor)
    {
        x = Conv(x, path + ".0.conv", freq: 1);
        x = Reshape(x, factor, 64, height, width);
        x = Transpose(x, 1, 2, 3, 0);
        return Activate(Reshape(x, 1, 64, height, width * factor), path);
    }

    public ReuseGraph Decoder()
    {
        string input = Transpose(Input("latent", 1, Rows, Columns, 64), 0, 3, 1, 2);
        string Decode(string path)
        {
            string x = Upsample(Dense(input, path), path + ".up_conv1", Rows, Columns, 2);
            x = Upsample(Transpose(x, 0, 1, 3, 2), path + ".up_conv2", Columns * 2, Rows, 4);
            return Transpose(x, 0, 1, 3, 2);
        }
        string mag = Decode("mask_decoder"), phase = Decode("phase_decoder");
        Output(Conv(mag, "mask_decoder.final_conv"), "magnitude", 1, 1, Rows * 4, Columns * 2);
        Output(Conv(phase, "phase_decoder.phase_conv_r"), "real", 1, 1, Rows * 4, Columns * 2);
        Output(Conv(phase, "phase_decoder.phase_conv_i"), "imaginary", 1, 1, Rows * 4, Columns * 2);
        return this;
    }

    // Share a pair of compiled graphs between all 30 layers. Both directions
    // run in one batch. Supply the per-layer matrices as fixed-shape inputs.
    private string Linear(string x, string key, int from, int to) =>
        Op("MatMul", [x, Transpose(Input(key, 2, to, from), 0, 2, 1)]);

    public ReuseGraph Project(int length)
    {
        string xz = Linear(Input("x", 2, Points, 64), "in_proj.weight", 64, 512);
        if (length == 0)
        {
            Output(xz, "xz", 2, Points, 512);
            return this;
        }
        string x = Reshape(Slice(xz, 2, 0, 256), 2, Points / length, length, 256);
        string z = Slice(xz, 2, 256, 512);
        // Four taps of the causal depthwise convolution. Keep sequence
        // boundaries separate even when the frequency and time axes swap.
        string padded = Op("Pad", [x, Ints(0, 0, 3, 0, 0, 0, 0, 0)]);
        string conv = Input("conv1d.bias", 2, 1, 1, 256);
        string taps = Transpose(Input("conv1d.weight", 2, 256, 1, 4), 0, 2, 3, 1);
        for (int i = 0; i < 4; i++)
            conv = Add(conv, Mul(Slice(padded, 2, i, i + length), Slice(taps, 2, i, i + 1)));
        string u = Silu(Reshape(conv, 2, Points, 256));
        string coeff = Linear(u, "x_proj.weight", 256, 36);
        string dt = Linear(Slice(coeff, 2, 0, 4), "dt_proj.weight", 4, 256);
        dt = Op("Softplus", [Add(dt, Input("dt_proj.bias", 2, 1, 256))]);
        Output(u, "u", 2, Points, 256);
        Output(Silu(z), "gate", 2, Points, 256);
        Output(dt, "delta", 2, Points, 256);
        Output(Slice(coeff, 2, 4, 36), "bc", 2, Points, 32);
        return this;
    }

    public ReuseGraph Merge(bool scaled)
    {
        string skip = Input("skip", Points, 64);
        string y = Linear(Input("state", 2, Points, 256), "out_proj.weight", 256, 64);
        y = Reshape(Transpose(Add(y, skip), 1, 0, 2), Points, 128);
        y = Op("MatMul", [y, Transpose(Input("output_proj.weight", 64, 128), 1, 0)]);
        y = Add(y, Input("output_proj.bias", 64));
        y = Op("LayerNormalization", [y, Input("norm.weight", 64), Input("norm.bias", 64)],
            new AttributeProto { Name = "epsilon", Type = AttributeProto.Types.AttributeType.Float, F = scaled ? 1e-5f / 64 : 1e-5f });
        Output(Add(y, skip), "result", Points, 64);
        return this;
    }
}
