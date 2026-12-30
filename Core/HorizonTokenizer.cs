using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TingNote.Core;

// The pinned mmBERT tokenizer uses Metaspace, byte fallback and ordered BPE
// merges. Newlines are added tokens: each following line gets its own prefix.
internal sealed class HorizonTokenizer
{
    private readonly Dictionary<string, int> vocab = new(256000, StringComparer.Ordinal);
    private readonly Dictionary<(int, int), (int Rank, int Id)> merges = new(580604);
    private readonly int[] bytes = new int[256];

    public HorizonTokenizer(string path)
    {
        var json = new Utf8JsonReader(File.ReadAllBytes(path));
        while (json.Read())
        {
            if (json.TokenType != JsonTokenType.PropertyName) continue;
            if (json.ValueTextEquals("vocab"u8))
            {
                json.Read();
                while (json.Read() && json.TokenType != JsonTokenType.EndObject)
                {
                    string word = json.GetString()!;
                    json.Read();
                    vocab.Add(word, json.GetInt32());
                }
            }
            else if (json.ValueTextEquals("merges"u8))
            {
                json.Read();
                int rank = 0;
                while (json.Read() && json.TokenType == JsonTokenType.StartArray)
                {
                    json.Read();
                    string a = json.GetString()!;
                    json.Read();
                    string b = json.GetString()!;
                    json.Read();
                    merges[(vocab[a], vocab[b])] = (rank++, vocab[a + b]);
                }
            }
        }
        for (int i = 0; i < bytes.Length; i++) bytes[i] = vocab[i == 9 ? "\t" : $"<0x{i:X2}>"];
    }

    public int[] Encode(string text)
    {
        var tokens = new List<int>();
        string normalized = text.Replace(' ', '▁');
        var lookup = vocab.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int i = 0; i < normalized.Length;)
        {
            int start = i;
            if (normalized[i] is '\n' or '\t')
            {
                while (i < normalized.Length && normalized[i] == normalized[start] && i - start < 31) i++;
                if (lookup.TryGetValue(normalized.AsSpan(start, i - start), out int id)) tokens.Add(id);
                else EncodePiece(normalized.AsSpan(start, i - start), false, tokens);
                continue;
            }
            bool prefix = (i == 0 || normalized[i - 1] is '\n' or '\t') && normalized[i] != '▁';
            i++;
            while (i < normalized.Length && normalized[i] is not ('▁' or '\n' or '\t')) i++;
            EncodePiece(normalized.AsSpan(start, i - start), prefix, tokens);
        }
        return tokens.ToArray();
    }

    private void EncodePiece(ReadOnlySpan<char> piece, bool prefix, List<int> tokens)
    {
        int first = tokens.Count;
        if (prefix) tokens.Add(vocab["▁"]);
        var lookup = vocab.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var rune in piece.EnumerateRunes())
        {
            int n = rune.Utf16SequenceLength;
            if (lookup.TryGetValue(piece[..n], out int id)) tokens.Add(id);
            else
            {
                int count = rune.EncodeToUtf8(utf8);
                for (int i = 0; i < count; i++) tokens.Add(bytes[utf8[i]]);
            }
            piece = piece[n..];
        }
        // Short ASR pieces: scanning left-to-right also breaks equal-rank ties.
        while (tokens.Count - first > 1)
        {
            int rank = int.MaxValue, best = -1, replacement = 0;
            var span = CollectionsMarshal.AsSpan(tokens);
            for (int i = first; i < span.Length - 1; i++)
                if (merges.TryGetValue((span[i], span[i + 1]), out var pair) && pair.Rank < rank)
                    (rank, best, replacement) = (pair.Rank, i, pair.Id);
            if (best < 0) break;
            tokens[best] = replacement;
            tokens.RemoveAt(best + 1);
        }
    }
}
