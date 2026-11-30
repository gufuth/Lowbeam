using System.Windows;
using System.Windows.Controls;

namespace Lowbeam.App;

/// <summary>The side drawer used to hold one long "Brighter" card. It is now four short ones:
/// Picture (sliders), Make it better (AI tools and copies), Turn and flip, and Zoom.
/// This file owns the two cards that were split out of the old ones.</summary>
public partial class MainWindow
{
    private bool ToolsOpen => ToolsCard.Visibility == Visibility.Visible;

    private bool TurnOpen => TurnCard.Visibility == Visibility.Visible;

    private void HideSplitCards()
    {
        ToolsCard.Visibility = Visibility.Collapsed;
        TurnCard.Visibility = Visibility.Collapsed;
        SoundCard.Visibility = Visibility.Collapsed;
        ToolsRailButton.Tag = null;
        TurnRailButton.Tag = null;
        SoundRailButton.Tag = null;
    }

    private void CloseOtherScreensForDrawer()
    {
        CloseLibrary();
        CloseHistory();
        CloseScenes();
        CloseTranscript();
        CloseSettings();
    }

    private void ShowOnlyDrawerCard(Border card)
    {
        PictureCard.Visibility = Visibility.Collapsed;
        ZoomCard.Visibility = Visibility.Collapsed;
        QueueCard.Visibility = Visibility.Collapsed;
        ToolsCard.Visibility = card == ToolsCard ? Visibility.Visible : Visibility.Collapsed;
        TurnCard.Visibility = card == TurnCard ? Visibility.Visible : Visibility.Collapsed;
        SoundCard.Visibility = card == SoundCard ? Visibility.Visible : Visibility.Collapsed;
        SoundRailButton.Tag = card == SoundCard ? "Active" : null;
        PictureRailButton.Tag = null;
        ToolsRailButton.Tag = ToolsOpen ? "Active" : null;
        TurnRailButton.Tag = TurnOpen ? "Active" : null;
    }

    // ---------- Make it better ----------

    private void ToolsRailButton_Click(object sender, RoutedEventArgs e)
    {
        if (SideDrawer.Visibility == Visibility.Visible && ToolsOpen)
        {
            CloseTools();
            return;
        }

        CloseOtherScreensForDrawer();
        ShowOnlyDrawerCard(ToolsCard);
        SetDrawerOpen(true);
        _picLoading = true;
        PicVoices.Value = _voiceBoost ? (_engine?.VoiceAmount ?? 100) : 0;
        _picLoading = false;
        UpdatePictureLabels();
        RefreshRecentCopies();
        if (_enhCancellation is null && _enhResult is null)
        {
            ResetEnhButtons();
        }

        ActionStatusText.Text = "Make it better";
    }

    private void CloseTools()
    {
        HideSplitCards();
        QueueCard.Visibility = Visibility.Visible;
        SetDrawerOpen(false);
    }

    private void CloseTools_Click(object sender, RoutedEventArgs e) => CloseTools();

    // ---------- Turn and flip ----------

    private void TurnRailButton_Click(object sender, RoutedEventArgs e)
    {
        if (SideDrawer.Visibility == Visibility.Visible && TurnOpen)
        {
            CloseTurn();
            return;
        }

        CloseOtherScreensForDrawer();
        ShowOnlyDrawerCard(TurnCard);
        SetDrawerOpen(true);
        ActionStatusText.Text = "Turn and flip";
    }

    private void CloseTurn()
    {
        HideSplitCards();
        QueueCard.Visibility = Visibility.Visible;
        SetDrawerOpen(false);
    }

    private void CloseTurn_Click(object sender, RoutedEventArgs e) => CloseTurn();
}
