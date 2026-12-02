using System.Collections.Specialized;
using System.ComponentModel;
using EchoGarage.App.Services;

namespace EchoGarage.Tests;

/// <summary>
/// <see cref="BulkObservableCollection{T}"/> 的批量替换与通知行为。
/// </summary>
public sealed class BulkObservableCollectionTests
{
    [Fact]
    public void ReplaceAll_WithNonEmptyItems_ReplacesContentAndRaisesSingleReset()
    {
        var collection = new BulkObservableCollection<string>();
        collection.Add("Old Track 01");
        collection.Add("Old Track 02");

        var collectionEvents = new List<NotifyCollectionChangedEventArgs>();
        var propertyNames = new List<string?>();
        collection.CollectionChanged += (_, e) => collectionEvents.Add(e);
        ((INotifyPropertyChanged)collection).PropertyChanged += (_, e) => propertyNames.Add(e.PropertyName);

        collection.ReplaceAll(["Demo Track 01", "Demo Track 02", "Demo Track 03"]);

        Assert.Equal(["Demo Track 01", "Demo Track 02", "Demo Track 03"], collection);
        var evt = Assert.Single(collectionEvents);
        Assert.Equal(NotifyCollectionChangedAction.Reset, evt.Action);
        Assert.Equal(["Count", "Item[]"], propertyNames);
    }

    [Fact]
    public void ReplaceAll_WithEmptyEnumerable_ClearsItemsAndRaisesSingleReset()
    {
        var collection = new BulkObservableCollection<string>();
        collection.Add("Demo Track 01");
        collection.Add("Demo Track 02");

        var collectionEvents = new List<NotifyCollectionChangedEventArgs>();
        var propertyNames = new List<string?>();
        collection.CollectionChanged += (_, e) => collectionEvents.Add(e);
        ((INotifyPropertyChanged)collection).PropertyChanged += (_, e) => propertyNames.Add(e.PropertyName);

        collection.ReplaceAll(Array.Empty<string>());

        Assert.Empty(collection);
        var evt = Assert.Single(collectionEvents);
        Assert.Equal(NotifyCollectionChangedAction.Reset, evt.Action);
        Assert.Equal(["Count", "Item[]"], propertyNames);
    }

    [Fact]
    public void ReplaceAll_NullItems_ThrowsArgumentNullException()
    {
        var collection = new BulkObservableCollection<string>();
        collection.Add("Demo Track 01");

        Assert.Throws<ArgumentNullException>(() => collection.ReplaceAll(null!));
        Assert.Equal(["Demo Track 01"], collection);
    }

    [Fact]
    public void ReplaceAll_WithFilteredSelfSequence_PreservesMatchingItems()
    {
        var collection = new BulkObservableCollection<string>();
        collection.Add("Demo Track 01");
        collection.Add("Demo Track 02");
        collection.Add("Demo Track 03");

        collection.ReplaceAll(collection.Where(item => item.EndsWith("02", StringComparison.Ordinal)));

        Assert.Equal(["Demo Track 02"], collection);
    }
}
