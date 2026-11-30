using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Lowbeam.App;

/// <summary>Drag an item to a new spot in Up Next or in a saved playlist; Alt+Up / Alt+Down does the same from the keyboard.</summary>
public partial class MainWindow
{
    private const string ReorderFormat = "lowbeam.reorder";
    private Point _reorderStart;
    private object? _reorderCandidate;
    private ListBox? _reorderSource;
    private ListBoxItem? _reorderHot;
    private object? _reorderDragged;

    private void WireReorder()
    {
        foreach (ListBox box in new[] { QueueList, PlaylistItemsList })
        {
            box.AllowDrop = true;
            box.PreviewMouseLeftButtonDown += ReorderMouseDown;
            box.PreviewMouseMove += ReorderMouseMove;
            box.PreviewDragOver += ReorderDragOver;
            box.PreviewDragLeave += (_, _) => SetReorderHot(null);
            box.Drop += ReorderDrop;
            box.PreviewKeyDown += ReorderKeyDown;
        }
    }

    private static ListBoxItem? ItemAt(DependencyObject? source)
    {
        while (source is not null and not ListBoxItem)
        {
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return source as ListBoxItem;
    }

    private bool CanReorder(ListBox box) =>
        !_operationInProgress && (box != PlaylistItemsList || PlaylistList.SelectedItem is StudioPlaylist);

    private void ReorderMouseDown(object sender, MouseButtonEventArgs e)
    {
        ListBoxItem? item = ItemAt(e.OriginalSource as DependencyObject);
        _reorderCandidate = item?.DataContext;
        _reorderStart = e.GetPosition(null);
    }

    private void ReorderMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _reorderCandidate is null || sender is not ListBox box || !CanReorder(box))
        {
            return;
        }

        Point now = e.GetPosition(null);
        if (Math.Abs(now.X - _reorderStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _reorderStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        object item = _reorderCandidate;
        _reorderDragged = item;
        _reorderCandidate = null;
        _reorderSource = box;
        try
        {
            DragDrop.DoDragDrop(box, new DataObject(ReorderFormat, item), DragDropEffects.Move);
        }
        finally
        {
            _reorderSource = null;
            SetReorderHot(null);
            _reorderDragged = null;
        }
    }

    private void SetReorderHot(ListBoxItem? next, ListBox? box = null)
    {
        if (_reorderHot is not null && !ReferenceEquals(_reorderHot, next))
        {
            _reorderHot.Tag = null;
        }

        _reorderHot = next;
        if (next is not null && box is not null && _reorderDragged is not null)
        {
            int from = box.Items.IndexOf(_reorderDragged);
            int to = box.Items.IndexOf(next.DataContext);
            next.Tag = from >= 0 && to >= 0 && from < to ? "DropBelow" : "DropAbove";
        }
    }

    private void ReorderDragOver(object sender, DragEventArgs e)
    {
        if (sender is not ListBox box || !ReferenceEquals(box, _reorderSource) || !e.Data.GetDataPresent(ReorderFormat))
        {
            return;
        }

        e.Effects = DragDropEffects.Move;
        SetReorderHot(ItemAt(e.OriginalSource as DependencyObject), box);

        Point at = e.GetPosition(box);
        if (box.Template.FindName("PART_ScrollViewer", box) is ScrollViewer scroller || FindScroller(box) is { } found && (scroller = found) is not null)
        {
            if (at.Y < 24)
            {
                scroller.LineUp();
            }
            else if (at.Y > box.ActualHeight - 24)
            {
                scroller.LineDown();
            }
        }

        e.Handled = true;
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            if (FindScroller(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private void ReorderDrop(object sender, DragEventArgs e)
    {
        SetReorderHot(null);
        if (sender is not ListBox box || !ReferenceEquals(box, _reorderSource) || !CanReorder(box) ||
            e.Data.GetData(ReorderFormat) is not { } dragged)
        {
            return;
        }

        object? target = ItemAt(e.OriginalSource as DependencyObject)?.DataContext;
        int to = target is null ? box.Items.Count - 1 : box.Items.IndexOf(target);
        if (to >= 0)
        {
            MoveListEntry(box, dragged, to);
        }

        e.Handled = true;
    }

    private void ReorderKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) || key is not (Key.Up or Key.Down) ||
            sender is not ListBox box || !CanReorder(box) || box.SelectedItem is null)
        {
            return;
        }

        int from = box.Items.IndexOf(box.SelectedItem);
        int to = from + (key == Key.Up ? -1 : 1);
        if (to >= 0 && to < box.Items.Count)
        {
            MoveListEntry(box, box.SelectedItem, to);
        }

        e.Handled = true;
    }

    private void MoveListEntry(ListBox box, object item, int to)
    {
        if (box == QueueList && item is StudioQueueEntry entry)
        {
            int from = _queue.IndexOf(entry);
            if (from < 0 || from == to)
            {
                return;
            }

            _queue.Move(from, to);
            TryPersistQueue();
            UpdateQueueUi();
            QueueList.SelectedItem = entry;
            QueueList.ScrollIntoView(entry);
            ActionStatusText.Text = "Moved in Up Next";
        }
        else if (box == PlaylistItemsList && item is StudioPlaylistItem playlistItem &&
                 PlaylistList.SelectedItem is StudioPlaylist playlist)
        {
            List<StudioPlaylistItem> items = [.. playlist.Items];
            int from = items.FindIndex(candidate => candidate.Id == playlistItem.Id);
            if (from < 0 || from == to)
            {
                return;
            }

            items.RemoveAt(from);
            items.Insert(to, playlistItem);
            ReplacePlaylist(playlist, items, playlistItem.Id);
            LibraryStatusText.Text = "Playlist order saved";
            UpdatePlaylistUi(preserveStatus: true);
        }
    }
}
