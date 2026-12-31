using System.Runtime.InteropServices;
using System.Text;
using static TingNote.Core.ReuseSpectrum;

namespace TingNote.Core;

// Optional OpenCL 1.2 GPU kernel for the selective scan between the
// OpenVINO projections. This is local to the inference worker process.
internal sealed unsafe partial class ReuseCompute : IDisposable
{
    private const int Points = Rows * Columns;
    private const int WeightCount = 256 * (4 + 1 + 36 + 4 + 1 + 16 + 1);
    private nint context, queue, program, causal, coefficients, scan;
    private readonly List<nint> buffers = [];
    private readonly nint xz, w, u, bc, result;
    private readonly float[] parameters = new float[2 * WeightCount];

    private static nint Gpu()
    {
        Check(clGetPlatformIDs(0, null, out uint count));
        var platforms = new nint[count];
        fixed (nint* p = platforms) Check(clGetPlatformIDs(count, p, out _));
        foreach (var platform in platforms)
            if (clGetDeviceIDs(platform, 4, 1, out var device, out _) == 0) return device;
        throw new InferenceException("没有 OpenCL GPU。");
    }

    public ReuseCompute()
    {
        try
        {
            nint gpu = Gpu();
            context = clCreateContext(0, 1, &gpu, 0, 0, out var error);
            Check(error);
            queue = clCreateCommandQueue(context, gpu, 0, out error);
            Check(error);
            using var stream = typeof(ReuseCompute).Assembly.GetManifestResourceStream("TingNote.Core.ReuseKernels.cl")!;
            using var reader = new StreamReader(stream);
            string code = $"#define POINTS {Points}\n#define WEIGHTS {WeightCount}\n" + reader.ReadToEnd();
            fixed (byte* ptr = Encoding.UTF8.GetBytes(code + '\0'))
            {
                nint source = (nint)ptr;
                program = clCreateProgramWithSource(context, 1, &source, 0, out error);
                Check(error);
            }
            Check(clBuildProgram(program, 1, &gpu, "-cl-std=CL1.2", 0, 0));
            causal = clCreateKernel(program, "causal", out error);
            Check(error);
            coefficients = clCreateKernel(program, "coefficients", out error);
            Check(error);
            scan = clCreateKernel(program, "scan", out error);
            Check(error);
            xz = Buffer(2 * Points * 512);
            w = Buffer(parameters.Length);
            u = Buffer(2 * Points * 256);
            bc = Buffer(2 * Points * 36);
            result = Buffer(2 * Points * 256);
            Bind(causal, [xz, w, u]);
            Bind(coefficients, [u, w, bc]);
            Bind(scan, [u, bc, xz, w, result]);
        }
        catch { Dispose(); throw; }
    }

    private nint Buffer(int count)
    {
        nint mem = clCreateBuffer(context, 1, (nuint)count * 4, 0, out int error);
        Check(error);
        buffers.Add(mem);
        return mem;
    }

    private static void Bind(nint kernel, ReadOnlySpan<nint> args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            nint value = args[i];
            Check(clSetKernelArg(kernel, (uint)i, (nuint)sizeof(nint), &value));
        }
    }

    private void Run(nint kernel, nuint count) =>
        Check(clEnqueueNDRangeKernel(queue, kernel, 1, 0, &count, 0, 0, 0, 0));

    private static readonly string[] Keys =
        ["conv1d.weight", "conv1d.bias", "x_proj.weight", "dt_proj.weight", "dt_proj.bias", "A_log", "D"];

    internal void Run(ReuseWeights weights, string fw, string bw, int length, OpenVino.Tensor input, OpenVino.Tensor output)
    {
        int pos = 0;
        foreach (string path in new[] { fw, bw })
            foreach (string key in Keys)
            {
                var values = weights[path + key];
                values.CopyTo(parameters, pos);
                pos += values.Length;
            }
        Check(clSetKernelArg(causal, 3, sizeof(int), &length));
        Check(clSetKernelArg(scan, 5, sizeof(int), &length));
        fixed (float* ptr = parameters)
            Check(clEnqueueWriteBuffer(queue, w, 1, 0, (nuint)parameters.Length * 4, (nint)ptr, 0, 0, 0));
        Check(clEnqueueWriteBuffer(queue, xz, 0, 0, (nuint)input.Size, input.Data, 0, 0, 0));
        Run(causal, 2 * Points * 256);
        Run(coefficients, 2 * Points * 36);
        Run(scan, (nuint)(2 * Points / length * 256));
        Check(clEnqueueReadBuffer(queue, result, 1, 0, (nuint)output.Size, output.Data, 0, 0, 0));
    }

    public void Dispose()
    {
        if (queue != 0) clFinish(queue);
        foreach (var mem in buffers) clReleaseMemObject(mem);
        buffers.Clear();
        if (causal != 0) clReleaseKernel(causal);
        if (coefficients != 0) clReleaseKernel(coefficients);
        if (scan != 0) clReleaseKernel(scan);
        if (program != 0) clReleaseProgram(program);
        if (queue != 0) clReleaseCommandQueue(queue);
        if (context != 0) clReleaseContext(context);
        context = queue = program = causal = coefficients = scan = 0;
    }

    private static void Check(int status)
    {
        if (status != 0) throw new InferenceException($"RE-USE OpenCL 错误 {status}");
    }

    private const string Lib = "OpenCL.dll";
    [LibraryImport(Lib)] private static partial int clGetPlatformIDs(uint n, nint* p, out uint count);
    [LibraryImport(Lib)] private static partial int clGetDeviceIDs(nint p, ulong type, uint n, out nint device, out uint count);
    [LibraryImport(Lib)] private static partial nint clCreateContext(nint props, uint n, nint* gpu, nint cb, nint data, out int error);
    [LibraryImport(Lib)] private static partial nint clCreateCommandQueue(nint ctx, nint gpu, ulong props, out int error);
    [LibraryImport(Lib)] private static partial nint clCreateProgramWithSource(nint ctx, uint n, nint* sources, nint lengths, out int error);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial int clBuildProgram(nint program, uint n, nint* gpu, string options, nint cb, nint data);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial nint clCreateKernel(nint program, string name, out int error);
    [LibraryImport(Lib)] private static partial nint clCreateBuffer(nint ctx, ulong flags, nuint size, nint ptr, out int error);
    [LibraryImport(Lib)] private static partial int clSetKernelArg(nint kernel, uint index, nuint size, void* value);
    [LibraryImport(Lib)] private static partial int clEnqueueNDRangeKernel(nint queue, nint kernel, uint dim, nint offset, nuint* size, nint local, uint n, nint waits, nint evt);
    [LibraryImport(Lib)] private static partial int clEnqueueWriteBuffer(nint queue, nint mem, uint block, nuint offset, nuint size, nint ptr, uint n, nint waits, nint evt);
    [LibraryImport(Lib)] private static partial int clEnqueueReadBuffer(nint queue, nint mem, uint block, nuint offset, nuint size, nint ptr, uint n, nint waits, nint evt);
    [LibraryImport(Lib)] private static partial int clFinish(nint queue);
    [LibraryImport(Lib)] private static partial int clReleaseMemObject(nint mem);
    [LibraryImport(Lib)] private static partial int clReleaseKernel(nint kernel);
    [LibraryImport(Lib)] private static partial int clReleaseProgram(nint program);
    [LibraryImport(Lib)] private static partial int clReleaseCommandQueue(nint queue);
    [LibraryImport(Lib)] private static partial int clReleaseContext(nint ctx);
}
