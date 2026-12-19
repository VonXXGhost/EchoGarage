using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EchoGarage.App.Services;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly DispatcherTimer _filterTimer;

    /// <summary>
    /// True while <see cref="Tracks"/> itself is in the requested display order because a source
    /// switch pre-sorted the rows on a background thread. The views must not sort again in that
    /// case (see <see cref="TrackRowSorter"/>).
    /// </summary>
    private bool _viewUsesCollectionOrder;

    // Bumped whenever Tracks is replaced wholesale. The grouped-rebuild signature includes it so a
    // source switch always rebuilds the row cells even when the layout itself did not change.
    private int _tracksVersion;

    /// <summary>Signature of every input <see cref="RebuildGroupedView"/> derives from.</summary>
    private string? _groupedRebuildSignature;

    /// <summary>Shared secondary-format table; rows keep their texts valid while the reference is stable.</summary>
    private IReadOnlyDictionary<string, string?> _secondaryFormats = TrackRowViewModel.EmptySecondaryFormats;
    private string _secondaryFormatsSignature = string.Empty;

    /// <summary>Field restrictions from the advanced search dialog; null while using the inline search.</summary>
    private IReadOnlyList<SearchField>? _advancedFields;
    private SearchFieldMode _advancedMode = SearchFieldMode.Any;

    /// <summary>True while the advanced search dialog writes the keyword into <see cref="FilterText"/>.</summary>
    private bool _applyingAdvancedSearch;

    /// <summary>Header cells for the left-anchored part of the grouped list.</summary>
    public ObservableCollection<GroupedColumnHeaderViewModel> GroupedLeftColumns { get; } = [];
    /// <summary>Header cells pinned to the right edge of the grouped list.</summary>
    public ObservableCollection<GroupedColumnHeaderViewModel> GroupedRightColumns { get; } = [];
    public ObservableCollection<ColumnPreset> Presets { get; }

    [ObservableProperty]
    private PlaylistViewLayout _currentLayout = ViewLayoutFactory.CreateDefault();

    /// <summary>Album cover size used by the grouped header; the cover column resizes it.</summary>
    [ObservableProperty]
    private double _groupCoverSize = PlaylistViewLayout.DefaultGroupCoverSize;

    /// <summary>Width of the cover gutter in the grouped list (cover + 8px margins).</summary>
    public double GroupCoverColumnWidth => GroupCoverSize + 16;

    partial void OnGroupCoverSizeChanged(double value)
    {
        OnPropertyChanged(nameof(GroupCoverColumnWidth));
        _host.Logger.Debug($"Group cover size: {value:F1}");
    }

    partial void OnCurrentLayoutChanged(PlaylistViewLayout value)
    {
        GroupCoverSize = value.GroupCoverSize;
        OnPropertyChanged(nameof(IsGroupedViewActive));
        _host.Logger.Debug($"Layout changed: groupCoverSize={value.GroupCoverSize:F1}, " +
                           $"coverWidth={value.Columns.FirstOrDefault(c => c.Key == "cover")?.Width:F1}");
        RebuildGroupedView();
    }

    [ObservableProperty]
    private bool _groupByAlbum = true;

    /// <summary>
    /// True when the album-grouped list is actually shown. Grouping only makes sense for
    /// an album-oriented sort; any other sort order must stay a faithful flat list
    /// instead of merging songs whose albums are not contiguous.
    /// </summary>
    public bool IsGroupedViewActive =>
        GroupByAlbum && PlaylistSortPolicy.SupportsAlbumGrouping(CurrentLayout.SortColumn);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterActive))]
    [NotifyPropertyChangedFor(nameof(EmptyListTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyListHint))]
    private string _filterText = string.Empty;

    /// <summary>True when a search query is narrowing the current list.</summary>
    public bool IsFilterActive => !string.IsNullOrWhiteSpace(FilterText);

    public string EmptyListTitle => IsFilterActive ? "没有匹配的歌曲" : "这里还没有歌曲";

    public string EmptyListHint => IsFilterActive
        ? "换个关键词，或使用高级搜索；按 Esc 清空。"
        : "把音频文件或文件夹拖到窗口，或使用“添加文件 / 添加媒体库文件夹”。";

    /// <summary>
    /// The current list has at least one visible row. Search filtering redefines this so the
    /// empty-state overlay also appears when the query matches nothing.
    /// </summary>
    [ObservableProperty]
    private bool _hasTracks;

    partial void OnFilterTextChanged(string value)
    {
        if (_applyingAdvancedSearch)
        {
            // The advanced search dialog wrote the keyword; keep its field restrictions.
            return;
        }

        // Typing in the inline search box always falls back to the default fields.
        _advancedFields = null;
        _advancedMode = SearchFieldMode.Any;

        // Debounce: only the last keystroke within the interval triggers a refresh.
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    [RelayCommand]
    private void ClearFilter()
    {
        _advancedFields = null;
        _advancedMode = SearchFieldMode.Any;

        if (!string.IsNullOrEmpty(FilterText))
        {
            _applyingAdvancedSearch = true;
            try
            {
                FilterText = string.Empty;
            }
            finally
            {
                _applyingAdvancedSearch = false;
            }
        }

        _filterTimer.Stop();
        ApplyFilter();
    }

    /// <summary>
    /// The advanced search currently narrowing the list, or null when the inline search box
    /// is in charge. Used to pre-fill the dialog when it is opened again.
    /// </summary>
    public SearchQuery? CurrentAdvancedSearch => _advancedFields is null
        ? null
        : new SearchQuery(FilterText, _advancedFields, _advancedMode);

    [RelayCommand]
    private void OpenAdvancedSearch()
    {
        var result = _dialogs.ShowAdvancedSearch(CurrentAdvancedSearch);
        if (result is not null)
        {
            ApplyAdvancedSearch(result);
        }
    }

    /// <summary>Applies an advanced search; an empty query clears the filter.</summary>
    public void ApplyAdvancedSearch(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.IsEmpty)
        {
            _advancedFields = null;
            _advancedMode = SearchFieldMode.Any;
            _applyingAdvancedSearch = true;
            try
            {
                FilterText = string.Empty;
            }
            finally
            {
                _applyingAdvancedSearch = false;
            }

            _filterTimer.Stop();
            ApplyFilter();
            return;
        }

        _advancedFields = query.Fields.ToArray();
        _advancedMode = query.Mode;
        _applyingAdvancedSearch = true;
        try
        {
            FilterText = query.Text.Trim();
        }
        finally
        {
            _applyingAdvancedSearch = false;
        }

        _filterTimer.Stop();
        ApplyFilter();
    }

    private void OnFilterTimerTick(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _filterTimer.Stop();
        ApplyFilter();
    }

    /// <summary>
    /// Applies the current query to both list views as a view filter. The underlying
    /// <see cref="Tracks"/> collection stays complete so row state (covers, selection,
    /// playing indicator) survives search changes.
    /// </summary>
    private void ApplyFilter(bool rebuildNowPlaying = true)
    {
        ApplyFilterDescriptors();
        UpdateFilterSummary(rebuildNowPlaying);
    }

    /// <summary>
    /// Updates both collection views' filter predicates using pre-tokenized query terms so each
    /// row check avoids re-tokenizing the query string. Safe to call inside <c>DeferRefresh()</c>.
    /// </summary>
    private void ApplyFilterDescriptors()
    {
        var query = FilterText;
        var isActive = !string.IsNullOrWhiteSpace(query);
        var fields = _advancedFields ?? SearchQuery.InlineFields;
        var mode = _advancedMode;
        var terms = isActive ? TrackSearch.Tokenize(query) : Array.Empty<string>();

        Predicate<object>? predicate = isActive
            ? item => item is TrackRowViewModel row && TrackSearch.MatchesTerms(row.Track, fields, mode, terms)
            : null;

        if (!isActive && _tracksView.Filter is null && _groupedTracksView.Filter is null)
        {
            return;
        }

        _tracksView.Filter = predicate;
        _groupedTracksView.Filter = predicate;
    }

    /// <summary>
    /// Updates filtered count, empty-state flag, and subtitle from the refreshed active view
    /// without running a redundant O(N) scan over <see cref="Tracks"/>.
    /// </summary>
    private void UpdateFilterSummary(bool rebuildNowPlaying = true)
    {
        var activeView = IsGroupedViewActive ? _groupedTracksView : _tracksView;
        var visible = activeView.NeedsRefresh ? Tracks.Count : activeView.Count;
        _shuffleOrder = null;
        HasTracks = visible > 0;
        PlaylistSubtitle = BuildFilteredSubtitle(visible);
        if (rebuildNowPlaying)
        {
            RebuildNowPlayingPlaylist();
        }
    }

    private string BuildFilteredSubtitle(int visible)
    {
        if (!IsFilterActive)
        {
            return _basePlaylistSubtitle;
        }

        var total = Tracks.Count;
        if (visible == 0)
        {
            return $"没有匹配项 · 共 {total:N0} 首";
        }

        return _advancedFields is null
            ? $"{visible:N0} / {total:N0} 首 · 搜索“{FilterText.Trim()}”"
            : $"{visible:N0} / {total:N0} 首 · 高级搜索";
    }

    public event EventHandler? LayoutChanged;
    public event EventHandler? SortChanged;

    /// <summary>
    /// Raised after <see cref="RebuildGroupedView"/> replaced the header/row cell list (layout or
    /// pin change). The window uses it to re-stretch the left flow up to the right-pinned block
    /// before the new cells are rendered.
    /// </summary>
    public event EventHandler? GroupedColumnsRebuilt;

    /// <summary>
    /// Set by the main window so layout changes can capture the live DataGrid column
    /// widths/order even when the switch is initiated from the view model.
    /// </summary>
    public Func<PlaylistViewLayout?>? LayoutProvider { get; set; }

    /// <summary>Resolves "Cell.&lt;Column&gt;" templates for the grouped list row cells.</summary>
    public Func<string, System.Windows.DataTemplate?>? CellTemplateProvider { get; set; }

    // =====================================================================
    // Sorting, grouping & columns
    // =====================================================================

    private static PropertyGroupDescription CreateAlbumGroupDescription() =>
        new(nameof(TrackRowViewModel.AlbumGroupKey), null, StringComparison.CurrentCultureIgnoreCase);

    private void ApplySortAndGrouping()
    {
        var primarySort = BuildPrimarySort();
        var grouped = IsGroupedViewActive;
        var sortDescriptions = grouped ? BuildGroupedSort(primarySort) : primarySort;

        // 交互式排序与分组切换同样走强类型 TrackRowSorter.Sort + Tracks.ReplaceAll，
        // 避免 ListCollectionView 基于反射的 SortDescriptions 在万级列表上阻塞 UI 数百毫秒；
        // 并在进入 DeferRefresh 之前暂清 SelectedRow，杜绝 Selector.SetCurrentToSelected 抛异常。
        var preservedSelectedRow = SelectedRow;
        var preservedSelectedRows = SelectedRows.Count > 0 ? SelectedRows.ToList() : null;
        if (Tracks.Count > 0)
        {
            SelectedRow = null;
        }

        var sorted = Tracks.Count > 1 ? TrackRowSorter.Sort(Tracks.ToList(), sortDescriptions) : null;
        _viewUsesCollectionOrder = true;

        var groupedDefer = _groupedTracksView.DeferRefresh();
        var tracksDefer = _tracksView.DeferRefresh();
        try
        {
            if (sorted is not null)
            {
                Tracks.ReplaceAll(sorted);
                _tracksVersion++;
            }

            ApplyViewGrouping();
        }
        finally
        {
            groupedDefer.Dispose();
            tracksDefer.Dispose();
        }

        if (preservedSelectedRows is not null)
        {
            foreach (var row in preservedSelectedRows)
            {
                row.IsSelected = true;
                SelectedRows.Add(row);
            }
        }

        if (preservedSelectedRow is not null)
        {
            SelectedRow = preservedSelectedRow;
        }

        if (preservedSelectedRow is not null || preservedSelectedRows is { Count: > 0 })
        {
            SelectedRowsRestored?.Invoke(this, EventArgs.Empty);
        }

        RebuildGroupedView();
        RebuildNowPlayingPlaylist();
    }

    /// <summary>
    /// Applies the album grouping without touching the row order. Used after a source switch,
    /// where <see cref="TrackRowSorter"/> already ordered the rows on a background thread; the
    /// views stay free of sort descriptors so their single refresh never re-sorts the list.
    /// </summary>
    private void ApplyViewGrouping()
    {
        var grouped = IsGroupedViewActive;
        _tracksView.SortDescriptions.Clear();
        _tracksView.GroupDescriptions.Clear();
        _groupedTracksView.SortDescriptions.Clear();
        _groupedTracksView.GroupDescriptions.Clear();
        if (grouped)
        {
            // The rows were sorted so that one album's tracks are contiguous; ListCollectionView
            // creates the groups in first-appearance order, exactly like the descriptor-based sort
            // produced before.
            _groupedTracksView.GroupDescriptions.Add(CreateAlbumGroupDescription());
        }
    }

    private IReadOnlyList<SortDescription> BuildPrimarySort() => BuildPrimarySort(CurrentLayout);

    private static IReadOnlyList<SortDescription> BuildPrimarySort(PlaylistViewLayout layout)
    {
        var hasSort = !string.IsNullOrWhiteSpace(layout.SortColumn);
        var sortColumn = hasSort ? layout.SortColumn! : PlaylistSortPolicy.DefaultOrder;
        var direction = hasSort && layout.SortDescending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        return [new SortDescription(sortColumn, direction)];
    }

    /// <summary>
    /// Sort order of the grouped list: the album-oriented primary sort first, then the
    /// album group key so one album's tracks always stay contiguous, and finally the
    /// disc/track order inside each group (foobar2000-style disc → track ascending).
    /// </summary>
    private List<SortDescription> BuildGroupedSort(IReadOnlyList<SortDescription> primary) =>
        BuildGroupedSort(primary, CurrentLayout);

    private static List<SortDescription> BuildGroupedSort(
        IReadOnlyList<SortDescription> primary,
        PlaylistViewLayout layout)
    {
        var sort = primary.ToList();
        var direction = primary[0].Direction;
        sort.Add(new SortDescription(nameof(TrackRowViewModel.AlbumGroupKey), direction));
        if (layout.GroupSortByDiscTrack)
        {
            sort.Add(new SortDescription(nameof(TrackRowViewModel.DiscNumberSort), ListSortDirection.Ascending));
            sort.Add(new SortDescription(nameof(TrackRowViewModel.TrackNumberSort), ListSortDirection.Ascending));
        }

        sort.Add(new SortDescription(PlaylistSortPolicy.DefaultOrder, ListSortDirection.Ascending));
        return sort;
    }

    private static void ApplySortDescriptions(ListCollectionView view, IReadOnlyList<SortDescription> descriptions)
    {
        view.SortDescriptions.Clear();
        foreach (var description in descriptions)
        {
            view.SortDescriptions.Add(description);
        }
    }

    /// <summary>
    /// Restores descriptor sorting after the DataGrid rebuilds its columns, but only when the
    /// collection itself is not already in the requested order. Source switches pre-sort the rows
    /// (<see cref="TrackRowSorter"/>), so there is nothing to restore for them — re-adding the
    /// descriptors would re-sort the whole list on the dispatcher for no reason.
    /// </summary>
    public void ReapplySort()
    {
        var viewChanged = false;
        if (_viewUsesCollectionOrder)
        {
            // Rebinding the grid's ItemsSource dropped any stale descriptors; the collection order
            // is authoritative now. Only enter DeferRefresh() when SortDescriptions actually need
            // clearing — disposing DeferRefresh() unconditionally forces a full view refresh.
            if (_tracksView.SortDescriptions.Count > 0)
            {
                using (_tracksView.DeferRefresh())
                {
                    _tracksView.SortDescriptions.Clear();
                }

                viewChanged = true;
            }

            if (_groupedTracksView.SortDescriptions.Count > 0)
            {
                using (_groupedTracksView.DeferRefresh())
                {
                    _groupedTracksView.SortDescriptions.Clear();
                }

                viewChanged = true;
            }
        }
        else if (!IsGroupedViewActive)
        {
            using (_tracksView.DeferRefresh())
            {
                ApplySortDescriptions(_tracksView, BuildPrimarySort());
            }

            viewChanged = true;
        }

        var groupedRebuilt = RebuildGroupedView();
        if (viewChanged || groupedRebuilt)
        {
            RebuildNowPlayingPlaylist();
        }
    }

    /// <summary>
    /// Rebuilds the grouped list's column header cells and the per-row cell layout. The
    /// grouped view draws the album cover in a fixed gutter next to the whole group
    /// (foobar2000 style), so the cover column is not part of the row cells.
    /// </summary>
    private bool RebuildGroupedView()
    {
        var rebuildStopwatch = Stopwatch.StartNew();
        var grouped = IsGroupedViewActive;
        var signature = BuildGroupedRebuildSignature(grouped);
        if (string.Equals(signature, _groupedRebuildSignature, StringComparison.Ordinal))
        {
            // Layout writes call this twice (CurrentLayout setter + ApplySortAndGrouping) and width
            // drags persist repeatedly. Nothing the rebuild derives from changed, so keep the
            // current headers and row-cell layout instead of rebuilding them again.
            return false;
        }

        _groupedRebuildSignature = signature;

        var formats = ResolveSecondaryFormats();
        GroupedLeftColumns.Clear();
        GroupedRightColumns.Clear();
        var secondaryStopwatch = Stopwatch.StartNew();
        ApplySecondaryTexts(formats);
        var secondaryMilliseconds = secondaryStopwatch.Elapsed.TotalMilliseconds;

        if (!grouped)
        {
            foreach (var row in Tracks)
            {
                row.SetCellLayout(GroupedCellLayout.Empty);
            }

            GroupedColumnsRebuilt?.Invoke(this, EventArgs.Empty);
            _host.Logger.Debug(
                $"RebuildGroupedView: flat rows={Tracks.Count}, secondary={secondaryMilliseconds:F1}ms, " +
                $"elapsed={rebuildStopwatch.Elapsed.TotalMilliseconds:F1}ms");
            return true;
        }

        var sortColumn = CurrentLayout.SortColumn;
        var descending = CurrentLayout.SortDescending;
        var leftHeaders = new List<GroupedColumnHeaderViewModel>();
        var leftTemplates = new List<System.Windows.DataTemplate?>();
        var rightHeaders = new List<GroupedColumnHeaderViewModel>();
        var rightTemplates = new List<System.Windows.DataTemplate?>();
        foreach (var column in CurrentLayout.Columns.Where(c => c.Visible))
        {
            if (string.Equals(column.Key, "cover", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var descriptor = ColumnCatalog.Find(column.Key);
            if (descriptor is null)
            {
                continue;
            }

            var template = CellTemplateProvider?.Invoke(column.Key);
            if (template is null)
            {
                continue;
            }

            TrackSortMap.ByKey.TryGetValue(column.Key, out var sortProperty);
            var glyph = sortProperty is not null &&
                        string.Equals(sortColumn, sortProperty, StringComparison.Ordinal)
                ? descending ? "▼" : "▲"
                : string.Empty;
            var header = new GroupedColumnHeaderViewModel
            {
                Key = column.Key,
                Header = descriptor.Header,
                MinWidth = descriptor.MinWidth,
                Width = Math.Max(descriptor.MinWidth, column.Width),
                SortGlyph = glyph,
                Pin = column.Pin
            };

            if (column.Pin == ColumnPin.Right)
            {
                GroupedRightColumns.Add(header);
                rightHeaders.Add(header);
                rightTemplates.Add(template);
            }
            else
            {
                GroupedLeftColumns.Add(header);
                leftHeaders.Add(header);
                leftTemplates.Add(template);
            }
        }

        if (rightHeaders.Count > 0)
        {
            // The trailing pinned column's right edge is the list border; its gripper would
            // detach the block from that edge, so it is not resizable from the outside.
            rightHeaders[^1].ShowResizeGripper = false;

            // The first pinned column owns the boundary line against the left flow: dragging it
            // compresses the last left column instead of moving the pinned block.
            if (leftHeaders.Count > 0)
            {
                rightHeaders[0].ShowLeftBoundaryGripper = true;
            }
        }

        // The layout is immutable and shared by every row: only rows the virtualized list actually
        // displays materialize their own TrackCellViewModel list, invisible rows just hold the ref.
        var cellLayout = new GroupedCellLayout(leftHeaders, leftTemplates, rightHeaders, rightTemplates);
        var boundRows = 0;
        foreach (var row in Tracks)
        {
            row.SetCellLayout(cellLayout);
            if (row.HasResolvedCells)
            {
                boundRows++;
            }
        }

        GroupedColumnsRebuilt?.Invoke(this, EventArgs.Empty);
        _host.Logger.Debug(
            $"RebuildGroupedView: grouped rows={Tracks.Count}, cols={leftHeaders.Count}+{rightHeaders.Count}, " +
            $"boundRows={boundRows}, secondary={secondaryMilliseconds:F1}ms, " +
            $"elapsed={rebuildStopwatch.Elapsed.TotalMilliseconds:F1}ms");
        return true;
    }

    /// <summary>
    /// Signature of every input the grouped-view rebuild derives headers or row cells from:
    /// the track set, flat/grouped mode, sort and each column's visibility/pin/width and
    /// secondary format. An unchanged signature makes the rebuild a no-op.
    /// </summary>
    private string BuildGroupedRebuildSignature(bool grouped)
    {
        var builder = new StringBuilder(256);
        builder.Append(_tracksVersion)
            .Append('|').Append(grouped ? 'G' : 'F')
            .Append('|').Append(CurrentLayout.ShowSecondaryInfo ? 'S' : 's')
            .Append('|').Append(CurrentLayout.SortColumn ?? string.Empty)
            .Append('|').Append(CurrentLayout.SortDescending ? 'D' : 'A')
            .Append('|').Append(CurrentLayout.GroupSortByDiscTrack ? 'T' : 't');
        foreach (var column in CurrentLayout.Columns)
        {
            builder.Append('|').Append(column.Key)
                .Append(':').Append(column.Visible ? '1' : '0')
                .Append(':').Append((int)column.Pin)
                .Append(':').Append(column.Width.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(column.SecondaryFormat ?? string.Empty);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Resolves the current secondary-text formats and reuses the previous table when the result
    /// is unchanged. Rows invalidate their cached texts only when the shared instance differs, so
    /// an unrelated sort/layout refresh no longer invalidates every row.
    /// </summary>
    private IReadOnlyDictionary<string, string?> ResolveSecondaryFormats()
    {
        var formats = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (CurrentLayout.ShowSecondaryInfo)
        {
            foreach (var column in CurrentLayout.Columns.Where(c =>
                         c.Visible && !string.IsNullOrWhiteSpace(c.SecondaryFormat)))
            {
                formats[column.Key] = column.SecondaryFormat;
            }
        }

        var signature = formats.Count == 0
            ? string.Empty
            : string.Join('\u001e', formats.Select(pair => $"{pair.Key}\u001f{pair.Value}"));
        if (string.Equals(signature, _secondaryFormatsSignature, StringComparison.Ordinal))
        {
            return _secondaryFormats;
        }

        _secondaryFormats = formats;
        _secondaryFormatsSignature = signature;
        return formats;
    }

    /// <summary>
    /// Hands the shared secondary-format table to all rows. Formatting itself is deferred to the
    /// rows: this pass only swaps references and lets already displayed rows refresh their binding.
    /// </summary>
    private void ApplySecondaryTexts(IReadOnlyDictionary<string, string?> formats)
    {
        foreach (var row in Tracks)
        {
            row.ApplySecondaryFormats(formats);
        }
    }

    /// <summary>
    /// Moves a grouped-view column between the left flow and the right-pinned block and
    /// persists the layout. Called from the grouped header's context menu.
    /// </summary>
    public void SetGroupedColumnPin(string key, ColumnPin pin)
    {
        var column = CurrentLayout.Columns.FirstOrDefault(c =>
            string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
        if (column is null)
        {
            _host.Logger.Debug($"Grouped column pin: column '{key}' is not in the current layout.");
            return;
        }

        if (column.Pin == pin)
        {
            return;
        }

        column.Pin = pin;
        PersistCurrentLayout(CurrentLayout.Clone(), captureFromView: false);
        RebuildGroupedView();
        _host.Logger.Debug($"Grouped column pin: {column.Key}={pin}");
    }

    /// <summary>
    /// Applies a width dragged in the grouped view's column header and persists the layout. Only
    /// the header is updated live (row cells bind to it); the layout itself is written once the
    /// drag finishes, so a long drag does not rebuild the whole grouped view repeatedly.
    /// </summary>
    public void PersistGroupedColumnWidth(string key, double width)
    {
        var column = CurrentLayout.Columns.FirstOrDefault(c =>
            string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
        if (column is null)
        {
            _host.Logger.Debug($"Grouped column width: column '{key}' is not in the current layout.");
            return;
        }

        var descriptor = ColumnCatalog.Find(key);
        column.Width = Math.Max(descriptor?.MinWidth ?? 24, width);
        PersistCurrentLayout(CurrentLayout.Clone(), captureFromView: false);
        _host.Logger.Debug($"Grouped column width: {key}={column.Width:F1}");
    }

    /// <summary>Persists the grouped cover size after the cover gutter was dragged.</summary>
    public void PersistGroupCoverSize()
    {
        CurrentLayout.GroupCoverSize = Math.Clamp(GroupCoverSize,
            PlaylistViewLayout.MinGroupCoverSize, PlaylistViewLayout.MaxGroupCoverSize);
        PersistCurrentLayout(CurrentLayout.Clone(), captureFromView: false);
    }

    partial void OnGroupByAlbumChanged(bool value)
    {
        if (value && !PlaylistSortPolicy.SupportsAlbumGrouping(CurrentLayout.SortColumn))
        {
            // Grouping renders only for an album-oriented sort; switch automatically instead
            // of asking the user to find the (possibly hidden) album / album artist column.
            CurrentLayout.SortColumn = PlaylistSortPolicy.Album;
            CurrentLayout.SortDescending = false;
            PersistCurrentLayout(CurrentLayout.Clone(), captureFromView: false);
            SetStatus("已开启按专辑分组，并切换为按专辑排序。");
        }

        OnPropertyChanged(nameof(IsGroupedViewActive));
        ApplySortAndGrouping();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        SortChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SortBy(string? sortProperty, bool? descending = null)
    {
        if (string.IsNullOrWhiteSpace(sortProperty))
        {
            return;
        }

        var isSame = string.Equals(CurrentLayout.SortColumn, sortProperty, StringComparison.Ordinal);
        var desc = descending ?? (isSame ? !CurrentLayout.SortDescending : false);
        CurrentLayout.SortColumn = sortProperty;
        CurrentLayout.SortDescending = desc;
        OnPropertyChanged(nameof(IsGroupedViewActive));
        ApplySortAndGrouping();
        PersistCurrentLayout();
        // Also fired for header clicks in the grouped list: the DataGrid behind the flat view
        // must refresh its sort arrows when the sort changes while the grouped list is visible.
        SortChanged?.Invoke(this, EventArgs.Empty);
    }

    // =====================================================================
    // Layout and presets
    // =====================================================================

    public void PersistCurrentLayout() => PersistCurrentLayout(null, captureFromView: true);

    /// <param name="capturedLayout">布局快照；为空且 <paramref name="captureFromView"/> 为真时向窗口取当前列宽/顺序。</param>
    /// <param name="captureFromView">
    /// 应用预设或列设置后必须为 false：此时界面还是旧列，抓取会把旧宽度覆盖回新布局。
    /// </param>
    /// <param name="destination">
    /// 布局要保存到的来源。为空时使用当前实际显示的来源（<see cref="_activeSource"/>），而不是
    /// <see cref="SelectedSource"/>——列表选择绑定会先把 SelectedSource 改成新来源，切换来源时必须
    /// 显式传入旧来源，否则旧布局会被写进新来源。
    /// </param>
    public void PersistCurrentLayout(PlaylistViewLayout? capturedLayout, bool captureFromView = true,
        SourceNodeViewModel? destination = null)
    {
        _ = PersistCurrentLayoutCore(capturedLayout, captureFromView, destination, updateCurrentLayout: destination is null);
    }

    /// <summary>
    /// 持久化布局（关闭窗口时可 await，确保普通播放列表的 SQLite 布局写入完成后再退出）。
    /// 当 <paramref name="updateCurrentLayout"/> 为 false（如切换来源保存旧列表或退出阶段）时，
    /// 不再反向改写 <see cref="CurrentLayout"/>，避免触发无谓的分组视图重建。
    /// </summary>
    public Task PersistCurrentLayoutAsync(
        PlaylistViewLayout? capturedLayout = null,
        bool captureFromView = true,
        SourceNodeViewModel? destination = null,
        bool updateCurrentLayout = true) =>
        PersistCurrentLayoutCore(capturedLayout, captureFromView, destination, updateCurrentLayout);

    private Task PersistCurrentLayoutCore(
        PlaylistViewLayout? capturedLayout,
        bool captureFromView,
        SourceNodeViewModel? destination,
        bool updateCurrentLayout)
    {
        var target = destination ?? _activeSource ?? SelectedSource;
        _host.Logger.Debug(
            $"Persist layout: captured={(capturedLayout is null ? "null" : "provided")} captureFromView={captureFromView} " +
            $"source={target?.Kind.ToString() ?? "null"} currentGroupCoverSize={CurrentLayout.GroupCoverSize:F1}");

        if (capturedLayout is null && captureFromView)
        {
            capturedLayout = LayoutProvider?.Invoke();
            if (capturedLayout is null)
            {
                // The grid has not been built yet; persisting now would overwrite the saved
                // layout with the in-memory default.
                _host.Logger.Debug("Persist layout skipped: the view has no columns yet.");
                return Task.CompletedTask;
            }
        }

        var layoutToSave = capturedLayout is not null
            ? ViewLayoutFactory.Normalize(capturedLayout)
            : CurrentLayout;

        if (capturedLayout is not null && updateCurrentLayout)
        {
            CurrentLayout = layoutToSave;
        }

        if (target?.Kind == SourceKind.Playlist && target.Playlist is not null)
        {
            var playlist = target.Playlist;
            var serialized = ViewLayoutFactory.Serialize(layoutToSave);
            // Keep the in-memory node in sync with the database: switching back to this playlist
            // deserializes from the node, not from the repository, and a stale value made the
            // playlist reopen with an old layout (and then overwrite the library layout).
            playlist.ViewLayoutJson = serialized;
            return PersistPlaylistLayoutInBackgroundAsync(playlist.Id, serialized);
        }

        Settings.LibraryLayout = layoutToSave.Clone();
        QueueSettingsSave();
        return Task.CompletedTask;
    }

    private async Task PersistPlaylistLayoutInBackgroundAsync(long playlistId, string serialized)
    {
        try
        {
            await Task.Run(() => _host.PlaylistRepository.UpdatePlaylistLayoutAsync(playlistId, serialized));
        }
        catch (Exception ex)
        {
            _host.Logger.Warn($"Saving playlist layout failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void EditColumns()
    {
        var result = _dialogs.EditColumns(CurrentLayout.Clone(), Presets.ToList());
        if (result is null)
        {
            return;
        }

        CurrentLayout = ViewLayoutFactory.Normalize(result.Layout);
        Settings.ColumnPresets = result.Presets.ToList();
        Presets.Clear();
        foreach (var preset in Settings.ColumnPresets)
        {
            Presets.Add(preset);
        }

        PersistCurrentLayout(null, captureFromView: false);
        ApplySortAndGrouping();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        QueueSettingsSave();
    }

    public void ApplyPreset(ColumnPreset preset)
    {
        // Presets describe columns only; the layout factory keeps the user's current
        // grouped-cover size and per-group disc/track ordering preference, and turns the
        // second line on when the preset defines visible secondary formats.
        CurrentLayout = ViewLayoutFactory.ApplyPreset(CurrentLayout, preset);
        ApplySortAndGrouping();
        PersistCurrentLayout(null, captureFromView: false);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        SetStatus($"已应用显示预设：{preset.Name}");
    }

    public void SaveCurrentLayoutAsPreset(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        CurrentLayout.PresetName = name;
        var preset = ColumnPreset.FromLayout(name, CurrentLayout);
        var existing = Settings.ColumnPresets.FirstOrDefault(p =>
            string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            Settings.ColumnPresets.Remove(existing);
        }

        Settings.ColumnPresets.Add(preset);
        Presets.Clear();
        foreach (var item in Settings.ColumnPresets)
        {
            Presets.Add(item);
        }

        PersistCurrentLayout(null, captureFromView: false);
        QueueSettingsSave();
        SetStatus($"已保存显示预设：{name}");
    }
}
