using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Lowbeam.App;

/// <summary>
/// Lightweight borderless WPF Popup HUD floating cleanly over VideoSurfaceHost (zero HwndHost airspace bugs).
/// Toggle with Ctrl+I / Shift+I or the Top Bar Media Info button; dismiss with Esc or Close.
/// </summary>
internal sealed class MediaInfoHudOverlay
{
    private static readonly Brush CardBg = new SolidColorBrush(Color.FromArgb(0xEC, 0x14, 0x17, 0x1C));
    private static readonly Brush CardBorder = new SolidColorBrush(Color.FromRgb(0x36, 0x3E, 0x4C));
    private static readonly Brush GoldBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xBC, 0x6A));
    private static readonly Brush LabelBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0xA3, 0xB2));
    private static readonly Brush ValueBrush = new SolidColorBrush(Color.FromRgb(0xF1, 0xF3, 0xF7));

    private readonly FrameworkElement _target;
    private readonly Popup _popup;
    private readonly TextBlock _titleText;
    private readonly StackPanel _rowsPanel;
    private Window? _ownerWindow;
    private string _plainSummary = string.Empty;

    internal MediaInfoHudOverlay(FrameworkElement target)
    {
        _target = target;
        _titleText = new TextBlock
        {
            Text = "MEDIA INFO (Ctrl+I)",
            Foreground = GoldBrush,
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };

        Button copyBtn = new()
        {
            Content = "Copy",
            Foreground = ValueBrush,
            Background = new SolidColorBrush(Color.FromRgb(0x23, 0x28, 0x32)),
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            FontSize = 10.5,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand
        };
        copyBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_plainSummary))
            {
                try { Clipboard.SetText(_plainSummary); } catch { }
            }
        };

        Button closeBtn = new()
        {
            Content = "✕",
            Foreground = LabelBrush,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 12,
            Padding = new Thickness(5, 1, 5, 1),
            Cursor = Cursors.Hand
        };
        closeBtn.Click += (_, _) => Hide();

        Grid header = new() { Margin = new Thickness(0, 0, 0, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_titleText, 0);
        Grid.SetColumn(copyBtn, 1);
        Grid.SetColumn(closeBtn, 2);
        header.Children.Add(_titleText);
        header.Children.Add(copyBtn);
        header.Children.Add(closeBtn);

        _rowsPanel = new StackPanel();

        StackPanel body = new();
        body.Children.Add(header);
        body.Children.Add(_rowsPanel);

        Border card = new()
        {
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 12),
            Width = 370,
            Child = body
        };

        _popup = new Popup
        {
            PlacementTarget = target,
            Placement = PlacementMode.Relative,
            HorizontalOffset = 14,
            VerticalOffset = 14,
            AllowsTransparency = true,
            StaysOpen = true,
            Child = card
        };
    }

    internal bool IsOpen => _popup.IsOpen;

    internal void Show(string title, IReadOnlyList<(string Label, string Value)> rows)
    {
        EnsureOwnerHooks();
        Update(title, rows);
        _popup.IsOpen = true;
    }

    internal void Update(string title, IReadOnlyList<(string Label, string Value)> rows)
    {
        _titleText.Text = string.IsNullOrWhiteSpace(title) ? "MEDIA INFO (Ctrl+I)" : title;
        _rowsPanel.Children.Clear();
        StringBuilder sb = new();
        sb.AppendLine(_titleText.Text);
        foreach ((string label, string value) in rows)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            Grid row = new() { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            TextBlock k = new()
            {
                Text = label,
                Foreground = LabelBrush,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Top
            };
            TextBlock v = new()
            {
                Text = value,
                Foreground = ValueBrush,
                FontSize = 11,
                FontFamily = new FontFamily("Consolas"),
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(k, 0);
            Grid.SetColumn(v, 1);
            row.Children.Add(k);
            row.Children.Add(v);
            _rowsPanel.Children.Add(row);
            sb.Append(label).Append(": ").AppendLine(value);
        }
        _plainSummary = sb.ToString().TrimEnd();
    }

    internal void Hide() => _popup.IsOpen = false;

    private void EnsureOwnerHooks()
    {
        if (_ownerWindow is not null) return;
        _ownerWindow = Window.GetWindow(_target);
        if (_ownerWindow is not null)
        {
            _ownerWindow.LocationChanged += (_, _) =>
            {
                if (_popup.IsOpen)
                {
                    _popup.HorizontalOffset += 0.001;
                    _popup.HorizontalOffset -= 0.001;
                }
            };
            _ownerWindow.Deactivated += (_, _) => Hide();
        }
    }
}
