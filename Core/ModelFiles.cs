using System.Security.Cryptography;

namespace TingNote.Core;

internal sealed class ModelFiles(string name, string repository, string revision,
    (string Name, long Length, string Hash)[] files)
{
    public bool Available(string path)
    {
        try
        {
            return files.All(f => new FileInfo(Path.Combine(path, f.Name)) is { Exists: true } file && file.Length == f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private string Missing => $"请选择包含 {string.Join("、", files.Select(f => f.Name))} 的 {name} 目录。";

    public void Verify(string path)
    {
        if (!Available(path)) throw new InvalidDataException(Missing);
        foreach (var item in files)
        {
            using var file = File.OpenRead(Path.Combine(path, item.Name));
            if (Convert.ToHexString(SHA256.HashData(file)) != item.Hash)
                throw new InvalidDataException($"{name} 文件校验失败，请重新安装 {item.Name}。");
        }
    }

    public async Task InstallAsync(string folder, string? source, IProgress<int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source != null && !Available(source)) throw new InvalidDataException(Missing);
        if (source != null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)),
            Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
        {
            Verify(source);
            return;
        }
        string staging = folder + "." + Guid.NewGuid().ToString("N");
        string next = Path.Combine(staging, "new"), old = Path.Combine(staging, "old");
        Directory.CreateDirectory(next);
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            long total = files.Sum(x => x.Length), done = 0;
            int last = -1;
            byte[] buffer = new byte[131072];
            foreach (var item in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(next, item.Name))!);
                await using Stream input = source is null
                    ? await client.GetStreamAsync($"{repository}/resolve/{revision}/{item.Name}", token).ConfigureAwait(false)
                    : File.OpenRead(Path.Combine(source, item.Name));
                await using var output = File.Create(Path.Combine(next, item.Name));
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (true)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    int n = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    if (output.Position + n > item.Length) throw new InvalidDataException($"{name} 文件大小异常。");
                    hash.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                    int percent = (int)((done += n) * 100 / total);
                    if (percent != last) progress?.Report(last = percent);
                }
                if (output.Length != item.Length || Convert.ToHexString(hash.GetHashAndReset()) != item.Hash)
                    throw new InvalidDataException($"{name} 文件校验失败 {item.Name}。");
            }
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(folder)) Directory.Move(folder, old);
            try { Directory.Move(next, folder); }
            catch
            {
                if (Directory.Exists(old)) Directory.Move(old, folder);
                throw;
            }
        }
        finally
        {
            if (!Directory.Exists(old) || Available(folder)) Directory.Delete(staging, recursive: true);
        }
    }
}
