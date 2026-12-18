using System.Globalization;

namespace EchoGarage.Core.Models;

/// <summary>标签编辑页可修改的字段 key（与 UI 一一对应）。</summary>
public static class TagFieldKeys
{
    public const string Title = "title";
    public const string Artist = "artist";
    public const string Album = "album";
    public const string AlbumArtist = "albumArtist";
    public const string Composer = "composer";
    public const string Genre = "genre";
    public const string Year = "year";
    public const string TrackNumber = "track";
    public const string DiscNumber = "disc";
    public const string Comment = "comment";
    public const string Bpm = "bpm";
}

/// <summary>
/// 多文件标签编辑的结果：<see cref="Fields"/> 只包含被用户修改过的字段，
/// 未修改字段在保存时保持每个文件自己的原值；封面改动单独标记，统一应用到所有选中文件。
/// </summary>
public sealed class TagBatchEdit
{
    public Dictionary<string, string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool CoverChanged { get; set; }

    public byte[]? NewCoverBytes { get; set; }

    public string? NewCoverMime { get; set; }

    public bool RemoveCover { get; set; }

    /// <summary>额外标签改动：值为空表示删除；未列出的额外标签保持原值。</summary>
    public List<AudioTagChange> AdditionalTagChanges { get; } = [];
}

public static class TagBatchEditor
{
    /// <summary>取一个文件的各字段文本值（0 表示空，供 UI 比较多值与规范化规则读取）。</summary>
    public static IReadOnlyDictionary<string, string> GetFieldValues(AudioTagData tag) =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TagFieldKeys.Title] = tag.Title,
            [TagFieldKeys.Artist] = tag.Artist,
            [TagFieldKeys.Album] = tag.Album,
            [TagFieldKeys.AlbumArtist] = tag.AlbumArtist,
            [TagFieldKeys.Composer] = tag.Composer,
            [TagFieldKeys.Genre] = tag.Genre,
            [TagFieldKeys.Year] = !string.IsNullOrWhiteSpace(tag.YearText)
                ? tag.YearText.Trim()
                : tag.Year is > 0 ? tag.Year.Value.ToString(CultureInfo.InvariantCulture) : string.Empty,
            [TagFieldKeys.TrackNumber] = tag.TrackNumber > 0 ? tag.TrackNumber.ToString(CultureInfo.InvariantCulture) : string.Empty,
            [TagFieldKeys.DiscNumber] = tag.DiscNumber > 0 ? tag.DiscNumber.ToString(CultureInfo.InvariantCulture) : string.Empty,
            [TagFieldKeys.Comment] = tag.Comment,
            [TagFieldKeys.Bpm] = Services.BpmFormatter.FormatInput(tag.Bpm)
        };

    /// <summary>
    /// 以文件当前标签为底稿生成写回模型：只覆盖被修改字段与封面，
    /// 其余字段沿用该文件自己的当前值，避免批量编辑把未修改字段清空。
    /// </summary>
    public static TagEditModel CreateEdit(AudioTagData source, TagBatchEdit edit)
    {
        var model = new TagEditModel
        {
            Title = source.Title,
            Artist = source.Artist,
            Album = source.Album,
            AlbumArtist = source.AlbumArtist,
            Composer = source.Composer,
            Genre = source.Genre,
            Comment = source.Comment,
            Year = source.Year ?? 0,
            YearText = source.YearText,
            YearChanged = false,
            TrackNumber = source.TrackNumber,
            DiscNumber = source.DiscNumber,
            Bpm = source.Bpm,
            BpmChanged = false
        };

        if (edit.Fields.TryGetValue(TagFieldKeys.Title, out var title)) model.Title = title;
        if (edit.Fields.TryGetValue(TagFieldKeys.Artist, out var artist)) model.Artist = artist;
        if (edit.Fields.TryGetValue(TagFieldKeys.Album, out var album)) model.Album = album;
        if (edit.Fields.TryGetValue(TagFieldKeys.AlbumArtist, out var albumArtist)) model.AlbumArtist = albumArtist;
        if (edit.Fields.TryGetValue(TagFieldKeys.Composer, out var composer)) model.Composer = composer;
        if (edit.Fields.TryGetValue(TagFieldKeys.Genre, out var genre)) model.Genre = genre;
        if (edit.Fields.TryGetValue(TagFieldKeys.Comment, out var comment)) model.Comment = comment;
        if (edit.Fields.TryGetValue(TagFieldKeys.Year, out var year))
        {
            // 用户编辑或规范化了年份字段：值可能是纯年份，也可能包含月/日（如 "2023-05-12"）。
            // 从年份或日期前缀提取 4 位年份写入 Year 供列表/排序使用，原始文本交给 YearText 写回文件；
            // "0" 与空白均按清空处理，避免把字面量 "0" 写回 DATE/TDRC。
            var trimmedYear = year.Trim();
            model.YearChanged = true;
            model.Year = ParseYearNumber(trimmedYear);
            model.YearText = trimmedYear == "0" ? string.Empty : trimmedYear;
        }
        if (edit.Fields.TryGetValue(TagFieldKeys.TrackNumber, out var track)) model.TrackNumber = ParseInt(track);
        if (edit.Fields.TryGetValue(TagFieldKeys.DiscNumber, out var disc)) model.DiscNumber = ParseInt(disc);
        if (edit.Fields.TryGetValue(TagFieldKeys.Bpm, out var bpmText))
        {
            model.BpmChanged = true;
            model.Bpm = Services.BpmFormatter.TryParse(bpmText, out var parsedBpm) ? parsedBpm : null;
        }

        if (edit.CoverChanged)
        {
            model.NewCoverBytes = edit.RemoveCover ? null : edit.NewCoverBytes;
            model.NewCoverMime = edit.RemoveCover ? null : edit.NewCoverMime;
            model.RemoveCover = edit.RemoveCover;
        }

        model.AdditionalTagChanges.AddRange(edit.AdditionalTagChanges);

        return model;
    }

    private static int ParseInt(string text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : 0;

    private static int ParseYearNumber(string trimmed)
    {
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact))
        {
            return exact > 0 ? exact : 0;
        }

        if (trimmed.Length >= 4 &&
            char.IsAsciiDigit(trimmed[0]) &&
            char.IsAsciiDigit(trimmed[1]) &&
            char.IsAsciiDigit(trimmed[2]) &&
            char.IsAsciiDigit(trimmed[3]) &&
            (trimmed.Length == 4 || !char.IsAsciiDigit(trimmed[4])) &&
            int.TryParse(trimmed.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var leading) &&
            leading > 0)
        {
            return leading;
        }

        return 0;
    }
}
