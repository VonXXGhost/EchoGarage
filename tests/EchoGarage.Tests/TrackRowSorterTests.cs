using System.ComponentModel;
using EchoGarage.App.ViewModels;
using EchoGarage.Core.Models;

namespace EchoGarage.Tests;

public sealed class TrackRowSorterTests
{
    [Fact]
    public void Sort_TextProperties_IsCaseInsensitiveAndStable()
    {
        var row1 = CreateRow("b-track", artist: "alpha", rowNumber: 1);
        var row2 = CreateRow("A-track", artist: "Alpha", rowNumber: 2);
        var row3 = CreateRow("a-track", artist: "BETA", rowNumber: 3);

        var sorted = TrackRowSorter.Sort(
            [row1, row2, row3],
            [new SortDescription(nameof(TrackRowViewModel.Title), ListSortDirection.Ascending)]);

        // Case-insensitive sort puts both "A-track" / "a-track" ahead of "b-track", preserving original order on ties.
        Assert.Same(row2, sorted[0]);
        Assert.Same(row3, sorted[1]);
        Assert.Same(row1, sorted[2]);
    }

    [Fact]
    public void Sort_MultiColumnAndNumericDescending_OrdersCorrectly()
    {
        var row1 = CreateRow("Track 1", artist: "B", durationMs: 200_000, rowNumber: 1);
        var row2 = CreateRow("Track 2", artist: "a", durationMs: 120_000, rowNumber: 2);
        var row3 = CreateRow("Track 3", artist: "A", durationMs: 300_000, rowNumber: 3);

        var sorted = TrackRowSorter.Sort(
            [row1, row2, row3],
            [
                new SortDescription(nameof(TrackRowViewModel.Artist), ListSortDirection.Ascending),
                new SortDescription(nameof(TrackRowViewModel.DurationSort), ListSortDirection.Descending)
            ]);

        Assert.Same(row3, sorted[0]);
        Assert.Same(row2, sorted[1]);
        Assert.Same(row1, sorted[2]);
    }

    private static TrackRowViewModel CreateRow(string title, string artist = "", long durationMs = 100_000, int rowNumber = 1) =>
        new(new Track
        {
            Path = $"D:\\Music\\{rowNumber}.flac",
            Title = title,
            Artist = artist,
            DurationMs = durationMs
        }, rowNumber);
}
