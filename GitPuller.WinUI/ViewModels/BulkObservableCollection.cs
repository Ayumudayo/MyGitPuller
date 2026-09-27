using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace GitPuller_WinUI.ViewModels;

internal sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public BulkObservableCollection(IEnumerable<T> items)
        : base(items)
    {
    }

    public bool ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        var replacement = items as IReadOnlyList<T> ?? items.ToArray();
        if (Count == replacement.Count
            && this.SequenceEqual(replacement, EqualityComparer<T>.Default))
        {
            return false;
        }

        CheckReentrancy();
        Items.Clear();
        foreach (var item in replacement)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        return true;
    }
}
