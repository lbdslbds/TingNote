namespace TingNote.Core;

public sealed class ReuseStore(string root)
{
    public const string Repository = "https://huggingface.co/nvidia/NVIDIA-NemotronLabs-RE-USE";
    internal const string Weights = "model.safetensors";
    private static readonly ModelFiles Files = new("NVIDIA NemotronLabs RE-USE", Repository,
        "31f82f2efad1095034492f236e8dac9239ba713b",
        [(Weights, 38592940, "06BADAF4029B297F97F7FE48D62990B48D5482608210DF577354E0D4E0ED70E1")]);
    public string Folder { get; } = Path.Combine(root, "NVIDIA-NemotronLabs-RE-USE");
    public string Cache { get; } = Path.Combine(root, "ReuseCache");
    public bool Installed => Files.Available(Folder);
    internal static void Verify(string path) => Files.Verify(path);
    public Task InstallAsync(string? source, IProgress<int>? progress, CancellationToken token) =>
        Files.InstallAsync(Folder, source, progress, token);
}
