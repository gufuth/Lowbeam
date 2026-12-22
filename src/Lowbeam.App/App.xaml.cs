using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Lowbeam.App;

public partial class App : Application
{
    private sealed record StartupOptions(
        string? PreviewPath,
        string? PreviewScenesPath,
        bool PreviewShots,
        bool PreviewBookmarks,
        bool PreviewSimilarity,
        bool PreviewSettings,
        string? PreviewHardToHearOriginalPath,
        string? PreviewHardToHearRelaxedPath,
        string? PreviewTranscriptPath,
        string? MediaPath,
        string? SubtitlePath,
        bool ResumeLast,
        bool ClearQueue,
        bool OpenLibrary,
        bool OpenHistory,
        double? PreviewWidth,
        double? PreviewHeight,
        IReadOnlyList<string> QueuedMediaPaths);

    private static void WriteCrashLog(string source, Exception? error)
    {
        try
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Lowbeam",
                "Logs");
            Directory.CreateDirectory(folder);
            File.AppendAllText(
                Path.Combine(folder, "crash.log"),
                $"{DateTimeOffset.Now:u} [{source}]{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void InstallCrashHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrashLog("window", args.Exception);
            args.Handled = true;
            MessageBox.Show(
                "Something went wrong, but Lowbeam is still open. Details were saved to the crash log in your Lowbeam folder.",
                "Lowbeam",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            if (MainWindow is null || !MainWindow.IsVisible)
            {
                Shutdown(1);
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog("app", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashLog("background", args.Exception);
            args.SetObserved();
        };
    }

    private SingleInstanceBridge? _singleInstanceBridge;

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstanceBridge?.Dispose();
        base.OnExit(e);
    }

    private static bool _tooltipMetadataInstalled;

    internal static void EnsureTooltipDefaults()
    {
        if (_tooltipMetadataInstalled)
        {
            return;
        }
        _tooltipMetadataInstalled = true;
        ToolTipService.ShowDurationProperty.OverrideMetadata(
            typeof(DependencyObject),
            new FrameworkPropertyMetadata(30000));
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        EnsureTooltipDefaults();
        if (e.Args.Any(a => a.Equals("--register-shell", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    new WindowsFileAssociationService().Register(exe);
                }
                Shutdown(0);
            }
            catch (Exception ex)
            {
                WriteCrashLog("register-shell", ex);
                Shutdown(1);
            }
            return;
        }

        InstallCrashHandlers();

        StartupOptions options = ReadOptions(e.Args);
        if (options.PreviewPath is null)
        {
            List<string> launchPaths = [];
            if (!string.IsNullOrWhiteSpace(options.MediaPath))
            {
                launchPaths.Add(options.MediaPath);
            }
            launchPaths.AddRange(options.QueuedMediaPaths);

            if (launchPaths.Count > 0)
            {
                _singleInstanceBridge = new SingleInstanceBridge();
                if (_singleInstanceBridge.TryAcquirePrimary())
                {
                    _singleInstanceBridge.StartListening(onBatch: null, burstWindowMs: 1200);
                }
                else
                {
                    bool sent = SingleInstanceBridge.SendPaths(launchPaths);
                    _singleInstanceBridge.Dispose();
                    _singleInstanceBridge = null;
                    if (sent)
                    {
                        Shutdown(0);
                        return;
                    }
                }
            }
        }

        MainWindow window = new(
            options.MediaPath,
            options.SubtitlePath,
            options.ResumeLast,
            options.QueuedMediaPaths,
            options.ClearQueue,
            persistStartupQueue: options.PreviewPath is null,
            openLibraryOnStartup: options.OpenLibrary,
            openHistoryOnStartup: options.OpenHistory);
        MainWindow = window;

        if (options.PreviewPath is not null)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -32000;
            window.Top = -32000;
            window.Width = options.PreviewWidth ?? window.Width;
            window.Height = options.PreviewHeight ?? window.Height;
        }

        if (options.PreviewPath is null)
        {
            window.StartupLoadCompleted += () =>
                _singleInstanceBridge?.AttachBatchHandler(paths =>
                    _ = window.Dispatcher.InvokeAsync(async () =>
                    {
                        try
                        {
                            await window.HandleExternalMediaBatchAsync(paths);
                        }
                        catch (Exception ex)
                        {
                            WriteCrashLog("external-batch", ex);
                        }
                    }));
        }

        window.Show();
        if (options.PreviewPath is null)
        {
            return;
        }

        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        if (options.PreviewHardToHearOriginalPath is not null && options.PreviewHardToHearRelaxedPath is not null)
        {
            window.PrepareHardToHearPreview(
                options.PreviewHardToHearOriginalPath,
                options.PreviewHardToHearRelaxedPath);
        }
        else if (options.PreviewTranscriptPath is not null)
        {
            window.PrepareTranscriptPreview(options.PreviewTranscriptPath, "local");
        }
        else if (options.PreviewScenesPath is not null)
        {
            await window.PrepareScenePreviewAsync(
                options.PreviewScenesPath,
                options.PreviewShots,
                options.PreviewBookmarks);
        }
        else if (options.PreviewSimilarity)
        {
            window.PrepareSimilarityPreview();
        }
        else if (options.PreviewSettings)
        {
            await window.PrepareSettingsPreviewAsync();
            await Task.Delay(6000);
        }
        await Task.Delay(1250);
        ExportPreview(window, options.PreviewPath);
        window.Close();
        Shutdown();
    }

