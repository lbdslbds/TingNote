using System.Diagnostics;
using System.Security.Cryptography;

namespace TingNote.Core;

public enum InferenceDevice { NPU, GPU, CPU }

public sealed record Acceleration(InferenceDevice Device, string Detail)
{
    public string Label => Device == InferenceDevice.CPU ? "CPU" : $"{Device} + CPU";
    public bool ModelValid { get; internal init; } = true;

    // The cached plan must never retain native models, sessions or tensors.
    public Acceleration? Backup { get; internal init; }
}

public sealed class ModelStore(string root)
{
    public const string Name = "sherpa-onnx-x-asr-480ms-streaming-zipformer-transducer-zh-en-punct-int8-2026-06-05";
    public const string Url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" + Name + ".tar.bz2";
    private const long Bytes = 133895136;
    private const string Digest = "FA5F63D618E5A01526E275A358BB7772E403F84808A4769FBA52CFFD8160BF74";
    private static readonly Dictionary<string, (long Length, string Hash)> Files = new()
    {
        ["encoder.int8.onnx"] = (155278641, "908596DCC137A73B95BE908CA55E88CAA1B3DBBE8027C171615F4B0609C5EB1E"),
        ["decoder.onnx"] = (11309084, "A1CBC9EAC2D5E3FB6617A218C67AD6DAAA7F4E0FD225F08B2C22AB0413C8C257"),
        ["joiner.int8.onnx"] = (2581422, "AEDB7FA697B2AB43F20499826FFF7C997EEA7D67DB77BE97769AEEEB726E63B3"),
        ["tokens.txt"] = (58806, "B818A60878B9AAE978CBB8AD594ACBD403D76D1AF2E31EF4197C84E2DBDBA27C")
    };
    public string Folder => Path.Combine(root, Name);
    public bool Installed => Available(Folder);
    public string Resolve(Preferences preferences) => string.IsNullOrWhiteSpace(preferences.ModelDirectory)
        ? Folder : preferences.ModelDirectory;

    private readonly object gate = new();
    private Task<Acceleration>? preparation;
    private string? preparing;

    // Coalesce requests for one directory and serialize cold cache creation.
    public Task<Acceleration> PrepareAsync(string directory, bool retry = false)
    {
        lock (gate)
        {
            if (preparation is { } active && string.Equals(preparing, directory, StringComparison.OrdinalIgnoreCase) &&
                (!retry || !active.IsCompleted || active.Result.Device != InferenceDevice.CPU)) return active;
            var previous = preparation;
            preparing = directory;
            return preparation = Task.Run(async () =>
            {
                if (previous is not null) await previous.ConfigureAwait(false);
                try { Verify(directory); }
                catch (Exception ex)
                {
                    return new Acceleration(InferenceDevice.CPU, ex.Message) { ModelValid = false };
                }
                return PrepareDevices(OpenVino.HasDiskCache, OpenVino.Probe, device =>
                {
                    // A first install may need both encoders compiled. Close one
                    // completely before starting the other, even on self-test failure.
                    using var check = new DeviceWorker(directory, device, _ => { }, 0);
                });
            });
        }
    }

    internal static Acceleration PrepareDevices(Func<InferenceDevice, bool> cached,
        Action<InferenceDevice> probe, Action<InferenceDevice> compile)
    {
        string? Prepare(InferenceDevice device, bool backup)
        {
            try
            {
                if (!cached(device)) compile(device);
                else if (!backup) probe(device);
                return null;
            }
            catch (Exception ex) { return $"{device} 不可用。{ex.Message} "; }
        }

        var npuError = Prepare(InferenceDevice.NPU, backup: false);
        var gpuError = Prepare(InferenceDevice.GPU, backup: npuError is null);
        var fallback = gpuError is null
            ? new Acceleration(InferenceDevice.GPU, "GPU 编码，CPU 解码。" + npuError)
            : new Acceleration(InferenceDevice.CPU, $"使用 CPU 转写。{npuError}{gpuError}");
        return npuError is null
            ? new Acceleration(InferenceDevice.NPU, "NPU 编码，CPU 解码。") { Backup = fallback }
            : fallback;
    }

    public static bool Available(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) return false;
        return Files.All(f => new FileInfo(Path.Combine(folder, f.Key)) is { Exists: true } file && file.Length == f.Value.Length);
    }

    public static void Verify(string folder)
    {
        foreach (var (name, expected) in Files)
        {
            using var file = File.OpenRead(Path.Combine(folder, name));
            if (file.Length != expected.Length || Convert.ToHexString(SHA256.HashData(file)) != expected.Hash)
                throw new InvalidDataException($"模型文件 {name} 已损坏，请在设置中重新下载。");
        }
    }

    public async Task InstallAsync(IProgress<int>? progress, CancellationToken token, string? localArchive = null)
    {
        Directory.CreateDirectory(root);
        string staging = Directory.CreateDirectory(Path.Combine(root, $".install-{Guid.NewGuid():N}")).FullName;
        string archive = localArchive ?? Path.Combine(staging, "asr.tar.bz2");
        try
        {
            if (localArchive is null) await DownloadAsync(archive, progress, token).ConfigureAwait(false);
            await using (var input = File.OpenRead(archive))
            {
                if (input.Length != Bytes || Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)) != Digest)
                    throw new InvalidDataException("压缩包校验失败，请下载指定的 480 ms INT8 标点版。");
            }
            progress?.Report(96);
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = staging,
                ArgumentList = { "-xf", Path.GetFullPath(archive) }
            };
            using var process = Process.Start(info) ?? throw new IOException("无法启动 Windows tar。");
            using (token.Register(() => { try { process.Kill(); } catch (InvalidOperationException) { } }))
                await process.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException("解压失败，请检查磁盘剩余空间。");
            string extracted = Path.Combine(staging, Name);
            // Some upstream releases encode export epochs in the filenames.
            foreach (string file in Files.Keys.Where(f => f.EndsWith(".onnx")))
            {
                string target = Path.Combine(extracted, file);
                if (!File.Exists(target))
                    File.Move(Directory.EnumerateFiles(extracted, file.Split('.')[0] + "*.onnx").Single(), target);
            }
            Verify(extracted);
            token.ThrowIfCancellationRequested();
            string old = Path.Combine(staging, "previous");
            if (Directory.Exists(Folder)) Directory.Move(Folder, old);
            try { Directory.Move(extracted, Folder); }
            catch
            {
                if (Directory.Exists(old)) Directory.Move(old, Folder);
                throw;
            }
            _ = PrepareAsync(Folder, retry: true);
            progress?.Report(100);
        }
        finally
        {
            if (Directory.Exists(staging) && (!Directory.Exists(Path.Combine(staging, "previous")) || Installed))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static async Task DownloadAsync(string path, IProgress<int>? progress, CancellationToken token)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TingNote/1.0");
        using var response = await client.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = File.Create(path);
        byte[] data = new byte[131072];
        int last = -1;
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            int n = await input.ReadAsync(data, timeout.Token).ConfigureAwait(false);
            if (n == 0) break;
            if (output.Position + n > Bytes) throw new InvalidDataException("下载大小与预期不符。");
            await output.WriteAsync(data.AsMemory(0, n), token).ConfigureAwait(false);
            int percent = (int)(95 * output.Position / Bytes);
            if (percent != last) progress?.Report(last = percent);
        }
    }
}
