namespace TingNote.Core;

// Download only when requested in Settings. Pin graph and tokenizer as a
// pair: the graph's label order and the BPE template are part of our ABI.
public sealed class HorizonStore(string root)
{
    public const string Repository = "https://huggingface.co/Horizon-Labs/multilingual-zeroshot-small";
    private const string Revision = "414e20d3dcea7913b217342cb7913bfde65a6537";
    internal const string Graph = "onnx/model.onnx", Tokenizer = "tokenizer.json";
    private static readonly ModelFiles Files = new("Horizon Small v1.3", Repository, Revision,
    [
        (Graph, 563101474, "D1301300FB05EAF164805CCCB846B9FE131637D9040E456BFC35E2BABDB34B4E"),
        (Tokenizer, 34363287, "AEBEE76D0312011B0D73B08A255D4D11D25C83E9639324870C7B916EA102E13E")
    ]);
    public string Folder { get; } = Path.Combine(root, "Horizon-Small-v1.3");
    public string Cache { get; } = Path.Combine(root, "HorizonCache");

    public bool Installed => Available(Folder);
    public static bool Available(string path) => Files.Available(path);
    public static void Verify(string path) => Files.Verify(path);
    public Task InstallAsync(string? source, IProgress<int>? progress, CancellationToken token) =>
        Files.InstallAsync(Folder, source, progress, token);
}
