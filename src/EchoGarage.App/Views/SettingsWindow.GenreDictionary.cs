using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EchoGarage.Core.Models;

namespace EchoGarage.App.Views;

/// <summary>
/// 设置页「流派字典」区块（ADR-035）。字典条目按用户写法原样保存，
/// 编辑标签时优先作为流派候选；新增 / 删除立即保存，行内编辑走 400ms 防抖。
/// 字典可能很长，列表只渲染当前页，并提供名称筛选与排序。
/// </summary>
public partial class SettingsWindow
{
    private const int GenreDictionaryPageSize = 10;

    private enum GenreDictionarySort
    {
        Added,
        NameAsc,
        NameDesc
    }

    /// <summary>字典的完整内容，顺序即用户添加顺序；保存与计数都以它为准。</summary>
    private readonly List<GenreDictionaryEditRow> _allGenreDictionaryRows = [];

    /// <summary>当前页的行，只用于界面绑定。</summary>
    private readonly ObservableCollection<GenreDictionaryEditRow> _genreDictionaryRows = [];

    private bool _loadingGenreDictionary;
    private string _genreDictionaryQuery = string.Empty;
    private GenreDictionarySort _genreDictionarySort = GenreDictionarySort.Added;
    private int _genreDictionaryPage;
    private int _genreDictionaryFilteredCount;

    private const string GenreDictionaryEmptyText =
        "流派字典为空。在下方输入流派名称，或在标签属性窗口点流派栏旁的图标快速加入。";

    private void PopulateGenreDictionary()
    {
        _loadingGenreDictionary = true;
        try
        {
            _allGenreDictionaryRows.Clear();
            foreach (var value in TagGenreText.NormalizeEntries(_host.Settings.Current.GenreDictionary))
            {
                _allGenreDictionaryRows.Add(new GenreDictionaryEditRow(value));
            }

            GenreDictionaryList.ItemsSource = _genreDictionaryRows;
            GenreDictionarySearchBox.Clear();
            GenreDictionarySortBox.SelectedIndex = 0;
            GenreDictionaryInput.Clear();

            _genreDictionaryQuery = string.Empty;
            _genreDictionarySort = GenreDictionarySort.Added;
            _genreDictionaryPage = 0;
        }
        finally
        {
            _loadingGenreDictionary = false;
        }

        RefreshGenreDictionaryView();
    }

    /// <summary>按筛选 / 排序 / 页码重建当前可见行，并刷新空提示与分页控件。</summary>
    private void RefreshGenreDictionaryView()
    {
        IEnumerable<GenreDictionaryEditRow> filtered = _allGenreDictionaryRows;
        if (_genreDictionaryQuery.Length > 0)
        {
            filtered = filtered.Where(row =>
                row.Value.Contains(_genreDictionaryQuery, StringComparison.OrdinalIgnoreCase));
        }

        filtered = _genreDictionarySort switch
        {
            GenreDictionarySort.NameAsc => filtered.OrderBy(
                row => row.Value, StringComparer.CurrentCultureIgnoreCase),
            GenreDictionarySort.NameDesc => filtered.OrderByDescending(
                row => row.Value, StringComparer.CurrentCultureIgnoreCase),
            _ => filtered
        };

        var rows = filtered.ToList();
        _genreDictionaryFilteredCount = rows.Count;
        var pageCount = Math.Max(1, (rows.Count + GenreDictionaryPageSize - 1) / GenreDictionaryPageSize);
        _genreDictionaryPage = Math.Clamp(_genreDictionaryPage, 0, pageCount - 1);

        _loadingGenreDictionary = true;
        try
        {
            _genreDictionaryRows.Clear();
            foreach (var row in rows
                         .Skip(_genreDictionaryPage * GenreDictionaryPageSize)
                         .Take(GenreDictionaryPageSize))
            {
                _genreDictionaryRows.Add(row);
            }
        }
        finally
        {
            _loadingGenreDictionary = false;
        }

        GenreDictionaryPageText.Text = $"第 {_genreDictionaryPage + 1} / {pageCount} 页";
        GenreDictionaryPrevButton.IsEnabled = _genreDictionaryPage > 0;
        GenreDictionaryNextButton.IsEnabled = _genreDictionaryPage < pageCount - 1;
        GenreDictionarySearchPlaceholder.Visibility =
            GenreDictionarySearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateGenreDictionaryState();
    }

