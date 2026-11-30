using System.IO;
using System.Windows;

namespace Lowbeam.App;

/// <summary>"Cut this part": mark a start and an end while watching, save that stretch as its own file
/// beside the video. The original is never touched.</summary>
public partial class MainWindow
{

    private void CutStart_Click(object sender, RoutedEventArgs e) => ClipMarkIn();

    private void CutEnd_Click(object sender, RoutedEventArgs e) => ClipMarkOut();

    private void CutGo_Click(object sender, RoutedEventArgs e) => ClipSave();
}
