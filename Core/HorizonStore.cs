using System.Security.Cryptography;

namespace TingNote.Core;

// Download only when requested in Settings. Pin graph and tokenizer as a
// pair: the graph's label order and the BPE template are part of our ABI.
public sealed class HorizonStore(string root)
{
    public const string Repository = "https://huggingface.co/Horizon-Labs/multilingual-zeroshot-small";
    private const string Revision = "414e20d3dcea7913b217342cb7913bfde65a6537";
    internal const string Graph = "onnx/model.onnx", Tokenizer = "tokenizer.json";
    private static readonly (string Name, long Length, string Hash)[] Files =
    [
        (Graph, 563101474, "D1301300FB05EAF164805CCCB846B9FE131637D9040E456BFC35E2BABDB34B4E"),
        (Tokenizer, 34363287, "AEBEE76D0312011B0D73B08A255D4D11D25C83E9639324870C7B916EA102E13E")
    ];
    public string Folder { get; } = Path.Combine(root, "Horizon-Small-v1.3");
    public string Cache { get; } = Path.Combine(root, "HorizonCache");

    public bool Installed => Available(Folder);
    public static bool Available(string path)
    {
        try
        {
            return Files.All(f => new FileInfo(Path.Combine(path, f.Name)) is { Exists: true } file && file.Length == f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    public static void Verify(string path)
    {
        if (!Available(path)) throw new InvalidDataException("请在设置中安装 Horizon Small，需包含 onnx/model.onnx 和 tokenizer.json。");
        foreach (var item in Files)
        {
            using var file = File.OpenRead(Path.Combine(path, item.Name));
            if (Convert.ToHexString(SHA256.HashData(file)) != item.Hash)
                throw new InvalidDataException($"Horizon 文件校验失败，请重新安装 {item.Name}。");
        }
    }

    public async Task InstallAsync(string? source, IProgress<int>? progress, CancellationToken token)
    {
        if (source != null && !Available(source))
            throw new InvalidDataException("请选择含 onnx/model.onnx 和 tokenizer.json 的 Horizon Small v1.3 目录。");
        if (source != null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)),
            Path.GetFullPath(Folder), StringComparison.OrdinalIgnoreCase))
        {
            Verify(source);
            return;
        }
        string staging = Path.Combine(root, ".horizon-" + Guid.NewGuid().ToString("N"));
        string next = Path.Combine(staging, "new"), old = Path.Combine(staging, "old");
        Directory.CreateDirectory(Path.Combine(next, "onnx"));
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            long total = Files.Sum(x => x.Length), done = 0;
            int last = -1;
            byte[] buffer = new byte[131072];
            foreach (var item in Files)
            {
                await using Stream input = source is null
                    ? await client.GetStreamAsync($"{Repository}/resolve/{Revision}/{item.Name}", token).ConfigureAwait(false)
                    : File.OpenRead(Path.Combine(source, item.Name));
                await using var output = File.Create(Path.Combine(next, item.Name));
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (true)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    int n = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    if (output.Position + n > item.Length) throw new InvalidDataException("Horizon 文件大小异常。");
                    hash.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                    int percent = (int)((done += n) * 100 / total);
                    if (percent != last) progress?.Report(last = percent);
                }
                if (output.Length != item.Length || Convert.ToHexString(hash.GetHashAndReset()) != item.Hash)
                    throw new InvalidDataException($"Horizon 文件校验失败 {item.Name}。");
            }
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(Folder)) Directory.Move(Folder, old);
            try { Directory.Move(next, Folder); }
            catch
            {
                if (Directory.Exists(old)) Directory.Move(old, Folder);
                throw;
            }
        }
        finally
        {
            if (!Directory.Exists(old) || Installed) Directory.Delete(staging, recursive: true);
        }
    }
}
