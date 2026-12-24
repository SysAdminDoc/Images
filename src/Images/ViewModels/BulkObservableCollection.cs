using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Images.ViewModels;

/// <summary>
/// An ObservableCollection that can swap its whole contents with one Reset. Adding thousands of
/// folder tiles one at a time raised a change per tile, and the bound list redid its work for each.
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
