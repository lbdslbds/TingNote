using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TingNote.Core;

public enum AppTheme { System, Light, Dark }

public sealed record Preferences
{
    public AppTheme Theme { get; init; }
    public List<string> Groups { get; init; } = [];
    public Dictionary<string, uint> GroupColors { get; init; } = [];
    public string MicrophoneId { get; init; } = "";
    public bool NoiseReduction { get; init; }
    public string ModelDirectory { get; init; } = "";
    public string Keywords { get; init; } = "";
    public bool Notify { get; init; } = true;
    public bool Review { get; init; }
    public string Endpoint { get; init; } = "https://api.deepseek.com";
    public string Model { get; init; } = "deepseek-flash";
    public string ProtectedKey { get; init; } = "";
    public int Threshold { get; init; } = 75;
    public bool ShowTranscriptScores { get; init; }
    [JsonIgnore] public int TranscriptThreshold => ShowTranscriptScores ? Threshold : 0;
    public int EventThreshold { get; init; } = 75;
    public int ContextSeconds { get; init; } = 40;
    [JsonIgnore] public int ContextWindow => Math.Clamp(ContextSeconds, 0, 120);

    public Preferences WithKey(string key) => this with
    {
        ProtectedKey = string.IsNullOrWhiteSpace(key) ? "" : Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null, DataProtectionScope.CurrentUser))
    };

    public string GetKey()
    {
        if (ProtectedKey.Length == 0) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(ProtectedKey), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return ""; }
    }
}

public sealed record Segment(double Time, string Text, double? Confidence)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActivityScores? Activities { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EventScore? ReviewedEvent { get; init; }
}
public sealed record Alert(double Time, string Label, bool Reviewed, int? EventConfidence = null);
internal sealed record RecordingUpdate(double Seconds, Segment? Sentence, Alert? Alert,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ReplaceIndex = null);
public sealed class Note
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset Started { get; init; } = DateTimeOffset.Now;
    public string Title { get; set; } = DateTime.Now.ToString("M月d日 HH:mm") + " 的录音";
    public string Group { get; set; } = "";
    public double Seconds { get; set; }
    public List<Segment> Segments { get; set; } = [];
    public List<Alert> Alerts { get; set; } = [];
    public string Summary { get; set; } = "";

    public string Transcript() => string.Join(Environment.NewLine, Segments.Select(x => $"[{Clock(x.Time)}] {x.Text}"));
    public static string Clock(double seconds) => TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss");
}

[JsonSerializable(typeof(Preferences))]
[JsonSerializable(typeof(Note))]
[JsonSerializable(typeof(RecordingUpdate))]
internal partial class StorageJson : JsonSerializerContext;

public sealed class Library
{
    public string Root { get; }
    public string Models => Path.Combine(Root, "Models");
    public HorizonStore Horizon => new(Models);
    public ReuseStore Reuse => new(Models);
    public string Recordings => Path.Combine(Root, "Recordings");
    public string Audio(Note note) => Path.Combine(Recordings, $"{note.Id:N}.wav");
    private string SettingsFile => Path.Combine(Root, "settings.json");
    private string Metadata(Note note) => Path.ChangeExtension(Audio(note), ".json");
    private string Journal(Note note) => Path.ChangeExtension(Audio(note), ".jsonl");
    public int Skipped { get; private set; }

    public Library(string? root = null)
    {
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TingNote");
        Directory.CreateDirectory(Recordings);
    }

    public Preferences LoadPreferences() => File.Exists(SettingsFile)
        ? JsonSerializer.Deserialize(File.ReadAllBytes(SettingsFile), StorageJson.Default.Preferences) ?? new()
        : new();

    public List<Note> LoadNotes()
    {
        List<Note> notes = [];
        Skipped = 0;
        foreach (var path in Directory.EnumerateFiles(Recordings, "*.json"))
        {
            try
            {
                using var file = File.OpenRead(path);
                var note = JsonSerializer.Deserialize(file, StorageJson.Default.Note);
                if (note is not null && string.Equals(Metadata(note), path, StringComparison.OrdinalIgnoreCase))
                {
                    // The initial snapshot is empty. A completed snapshot wins
                    // if the process exited between the atomic move and cleanup.
                    if (note is { Seconds: 0, Segments.Count: 0, Alerts.Count: 0 }) Recover(note);
                    notes.Add(note);
                }
                else Skipped++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { Skipped++; }
        }
        return notes.OrderByDescending(n => n.Started).ToList();
    }

    public void Save(Preferences value) => Write(SettingsFile, stream => JsonSerializer.Serialize(stream, value, StorageJson.Default.Preferences));

    public void Save(Note note)
    {
        Write(Metadata(note), stream => JsonSerializer.Serialize(stream, note, StorageJson.Default.Note));
        try { File.Delete(Journal(note)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Snapshot is already durable. */ }
    }

    public void Append(Note note, Segment? part = null, Alert? alert = null, int? replaceIndex = null)
    {
        var update = new RecordingUpdate(note.Seconds, part, alert, replaceIndex);
        File.AppendAllText(Journal(note), JsonSerializer.Serialize(update, StorageJson.Default.RecordingUpdate) + "\n");
    }

    private void Recover(Note note)
    {
        var path = Journal(note);
        if (!File.Exists(path)) return;
        foreach (string line in File.ReadLines(path))
        {
            RecordingUpdate? update;
            try { update = JsonSerializer.Deserialize(line, StorageJson.Default.RecordingUpdate); }
            catch (JsonException) { continue; } // Power loss during the last append.
            if (update is null) continue;
            if (update.Sentence is { } part)
            {
                if (update.ReplaceIndex is not int index) note.Segments.Add(part);
                else if (index >= 0 && index < note.Segments.Count &&
                    note.Segments[index].Time == part.Time && note.Segments[index].Text == part.Text)
                    note.Segments[index] = part;
            }
            if (update.Alert is not null) note.Alerts.Add(update.Alert);
            note.Seconds = Math.Max(note.Seconds, update.Seconds);
        }
    }

    public void Edit(Note note, string title, string group)
    {
        title = title.Trim();
        if (title.Length == 0) throw new ArgumentException("录音标题不能为空。");
        var old = (note.Title, note.Group);
        (note.Title, note.Group) = (title, group);
        try { Save(note); }
        catch { (note.Title, note.Group) = old; throw; }
    }

    public void SaveGroups(Preferences next, IReadOnlyList<Note> notes)
    {
        var affected = notes.Where(n => n.Group.Length > 0 && !next.Groups.Contains(n.Group))
            .Select(n => (Note: n, Group: n.Group)).ToArray();
        try
        {
            foreach (var entry in affected) Edit(entry.Note, entry.Note.Title, "");
            Save(next);
        }
        catch
        {
            foreach (var entry in affected)
            {
                if (entry.Note.Group.Length != 0) continue;
                try { Edit(entry.Note, entry.Note.Title, entry.Group); }
                catch (Exception) { /* Mirror the last successful write if the disk remains unavailable. */ }
            }
            throw;
        }
    }

    private static void Write(string file, Action<Stream> serialize)
    {
        string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(tmp)) serialize(stream);
            File.Move(tmp, file, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public void Delete(Note note)
    {
        File.Delete(Audio(note));
        File.Delete(Journal(note));
        File.Delete(Metadata(note));
    }
}
