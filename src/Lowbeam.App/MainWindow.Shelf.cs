using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Lowbeam.App;

/// <summary>
/// The Scenes shelf: a strip of thumbnails docked under the video. The scene the playhead is in
/// is lit, its neighbours stay bright, the rest dim. The strip follows the playhead.
/// </summary>
public partial class MainWindow
{
    private static readonly DependencyProperty ShelfOffsetProperty = DependencyProperty.RegisterAttached(
        "ShelfOffset",
        typeof(double),
        typeof(MainWindow),
        new PropertyMetadata(0d, (d, e) => ((ScrollViewer)d).ScrollToHorizontalOffset((double)e.NewValue)));

    private readonly DispatcherTimer _shelfResumeTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool _shelfFollowHeld;
    private bool _shelfUserSelected;
    private long _shelfPlayhead = -1;
    private (int Index, bool Inside) _shelfLamp = (-2, false);
    private string? _shelfHoverLabel;

    private void WireShelf()
    {
        _shelfResumeTimer.Tick += (_, _) =>
        {
            _shelfResumeTimer.Stop();
            _shelfFollowHeld = false;
            FollowShelf(_shelfLamp.Index);
        };
        ScenesList.ItemContainerGenerator.StatusChanged += (_, _) =>
        {
            if (ScenesList.ItemContainerGenerator.Status == System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated)
            {
                ApplyShelfLamp();
            }
        };
        _scenes.CollectionChanged += (_, _) =>
        {
            _shelfLamp = (-2, false);
            _shelfUserSelected = false;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)(() =>
            {
                UpdateShelfPlayhead(_shelfPlayhead >= 0 ? _shelfPlayhead : null);
                FollowShelf(_shelfLamp.Index);
            }));
        };
    }

    private void UpdateShelfPlayhead(long? position)
    {
        _shelfPlayhead = position ?? -1;
        ScenesPlayingText.Text = position is null ? "Playing" : $"Playing {FormatTime(position)}";
        (int index, bool inside) = FindShelfLitScene();
        if ((index, inside) == _shelfLamp)
        {
            return;
        }

        _shelfLamp = (index, inside);
        ApplyShelfLamp();
        FollowShelf(index);
    }

    private (int Index, bool Inside) FindShelfLitScene()
    {
        if (_shelfPlayhead < 0 || _scenes.Count == 0)
        {
            return (-1, false);
        }

        int found = -1;
        for (int i = 0; i < _scenes.Count; i++)
        {
            if (_scenes[i].PositionMilliseconds <= _shelfPlayhead)
            {
                found = i;
            }
        }

        if (found < 0)
        {
            return (0, false);
        }

        SceneThumbnail scene = _scenes[found];
        bool inside = scene.EndPositionMilliseconds is long end
            ? _shelfPlayhead < end
            : scene.Kind != "BOOKMARK" || _shelfPlayhead - scene.PositionMilliseconds <= 1500;
        return (found, inside);
    }

    private static string CountLabel(int count, string noun) =>
        count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private void ShowShelfMessage(string title, string body, bool retry = false)
    {
        ScenesList.Visibility = Visibility.Collapsed;
        ScenesLoadingLine.Visibility = Visibility.Collapsed;
        ScenesPlaceholders.Visibility = Visibility.Collapsed;
        ScenesEmptyPanel.Visibility = Visibility.Visible;
        ScenesEmptyTitleText.Text = title;
        ScenesEmptyBodyText.Text = body;
        ScenesEmptyBodyText.Visibility = body.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ScenesRetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowShelfLoading()
    {
        ScenesList.Visibility = Visibility.Collapsed;
        ScenesEmptyPanel.Visibility = Visibility.Collapsed;
        ScenesStatusText.ToolTip = null;
        ScenesPlaceholders.ItemsSource = new int[12];
        ScenesPlaceholders.Visibility = Visibility.Visible;
        ScenesLoadingLine.Visibility = Visibility.Visible;
    }

    private void ShowShelfList()
    {
        ScenesEmptyPanel.Visibility = Visibility.Collapsed;
        ScenesLoadingLine.Visibility = Visibility.Collapsed;
        ScenesPlaceholders.Visibility = Visibility.Collapsed;
        ScenesList.Visibility = Visibility.Visible;
    }

    private static bool ShelfAnimates => SystemParameters.ClientAreaAnimation;

    private void FollowShelf(int index)
    {
        if (_shelfFollowHeld || index < 0 || ScenesList.Visibility != Visibility.Visible)
        {
            return;
        }

        ScrollViewer? viewer = FindShelfScrollViewer(ScenesList);
        if (viewer is null || viewer.ViewportWidth <= 0)
        {
            return;
        }

        const double slot = 136;
        double target = Math.Clamp(
            (index * slot) - ((viewer.ViewportWidth - 128) / 2),
            0,
            Math.Max(0, viewer.ExtentWidth - viewer.ViewportWidth));
        ScrollShelfTo(viewer, target);
    }

    private static void ScrollShelfTo(ScrollViewer viewer, double target)
    {
        viewer.BeginAnimation(ShelfOffsetProperty, null);
        if (!ShelfAnimates || Math.Abs(target - viewer.HorizontalOffset) < 1)
        {
            viewer.ScrollToHorizontalOffset(target);
            return;
        }

        viewer.BeginAnimation(
            ShelfOffsetProperty,
            new DoubleAnimation(viewer.HorizontalOffset, target, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private static ScrollViewer? FindShelfScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer)
        {
            return viewer;
        }

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindShelfScrollViewer(VisualTreeHelper.GetChild(root, i)) is ScrollViewer found)
            {
                return found;
            }
        }

        return null;
    }

    private void HoldShelfFollow()
    {
        _shelfFollowHeld = true;
        _shelfResumeTimer.Stop();
    }

    private void ReleaseShelfFollow() => _shelfResumeTimer.Start();

    private void ScenesList_MouseEnter(object sender, MouseEventArgs e) => HoldShelfFollow();

    private void ScenesList_MouseLeave(object sender, MouseEventArgs e) => ReleaseShelfFollow();

    private void ScenesList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (FindShelfScrollViewer(ScenesList) is not ScrollViewer viewer)
        {
            return;
        }

        e.Handled = true;
        double current = viewer.HorizontalOffset;
        double target = Math.Clamp(
            current - (Math.Sign(e.Delta) * 136),
            0,
            Math.Max(0, viewer.ExtentWidth - viewer.ViewportWidth));
        ScrollShelfTo(viewer, target);
    }

    private void ScenesList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Home or Key.End)
        {
            // The list moves the selection; keep the strip from fighting the keyboard.
            HoldShelfFollow();
            ReleaseShelfFollow();
            _shelfUserSelected = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, (Action)(() =>
            {
                if (ScenesList.SelectedItem is not null)
                {
                    ScenesList.ScrollIntoView(ScenesList.SelectedItem);
                }
            }));
        }
    }

    private async void ScenesList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? source = e.OriginalSource as DependencyObject;
        while (source is not null and not ListBoxItem and not ButtonBase)
        {
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        if (source is ListBoxItem { DataContext: SceneThumbnail scene } item)
        {
            ScenesList.SelectedItem = scene;
            item.Focus();
            await GoToSelectedSceneAsync();
        }
    }

    private void SceneItem_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: SceneThumbnail scene })
        {
            _shelfHoverLabel = scene.TimeLabel;
            UpdateShelfPointing();
        }
    }

    private void SceneItem_MouseLeave(object sender, MouseEventArgs e)
    {
        _shelfHoverLabel = null;
        UpdateShelfPointing();
    }

    private void UpdateShelfPointing()
    {
        string? label = _shelfHoverLabel ?? (ScenesList.SelectedItem as SceneThumbnail)?.TimeLabel;
        if (_shelfHoverLabel is null && !_shelfUserSelected)
        {
            label = null;
        }

        SelectedSceneText.Text = label is null ? string.Empty : $"· Pointing at {label}";
    }

    private void SceneMoreButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: SceneThumbnail scene } button)
        {
            return;
        }

        ScenesList.SelectedItem = scene;
        UpdateSceneSelectionUi();
        BookmarkMenu.PlacementTarget = button;
        BookmarkMenu.Placement = PlacementMode.Top;
        BookmarkMenu.IsOpen = true;
    }

    private void ApplyShelfLamp()
    {
        (int index, bool inside) = _shelfLamp;
        for (int i = 0; i < _scenes.Count; i++)
        {
            if (ScenesList.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem item)
            {
                continue;
            }

            item.Tag = index < 0
                ? null
                : inside && i == index
                    ? "Lit"
                    : Math.Abs(i - index) <= 2 ? "Near" : "Far";
        }
    }
}
