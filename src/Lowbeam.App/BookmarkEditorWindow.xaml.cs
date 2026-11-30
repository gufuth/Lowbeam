using System.Windows;
using System.Windows.Input;

namespace Lowbeam.App;

public partial class BookmarkEditorWindow : Window
{
    private readonly StudioBookmark _bookmark;

    internal BookmarkEditorWindow(StudioBookmark bookmark)
    {
        InitializeComponent();
        _bookmark = bookmark;
        NameTextBox.Text = bookmark.Label;
        NoteTextBox.Text = bookmark.NormalizedNote;
        RangeSummaryText.Text = bookmark.IsRange
            ? $"Range · {bookmark.RangeLabel}"
            : $"Moment · {bookmark.PositionLabel}";
        Loaded += (_, _) =>
        {
            NameTextBox.Focus();
            NameTextBox.SelectAll();
        };
    }

    internal StudioBookmark? UpdatedBookmark { get; private set; }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            UpdatedBookmark = BookmarkStore.UpdateDetails(_bookmark, NameTextBox.Text, NoteTextBox.Text);
            DialogResult = true;
        }
        catch (ArgumentException exception)
        {
            ValidationText.Text = exception.Message;
            ValidationText.Visibility = Visibility.Visible;
            NameTextBox.Focus();
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}