    private static StartupOptions ReadOptions(string[] args)
    {
        string? previewPath = null;
        string? previewScenesPath = null;
        bool previewShots = false;
        bool previewBookmarks = false;
        bool previewSimilarity = false;
        bool previewSettings = false;
        string? previewHardToHearOriginalPath = null;
        string? previewHardToHearRelaxedPath = null;
        string? previewTranscriptPath = null;
        string? mediaPath = null;
        string? subtitlePath = null;
        bool resumeLast = false;
        bool clearQueue = false;
        bool openLibrary = false;
        bool openHistory = false;
        double? previewWidth = null;
        double? previewHeight = null;
        List<string> queuedMediaPaths = [];

        for (int index = 0; index < args.Length; index++)
        {
            switch (args[index].ToLowerInvariant())
            {
                case "--render-preview":
                    previewPath = Path.GetFullPath(ReadValue(args, ref index, "--render-preview"));
                    break;
                case "--preview-scenes":
                    previewScenesPath = Path.GetFullPath(ReadValue(args, ref index, "--preview-scenes"));
                    break;
                case "--preview-shots":
                    previewShots = true;
                    break;
                case "--preview-bookmarks":
                    previewBookmarks = true;
                    break;
                case "--preview-similarity":
                    previewSimilarity = true;
                    break;
                case "--preview-settings":
                    previewSettings = true;
                    break;
                case "--preview-hard-to-hear":
                    previewHardToHearOriginalPath = Path.GetFullPath(ReadValue(args, ref index, "--preview-hard-to-hear"));
                    previewHardToHearRelaxedPath = Path.GetFullPath(ReadValue(args, ref index, "--preview-hard-to-hear"));
                    break;
                case "--preview-transcript":
                    previewTranscriptPath = Path.GetFullPath(ReadValue(args, ref index, "--preview-transcript"));
                    break;
                case "--open-media":
                    mediaPath = Path.GetFullPath(ReadValue(args, ref index, "--open-media"));
                    break;
                case "--subtitle":
                    subtitlePath = Path.GetFullPath(ReadValue(args, ref index, "--subtitle"));
                    break;
                case "--resume-last":
                    resumeLast = true;
                    break;
                case "--queue-media":
                    queuedMediaPaths.Add(Path.GetFullPath(ReadValue(args, ref index, "--queue-media")));
                    break;
                case "--clear-queue":
                    clearQueue = true;
                    break;
                case "--open-library":
                    openLibrary = true;
                    break;
                case "--open-history":
                    openHistory = true;
                    break;
                case "--preview-width":
                    previewWidth = ReadPreviewDimension(args, ref index, "--preview-width");
                    break;
                case "--preview-height":
                    previewHeight = ReadPreviewDimension(args, ref index, "--preview-height");
                    break;
                default:
                    // A bare file path is what Windows passes for "Open with" and drag-onto-the-icon.
                    if (!args[index].StartsWith("--", StringComparison.Ordinal) && File.Exists(args[index]))
                    {
                        string barePath = Path.GetFullPath(args[index]);
                        if (mediaPath is null)
                        {
                            mediaPath = barePath;
                        }
                        else
                        {
                            queuedMediaPaths.Add(barePath);
                        }
                        break;
                    }
                    throw new ArgumentException($"Unknown argument: {args[index]}");
            }
        }

        if (previewPath is not null && mediaPath is not null)
        {
            throw new ArgumentException("--render-preview cannot be combined with --open-media.");
        }

        if (subtitlePath is not null && mediaPath is null)
        {
            throw new ArgumentException("--subtitle requires --open-media.");
        }

        if (resumeLast && (previewPath is not null || mediaPath is not null))
        {
            throw new ArgumentException("--resume-last cannot be combined with --render-preview or --open-media.");
        }

        if ((previewWidth is not null || previewHeight is not null) && previewPath is null)
        {
            throw new ArgumentException("--preview-width and --preview-height require --render-preview.");
        }

        if (previewScenesPath is not null && previewPath is null)
        {
            throw new ArgumentException("--preview-scenes requires --render-preview.");
        }

        if (previewShots && previewScenesPath is null)
        {
            throw new ArgumentException("--preview-shots requires --preview-scenes.");
        }

        if (previewBookmarks && previewScenesPath is null)
        {
            throw new ArgumentException("--preview-bookmarks requires --preview-scenes.");
        }
        if (previewShots && previewBookmarks)
        {
            throw new ArgumentException("--preview-shots and --preview-bookmarks cannot be combined.");
        }

        if (previewTranscriptPath is not null && previewPath is null)
        {
            throw new ArgumentException("--preview-transcript requires --render-preview.");
        }

        if (previewTranscriptPath is not null && previewScenesPath is not null)
        {
            throw new ArgumentException("--preview-transcript cannot be combined with --preview-scenes.");
        }

        if (previewSimilarity && previewPath is null)
        {
            throw new ArgumentException("--preview-similarity requires --render-preview.");
        }

        if (previewSimilarity && (previewScenesPath is not null || previewTranscriptPath is not null))
        {
            throw new ArgumentException("--preview-similarity cannot be combined with another preview surface.");
        }

        if (previewSettings && previewPath is null)
        {
            throw new ArgumentException("--preview-settings requires --render-preview.");
        }

        if (previewSettings && (previewScenesPath is not null || previewTranscriptPath is not null || previewSimilarity))
        {
            throw new ArgumentException("--preview-settings cannot be combined with another preview surface.");
        }

        if (previewHardToHearOriginalPath is not null && previewPath is null)
        {
            throw new ArgumentException("--preview-hard-to-hear requires --render-preview.");
        }

        if (previewHardToHearOriginalPath is not null &&
            (previewScenesPath is not null || previewTranscriptPath is not null || previewSimilarity || previewSettings))
        {
            throw new ArgumentException("--preview-hard-to-hear cannot be combined with another preview surface.");
        }

        if (openLibrary && openHistory)
        {
            throw new ArgumentException("--open-library and --open-history cannot be combined.");
        }

        return new StartupOptions(
            previewPath,
            previewScenesPath,
            previewShots,
            previewBookmarks,
            previewSimilarity,
            previewSettings,
            previewHardToHearOriginalPath,
            previewHardToHearRelaxedPath,
            previewTranscriptPath,
            mediaPath,
            subtitlePath,
            resumeLast,
            clearQueue,
            openLibrary,
            openHistory,
            previewWidth,
            previewHeight,
            queuedMediaPaths);
    }

    private static string ReadValue(string[] args, ref int index, string argument)
    {
        if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]))
        {
            throw new ArgumentException($"{argument} requires a path.");
        }

        return args[index];
    }

    private static double ReadPreviewDimension(string[] args, ref int index, string argument)
    {
        string value = ReadValue(args, ref index, argument);
        if (!double.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out double dimension) ||
            dimension <= 0)
        {
            throw new ArgumentException($"{argument} requires a positive number.");
        }

        return dimension;
    }

    private static void ExportPreview(Window window, string outputPath)
    {
        window.UpdateLayout();
        DpiScale dpi = VisualTreeHelper.GetDpi(window);
        int width = Math.Max(1, checked((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX)));
        int height = Math.Max(1, checked((int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY)));

        RenderTargetBitmap bitmap = new(
            width,
            height,
            96 * dpi.DpiScaleX,
            96 * dpi.DpiScaleY,
            PixelFormats.Pbgra32);
        bitmap.Render(window);

        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(outputPath);
        encoder.Save(stream);
    }
}
