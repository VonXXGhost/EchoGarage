using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

public enum ColumnKind
{
    Text,
    Cover,
    Status,
    Index,
    Duration,
    FileSize,
    Date
}

/// <summary>
/// One playlist column. <paramref name="SortProperty"/> is the name of the row property used
/// for sorting (for example <c>DurationSort</c> for the duration column). The layout JSON
/// stores that property name in <see cref="PlaylistViewLayout.SortColumn"/>, so this mapping is
/// the single source of truth for both the grid/list column headers and layout normalization.
/// </summary>
public sealed record ColumnDescriptor(
    string Key,
    string Header,
    double DefaultWidth,
    double MinWidth,
    ColumnKind Kind,
    bool Sortable = true,
    string? SortProperty = null);

public static class ColumnCatalog
{
    public static readonly IReadOnlyList<ColumnDescriptor> All =
    [
        new("cover", "封面", 48, 40, ColumnKind.Cover, false),
        new("status", "状态", 46, 42, ColumnKind.Status, false),
        // index is not sortable by clicking the header, but "default order" sorting (RowNumber)
        // can still be saved from the columns dialog, so it carries a sort property.
        // 碟片号.音轨号（如 1.01）比原来的纯音轨号更长，给默认/最小宽度留出空间。
        new("index", "#", 56, 50, ColumnKind.Index, false, PlaylistSortPolicy.DefaultOrder),
        new("title", "标题", 260, 120, ColumnKind.Text, SortProperty: "Title"),
        new("artist", "艺术家", 160, 90, ColumnKind.Text, SortProperty: "Artist"),
        new("album", "专辑", 170, 90, ColumnKind.Text, SortProperty: PlaylistSortPolicy.Album),
        new("albumArtist", "专辑艺术家", 150, 90, ColumnKind.Text, SortProperty: PlaylistSortPolicy.AlbumArtist),
        new("trackNumber", "音轨", 54, 44, ColumnKind.Text, SortProperty: "TrackNumberSort"),
        new("discNumber", "碟号", 50, 42, ColumnKind.Text, SortProperty: "DiscNumberSort"),
        new("year", "年份", 56, 48, ColumnKind.Text, SortProperty: "YearSort"),
        // Genre / comment are display-only columns: they stay in the catalog (and can be shown),
        // but they are no longer offered as sort methods, so they intentionally have no
        // SortProperty and are not header-sortable.
        new("genre", "流派", 110, 60, ColumnKind.Text, Sortable: false),
        new("duration", "时间", 62, 54, ColumnKind.Duration, SortProperty: "DurationSort"),
        new("bitrate", "比特率", 72, 60, ColumnKind.Text, SortProperty: "BitrateSort"),
        new("sampleRate", "采样率", 72, 60, ColumnKind.Text, SortProperty: "SampleRateSort"),
        new("codec", "格式", 62, 48, ColumnKind.Text, SortProperty: "Codec"),
        new("addedAt", "添加时间", 100, 80, ColumnKind.Date, SortProperty: "AddedSort"),
        new("modifiedAt", "文件修改时间", 112, 84, ColumnKind.Date, SortProperty: "ModifiedSort"),
        new("fileSize", "大小", 72, 60, ColumnKind.FileSize, SortProperty: "FileSizeSort"),
        new("path", "文件路径", 320, 120, ColumnKind.Text, SortProperty: "PathText"),
        new("comment", "备注", 160, 80, ColumnKind.Text, Sortable: false)
    ];

    private static readonly Dictionary<string, ColumnDescriptor> ByKey =
        All.ToDictionary(c => c.Key, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, ColumnDescriptor> BySortProperty =
        All.Where(c => !string.IsNullOrWhiteSpace(c.SortProperty))
            .ToDictionary(c => c.SortProperty!, StringComparer.OrdinalIgnoreCase);

    public static ColumnDescriptor? Find(string key) =>
        ByKey.TryGetValue(key, out var descriptor) ? descriptor : null;

    /// <summary>Finds the column whose row property is used for sorting with this sort property.</summary>
    public static ColumnDescriptor? FindBySortProperty(string? sortProperty) =>
        !string.IsNullOrWhiteSpace(sortProperty) && BySortProperty.TryGetValue(sortProperty, out var descriptor)
            ? descriptor
            : null;

    public static string HeaderFor(string key) => Find(key)?.Header ?? key;

    /// <summary>One entry of the "sort by" picker. <see cref="Property"/> is null for the default row order.</summary>
    public sealed record SortOption(string Label, string? Property)
    {
        // UIA / screen readers surface the item's ToString as its name; the label is the
        // user-visible text and is what the picker reads out.
        public override string ToString() => Label;
    }

    /// <summary>
    /// Sort choices offered by the column/layout dialog: the default order followed by every
    /// sortable column in catalog order. Columns marked <see cref="ColumnDescriptor.Sortable"/>
    /// false (for example genre and comment) or without a sort property never appear here.
    /// </summary>
    public static IReadOnlyList<SortOption> SortOptions { get; } = BuildSortOptions();

    private static SortOption[] BuildSortOptions() =>
    [
        new("（默认顺序）", null),
        .. All.Where(c => c is { Sortable: true, SortProperty: not null })
            .Select(c => new SortOption(c.Header, c.SortProperty))
    ];

    public static PlaylistViewLayout CreateDefault() => CreateDefaultGrouped();

    /// <summary>
    /// Built-in default grouped layout ("默认分组"): groups by album artist, hides the album column
    /// (already shown in the group header), pins duration to the right edge, and shows secondary
    /// metadata under title / artist / duration.
    /// </summary>
    public static PlaylistViewLayout CreateDefaultGrouped()
    {
        var layout = CreateLayout(ViewLayoutFactory.DefaultGroupedPresetName,
        [
            "cover", "status", "index", "title", "artist", "duration"
        ]);
        layout.SortColumn = PlaylistSortPolicy.AlbumArtist;
        layout.SortDescending = false;
        layout.GroupCoverSize = PlaylistViewLayout.DefaultGroupCoverSize;
        layout.GroupSortByDiscTrack = true;
        layout.ShowSecondaryInfo = true;

        foreach (var column in layout.Columns)
        {
            switch (column.Key)
            {
                case "title":
                    column.Width = 425;
                    column.SecondaryFormat = "{genre}";
                    break;
                case "artist":
                    column.Width = 160;
                    column.SecondaryFormat = "{composer}";
                    break;
                case "duration":
                    column.Width = 89;
                    column.Pin = ColumnPin.Right;
                    column.SecondaryFormat = "{bitrate}/{sampleRate}";
                    break;
            }
        }

        return layout;
    }

    public static PlaylistViewLayout CreateStandard() => CreateLayout("标准",
    [
        "cover", "status", "index", "title", "artist", "album", "duration"
    ]);

    public static PlaylistViewLayout CreateLayout(string presetName, IEnumerable<string> visibleKeys)
    {
        var visible = visibleKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new PlaylistViewLayout
        {
            PresetName = presetName,
            Columns = All.Select(c => new PlaylistColumn
            {
                Key = c.Key,
                Width = c.DefaultWidth,
                Visible = visible.Contains(c.Key)
            }).ToList()
        };
    }
}
