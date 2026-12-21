using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Lowbeam.App;

public partial class FramePreviewWindow : Window
{
    public bool RunClipRequested { get; private set; }

    public FramePreviewWindow(string beforePngPath, string afterPngPath, string summary)
    {
        InitializeComponent();
        PreviewSubtitleText.Text = $"Applied: {summary} — drag divider left/right to inspect detail.";

        BitmapSource beforeBmp = LoadFrozen(beforePngPath);
        BitmapSource afterBmp = LoadFrozen(afterPngPath);
        PreviewSlider.OriginalSource = PictureBlendService.AlignToSize(beforeBmp, afterBmp.PixelWidth, afterBmp.PixelHeight);
        PreviewSlider.EnhancedSource = afterBmp;
        PreviewSlider.EnhancedLabel = string.IsNullOrWhiteSpace(summary) ? "Preview" : summary;
    }

    private static BitmapImage LoadFrozen(string path)
    {
        BitmapImage bmp = new();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(Path.GetFullPath(path));
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        RunClipRequested = false;
        DialogResult = false;
        Close();
    }

    private void RunClip_Click(object sender, RoutedEventArgs e)
    {
        RunClipRequested = true;
        DialogResult = true;
        Close();
    }
}