    private void OnGenreDictionarySearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingGenreDictionary || GenreDictionaryList is null)
        {
            return;
        }

        _genreDictionaryQuery = GenreDictionarySearchBox.Text.Trim();
        _genreDictionaryPage = 0;
        RefreshGenreDictionaryView();
    }

    private void OnGenreDictionarySortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingGenreDictionary || GenreDictionaryList is null || GenreDictionarySortBox is null)
        {
            return;
        }

        _genreDictionarySort = (GenreDictionarySortBox.SelectedItem as ComboBoxItem)?.Tag switch
        {
            "NameAsc" => GenreDictionarySort.NameAsc,
            "NameDesc" => GenreDictionarySort.NameDesc,
            _ => GenreDictionarySort.Added
        };
        _genreDictionaryPage = 0;
        RefreshGenreDictionaryView();
    }

    private void OnGenreDictionaryPrevPage(object sender, RoutedEventArgs e)
    {
        if (_genreDictionaryPage <= 0)
        {
            return;
        }

        _genreDictionaryPage--;
        RefreshGenreDictionaryView();
    }

    private void OnGenreDictionaryNextPage(object sender, RoutedEventArgs e)
    {
        _genreDictionaryPage++;
        RefreshGenreDictionaryView();
    }

    private void OnAddGenreDictionaryEntry(object sender, RoutedEventArgs e) => AddGenreDictionaryEntries();

    private void OnGenreDictionaryInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        AddGenreDictionaryEntries();
        e.Handled = true;
    }

    private void AddGenreDictionaryEntries()
    {
        var tokens = TagGenreText.NormalizeEntries(TagGenreText.Split(GenreDictionaryInput.Text));
        if (tokens.Count == 0)
        {
            SetGenreDictionaryStatus("请输入流派名称。", isError: true);
            GenreDictionaryInput.Focus();
            return;
        }

        var existing = new HashSet<string>(
            _allGenreDictionaryRows.Select(row => row.Value),
            StringComparer.OrdinalIgnoreCase);
        var used = _allGenreDictionaryRows.Count(row => !string.IsNullOrWhiteSpace(row.Value));
        var remaining = Math.Max(0, TagGenreText.MaxEntries - used);
        var added = 0;
        foreach (var token in tokens)
        {
            if (added >= remaining || !existing.Add(token))
            {
                continue;
            }

            _allGenreDictionaryRows.Add(new GenreDictionaryEditRow(token));
            added++;
        }

        GenreDictionaryInput.Clear();
        if (added > 0)
        {
            // 新条目可能在当前筛选或其它排序页之外；回到“添加顺序”的末页，确保用户立刻看到结果。
            _loadingGenreDictionary = true;
            try
            {
                GenreDictionarySearchBox.Clear();
                GenreDictionarySortBox.SelectedIndex = 0;
                _genreDictionaryQuery = string.Empty;
                _genreDictionarySort = GenreDictionarySort.Added;
                _genreDictionaryPage =
                    (_allGenreDictionaryRows.Count - 1) / GenreDictionaryPageSize;
            }
            finally
            {
                _loadingGenreDictionary = false;
            }
        }

        RefreshGenreDictionaryView();
        ApplyGenreDictionary(immediate: true);

        if (added == 0)
        {
            SetGenreDictionaryStatus(
                remaining <= 0
                    ? $"流派字典最多 {TagGenreText.MaxEntries} 条，请先删除不需要的条目。"
                    : "这些流派已在字典中。",
                isError: remaining <= 0);
            return;
        }

        var suffix = added < tokens.Count ? $"（已达 {TagGenreText.MaxEntries} 条上限）" : string.Empty;
        SetGenreDictionaryStatus(
            $"已添加 {added} 条，共 {_allGenreDictionaryRows.Count} 条。{suffix}");
    }

    private void OnRemoveGenreDictionaryEntry(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: GenreDictionaryEditRow row })
        {
            return;
        }

        _allGenreDictionaryRows.Remove(row);
        RefreshGenreDictionaryView();
        ApplyGenreDictionary(immediate: true);
        SetGenreDictionaryStatus("已删除 1 条。");
    }

    private void OnGenreDictionaryEntryChanged(object sender, TextChangedEventArgs e)
    {
        // 列表容器生成时绑定会先写一次 Text，此时输入框没有键盘焦点；
        // 只在用户真正编辑时保存，避免打开设置页就触发一次写盘。
        if (_loadingGenreDictionary || sender is not TextBox { IsKeyboardFocusWithin: true } textBox)
        {
            return;
        }

        // TextChanged 可能先于绑定把文本写回行模型触发，先强制同步，避免保存到上一次的文本。
        textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        UpdateGenreDictionaryState();
        ApplyGenreDictionary(immediate: false);
    }

    private void UpdateGenreDictionaryState()
    {
        var values = _allGenreDictionaryRows
            .Select(row => row.Value.Trim())
            .Where(value => value.Length > 0)
            .ToList();
        var uniqueCount = values
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var dictionaryEmpty = values.Count == 0;
        GenreDictionaryEmptyHint.Text = dictionaryEmpty
            ? GenreDictionaryEmptyText
            : "没有匹配的流派。";
        GenreDictionaryEmptyHint.Visibility =
            dictionaryEmpty || _genreDictionaryFilteredCount == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        AddGenreDictionaryButton.IsEnabled = values.Count < TagGenreText.MaxEntries;

        if (values.Count > uniqueCount)
        {
            SetGenreDictionaryStatus(
                $"有 {values.Count - uniqueCount} 条重复，保存时只保留第一条。",
                isError: true);
        }
        else if (values.Count >= TagGenreText.MaxEntries)
        {
            SetGenreDictionaryStatus(
                $"流派字典最多 {TagGenreText.MaxEntries} 条，多余条目不会被保存。",
                isError: true);
        }
        else
        {
            var filterSuffix = _genreDictionaryQuery.Length > 0
                ? $"（筛选出 {_genreDictionaryFilteredCount} 条）"
                : string.Empty;
            SetGenreDictionaryStatus($"共 {uniqueCount} 条。{filterSuffix}");
        }
    }

    private void ApplyGenreDictionary(bool immediate)
    {
        if (_loadingGenreDictionary)
        {
            return;
        }

        _host.Settings.Current.GenreDictionary = TagGenreText.NormalizeEntries(
            _allGenreDictionaryRows.Select(row => row.Value));
        if (immediate)
        {
            SaveSettings();
        }
        else
        {
            QueueSettingsSave();
        }
    }

    private void SetGenreDictionaryStatus(string message, bool isError = false)
    {
        GenreDictionaryStatusText.Text = message;
        GenreDictionaryStatusText.SetResourceReference(
            TextBlock.ForegroundProperty,
            isError ? "DangerBrush" : "TextMutedBrush");
        GenreDictionaryStatusText.Visibility =
            string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed class GenreDictionaryEditRow : INotifyPropertyChanged
    {
        private string _value;

        public GenreDictionaryEditRow(string value)
        {
            _value = value;
        }

        public string Value
        {
            get => _value;
            set
            {
                if (string.Equals(_value, value, StringComparison.Ordinal))
                {
                    return;
                }

                _value = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
