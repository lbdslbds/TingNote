namespace TingNote.Core;

public static class GroupTags
{
    public const uint Ungrouped = 0xE43C55;
    public static readonly (uint Color, string Name)[] Palette =
    [
        (0x3478E5, "蓝色"), (0x0D9779, "青绿"), (0x8854D6, "紫色"), (0xE47B1F, "橙色"),
        (0xD33878, "玫红"), (0x008BAE, "湖蓝"), (0x689330, "草绿"), (0xAC5C43, "棕色"),
        (0xCA930B, "金色"), (0x5861CA, "靛蓝"), (0x64748B, "灰蓝"), (0xC72B35, "红色")
    ];

    // Older libraries stored only names. Keep assigned colors stable when groups are added or removed.
    public static Preferences Normalize(Preferences value, IEnumerable<Note> notes)
    {
        var names = value.Groups.Concat(notes.Select(n => n.Group))
            .Where(g => !string.IsNullOrWhiteSpace(g)).Distinct().ToList();
        var colors = value.GroupColors.Where(p => names.Contains(p.Key) && p.Value <= 0xFFFFFF)
            .ToDictionary();
        foreach (string name in names)
        {
            if (colors.ContainsKey(name)) continue;
            var color = Palette.FirstOrDefault(p => !colors.ContainsValue(p.Color)).Color;
            // Keep assigning distinct colors beyond the set of presets.
            if (color == 0)
            {
                color = 0x4050A0;
                while (colors.ContainsValue(color)) color = (color + 0x61C887) & 0xFFFFFF;
            }
            colors[name] = color;
        }
        return value with { Groups = names, GroupColors = colors };
    }

    public static void Choose(Dictionary<string, uint> colors, string name, uint color)
    {
        var owner = colors.FirstOrDefault(pair => pair.Value == color).Key;
        if (owner is not null) colors[owner] = colors[name];
        colors[name] = color;
    }

    public static Preferences Add(Preferences value, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name is "全部录音" or "未分组" ||
            value.Groups.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("请输入不重复的分组名称。");
        return Normalize(value with { Groups = [.. value.Groups, name] }, []);
    }
}
