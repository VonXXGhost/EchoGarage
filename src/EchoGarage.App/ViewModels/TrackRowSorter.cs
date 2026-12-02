using System.ComponentModel;

namespace EchoGarage.App.ViewModels;

/// <summary>
/// Orders track rows by the same property/direction pairs that used to be handed to
/// <see cref="System.Windows.Data.ListCollectionView.SortDescriptions"/>.
///
/// WPF sorts a collection view on the dispatcher as part of its refresh; with a large library that
/// single refresh blocks the UI for hundreds of milliseconds. Sorting the rows up front on a
/// background thread using strongly typed comparisons eliminates value-type boxing and per-row
/// <c>object?[]</c> allocations while keeping string comparisons aligned with SQLite <c>COLLATE NOCASE</c>.
/// </summary>
internal static class TrackRowSorter
{
    private static readonly StringComparer TextComparer = StringComparer.CurrentCultureIgnoreCase;

    private static readonly IReadOnlyDictionary<string, Comparison<TrackRowViewModel>> Comparers =
        new Dictionary<string, Comparison<TrackRowViewModel>>(StringComparer.Ordinal)
        {
            [nameof(TrackRowViewModel.RowNumber)] = static (a, b) => a.RowNumber.CompareTo(b.RowNumber),
            [nameof(TrackRowViewModel.Title)] = static (a, b) => CompareText(a.Title, b.Title),
            [nameof(TrackRowViewModel.Artist)] = static (a, b) => CompareText(a.Artist, b.Artist),
            [nameof(TrackRowViewModel.Album)] = static (a, b) => CompareText(a.Album, b.Album),
            [nameof(TrackRowViewModel.AlbumArtist)] = static (a, b) => CompareText(a.AlbumArtist, b.AlbumArtist),
            [nameof(TrackRowViewModel.AlbumGroupKey)] = static (a, b) => CompareText(a.AlbumGroupKey, b.AlbumGroupKey),
            [nameof(TrackRowViewModel.Genre)] = static (a, b) => CompareText(a.Genre, b.Genre),
            [nameof(TrackRowViewModel.Comment)] = static (a, b) => CompareText(a.Comment, b.Comment),
            [nameof(TrackRowViewModel.Codec)] = static (a, b) => CompareText(a.Codec, b.Codec),
            [nameof(TrackRowViewModel.PathText)] = static (a, b) => CompareText(a.PathText, b.PathText),
            [nameof(TrackRowViewModel.FileName)] = static (a, b) => CompareText(a.FileName, b.FileName),
            [nameof(TrackRowViewModel.TrackNumberSort)] = static (a, b) => a.TrackNumberSort.CompareTo(b.TrackNumberSort),
            [nameof(TrackRowViewModel.DiscNumberSort)] = static (a, b) => a.DiscNumberSort.CompareTo(b.DiscNumberSort),
            [nameof(TrackRowViewModel.YearSort)] = static (a, b) => a.YearSort.CompareTo(b.YearSort),
            [nameof(TrackRowViewModel.DurationSort)] = static (a, b) => a.DurationSort.CompareTo(b.DurationSort),
            [nameof(TrackRowViewModel.BitrateSort)] = static (a, b) => a.BitrateSort.CompareTo(b.BitrateSort),
            [nameof(TrackRowViewModel.SampleRateSort)] = static (a, b) => a.SampleRateSort.CompareTo(b.SampleRateSort),
            [nameof(TrackRowViewModel.AddedSort)] = static (a, b) => a.AddedSort.CompareTo(b.AddedSort),
            [nameof(TrackRowViewModel.ModifiedSort)] = static (a, b) => a.ModifiedSort.CompareTo(b.ModifiedSort),
            [nameof(TrackRowViewModel.FileSizeSort)] = static (a, b) => a.FileSizeSort.CompareTo(b.FileSizeSort),
            [nameof(TrackRowViewModel.SortIndex)] = static (a, b) => a.SortIndex.CompareTo(b.SortIndex),
            [nameof(TrackRowViewModel.IsPlaying)] = static (a, b) => a.IsPlaying.CompareTo(b.IsPlaying),
            [nameof(TrackRowViewModel.IsMissing)] = static (a, b) => a.IsMissing.CompareTo(b.IsMissing),
        };

    /// <summary>
    /// Returns a new list with the rows ordered by <paramref name="descriptions"/>. Rows whose
    /// property is not known are left at their original position relative to each other.
    /// </summary>
    public static List<TrackRowViewModel> Sort(
        IReadOnlyList<TrackRowViewModel> rows,
        IReadOnlyList<SortDescription> descriptions)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(descriptions);

        var result = new List<TrackRowViewModel>(rows);
        if (result.Count <= 1 || descriptions.Count == 0)
        {
            return result;
        }

        var keys = new (Comparison<TrackRowViewModel> Comparer, ListSortDirection Direction)[descriptions.Count];
        var keyCount = 0;
        foreach (var description in descriptions)
        {
            if (!string.IsNullOrEmpty(description.PropertyName) &&
                Comparers.TryGetValue(description.PropertyName, out var comparer))
            {
                keys[keyCount++] = (comparer, description.Direction);
            }
        }

        if (keyCount == 0)
        {
            return result;
        }

        if (keyCount != keys.Length)
        {
            Array.Resize(ref keys, keyCount);
        }

        var entries = new Entry[result.Count];
        for (var index = 0; index < result.Count; index++)
        {
            entries[index] = new Entry(index, result[index]);
        }

        Array.Sort(entries, (left, right) => Compare(left, right, keys));
        for (var index = 0; index < entries.Length; index++)
        {
            result[index] = entries[index].Row;
        }

        return result;
    }

    private static int Compare(
        Entry left,
        Entry right,
        (Comparison<TrackRowViewModel> Comparer, ListSortDirection Direction)[] keys)
    {
        for (var keyIndex = 0; keyIndex < keys.Length; keyIndex++)
        {
            var compare = keys[keyIndex].Comparer(left.Row, right.Row);
            if (compare == 0)
            {
                continue;
            }

            return keys[keyIndex].Direction == ListSortDirection.Descending ? -compare : compare;
        }

        // Stable sort: equal keys keep their original order.
        return left.OriginalIndex.CompareTo(right.OriginalIndex);
    }

    private static int CompareText(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        if (left is null)
        {
            return -1;
        }

        if (right is null)
        {
            return 1;
        }

        return TextComparer.Compare(left, right);
    }

    private readonly record struct Entry(
        int OriginalIndex,
        TrackRowViewModel Row);
}
