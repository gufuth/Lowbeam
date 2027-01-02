using Lowbeam.App;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;

namespace Lowbeam.AcceptanceTests;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0].Equals("--live-translate", StringComparison.Ordinal))
        {
            string frenchSrt = """
                1
                00:00:03,360 --> 00:00:06,714
                Non je veux pas te faire mal

                2
                00:01:09,890 --> 00:01:11,190
                Tu fais que du bien

                3
                00:01:54,193 --> 00:01:58,470
                Je vais faire ça encore et je vais venir

                4
                00:03:00,053 --> 00:03:02,715
                Si tu peux faire ça

                5
                00:03:03,333 --> 00:03:04,853
                Tu peux faire ça encore
                """;
            string translated = LocalLlmTranslationService.TranslateSrtAsync(
                frenchSrt,
                "live_french_test.mp4",
                (pct, msg) => Console.WriteLine($"[{pct:0}%] {msg}"),
                CancellationToken.None).GetAwaiter().GetResult();
            TimedTextDocument doc = TimedTextService.ParseSubRipText(translated);
            Require(doc.Cues.Count == 5, $"Expected 5 translated cues, got {doc.Cues.Count}");
            Console.WriteLine(translated);
            return 0;
        }
        if (args.Length == 1 && args[0].Equals("--register-installed-transcription", StringComparison.Ordinal))
        {
            LocalTranscriptionRuntimeStore store = new();
            LocalTranscriptionAdmission? admission = store.TryLoad() ?? store.TryRegisterInstalledDefault();
            Console.WriteLine(admission?.Summary ?? "Installed local transcription runtime was not found.");
            return admission?.Ready == true ? 0 : 1;
        }
        if (args.Length is 2 or 3 && args[0].Equals("--verify-installed-transcription", StringComparison.Ordinal))
        {
            LocalTranscriptionRuntimeStore store = new();
            LocalTranscriptionAdmission? admission = store.TryLoad() ?? store.TryRegisterInstalledDefault();
            if (admission?.Ready != true)
            {
                Console.Error.WriteLine(admission?.Summary ?? "Installed local transcription runtime was not found.");
                return 1;
            }

            LocalTranscriptionService service = new(
                Path.Combine(Path.GetTempPath(), "Lowbeam.InstalledTranscriptionProof"),
                FfmpegRuntimeValidator.Validate(),
                admission.Manifest,
                new WhisperCppTranscriptionWorker());
            // A third word "voices" writes the subtitles from the voices alone (music taken out first).
            LocalTranscriptionResult result = service.GenerateAsync(
                args[1],
                new LocalTranscriptionOptions(RemoveMusic: Environment.GetCommandLineArgs().Contains("voices")))
                .GetAwaiter().GetResult();
            Console.WriteLine($"{result.EngineId} {result.EngineVersion} · {result.ModelName} · cache={result.FromCache}");
            Console.WriteLine(result.Document.SourcePath);
            Console.WriteLine(string.Join(Environment.NewLine, result.Document.Cues.Select(cue => $"{cue.TimeLabel}  {cue.Text}")));
            return 0;
        }
        if (args.Length == 1 && args[0].Equals("--verify-video-compare", StringComparison.Ordinal))
        {
            VideoCompareRuntimeValidation result = VideoCompareRuntimeValidator.Validate();
            Console.WriteLine(result.Summary);
            Console.WriteLine(result.Version);
            Console.WriteLine(result.ExecutablePath);
            return result.Ready ? 0 : 1;
        }
        if (args.Length == 1 && args[0].Equals("--verify-video-similarity", StringComparison.Ordinal))
        {
            VideoSimilarityRuntimeValidation result = VideoSimilarityRuntimeValidator.Validate();
            Console.WriteLine(result.Summary);
            Console.WriteLine(result.Version);
            Console.WriteLine(result.ExecutablePath);
            return result.Ready ? 0 : 1;
        }
        if (args.Length == 1 && args[0].Equals("--verify-nvenc", StringComparison.Ordinal))
        {
            NvencRuntimeValidation result = NvencRuntimeValidator.Validate();
            Console.WriteLine(result.Summary);
            Console.WriteLine(result.Version);
            Console.WriteLine(result.ExecutablePath);
            return result.Ready ? 0 : 1;
        }
        if (args.Length == 2 && args[0].Equals("--verify-nvenc-preview", StringComparison.Ordinal))
        {
            NvencPreviewResult result = new NvencEnhancedCopyService()
                .CreatePreviewAsync(args[1]).GetAwaiter().GetResult();
            Console.WriteLine(result.Summary);
            Console.WriteLine(result.OutputPath);
            return 0;
        }
        if (args.Length == 4 && args[0].Equals("--verify-darkir-copy", StringComparison.Ordinal))
        {
            DarkIrResult result = new DarkIrCopyService().CreateAsync(
                args[1],
                double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture),
                "proof",
                CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine(result.Summary + " " + result.DurationSeconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "s");
            Console.WriteLine(result.OutputPath);
            return 0;
        }
        if (args.Length == 4 && args[0].Equals("--verify-darkir-cancel", StringComparison.Ordinal))
        {
            using CancellationTokenSource darkCancel = new();
            darkCancel.CancelAfter(TimeSpan.FromSeconds(double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture)));
            try
            {
                DarkIrResult cancelled = new DarkIrCopyService().CreateAsync(args[1], 0, double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture), "cancelproof", darkCancel.Token).GetAwaiter().GetResult();
                Console.WriteLine("NOT CANCELLED: " + cancelled.Summary);
                return 1;
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("Cancelled cleanly.");
                return 0;
            }
        }
        if (args.Length == 3 && args[0].Equals("--verify-nvenc-cancel", StringComparison.Ordinal))
        {
            string jobsRoot = Path.GetFullPath(args[2]);
            Directory.CreateDirectory(jobsRoot);
            using CancellationTokenSource cancellation = new();
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(1));
            try
            {
                _ = new NvencEnhancedCopyService(jobsRoot)
                    .CreatePreviewAsync(args[1], durationSeconds: 60, cancellationToken: cancellation.Token)
                    .GetAwaiter().GetResult();
                Console.Error.WriteLine("NVEncC cancellation proof unexpectedly completed.");
                return 1;
            }
            catch (OperationCanceledException)
            {
                bool clean = !Directory.EnumerateFileSystemEntries(jobsRoot).Any();
                Console.WriteLine(clean
                    ? "NVEncC preview cancelled and removed its owned partial job."
                    : "NVEncC preview cancelled but left owned partial state.");
                return clean ? 0 : 1;
            }
        }
        if (args.Length == 2 && args[0].Equals("--verify-video-similarity-scan", StringComparison.Ordinal))
        {
            VideoSimilarityService service = new();
            VideoSimilarityScanResult result = service.ScanAsync(
                new VideoSimilarityScanRequest([args[1]], IncludeSubdirectories: false)).GetAwaiter().GetResult();
            Console.WriteLine(result.Summary);
            Console.WriteLine(result.ResultsPath);
            foreach (VideoSimilarityGroup group in result.Groups)
            {
                Console.WriteLine($"{group.Id}: {string.Join(" | ", group.Items.Select(item => Path.GetFileName(item.Path)))}");
            }
            return 0;
        }
        if (args.Length == 3 && args[0].Equals("--verify-video-similarity-cancel", StringComparison.Ordinal))
        {
            string jobsRoot = Path.GetFullPath(args[2]);
            Directory.CreateDirectory(jobsRoot);
            using CancellationTokenSource cancellation = new();
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(1));
            try
            {
                VideoSimilarityService service = new(jobsRoot);
                _ = service.ScanAsync(
                    new VideoSimilarityScanRequest([args[1]], IncludeSubdirectories: false),
                    cancellation.Token).GetAwaiter().GetResult();
                Console.Error.WriteLine("Similarity cancellation proof unexpectedly completed.");
                return 1;
            }
            catch (OperationCanceledException)
            {
                bool clean = !Directory.EnumerateFileSystemEntries(jobsRoot).Any();
                Console.WriteLine(clean
                    ? "Similarity scan cancelled and removed its owned partial job."
                    : "Similarity scan cancelled but left owned partial state.");
                return clean ? 0 : 1;
            }
        }
        if (args.Length == 3 && args[0].Equals("--verify-hard-to-hear-matrix", StringComparison.Ordinal))
        {
            return VerifyHardToHearMatrix(args[1], args[2]);
        }

        (string Name, Action Test)[] tests =
        [
            ("playlist round trip", PlaylistRoundTrip),
            ("playlist folders round trip and migrate", PlaylistFoldersRoundTripAndMigrate),
            ("playlist folder move preserves identity", PlaylistFolderMovePreservesIdentity),
            ("Up Next removal undo preserves identity and order", QueueRemovalUndoPreservesIdentityAndOrder),
            ("workbench accessibility metadata", WorkbenchAccessibilityMetadata),
            ("keyboard slider commit keys", KeyboardSliderCommitKeys),
            ("SRT ingest and contextual search", SrtIngestAndContextualSearch),
            ("WebVTT ingest and metadata skip", WebVttIngestAndMetadataSkip),
            ("timed text fails bounded and honest", TimedTextFailsBoundedAndHonest),
            ("local transcription caches verified output", LocalTranscriptionCachesVerifiedOutput),
            ("local transcription separates language choices", LocalTranscriptionSeparatesLanguageChoices),
            ("hard-to-hear review preserves original and alternative", HardToHearReviewPreservesOriginalAndAlternative),
            ("hard-to-hear invalid output becomes unclear", HardToHearInvalidOutputBecomesUnclear),
            ("hard-to-hear edited copy preserves range and sources", HardToHearEditedCopyPreservesRangeAndSources),
            ("Windows Open with registration is reversible and default-safe", WindowsOpenWithRegistrationIsReversibleAndDefaultSafe),
            ("local transcription rejects changed model", LocalTranscriptionRejectsChangedModel),
            ("local transcription runtime manifest round trip", LocalTranscriptionRuntimeManifestRoundTrip),
            ("local transcription cancellation starts clean", LocalTranscriptionCancellationStartsClean),
            ("missing item honesty", MissingItemHonesty),
            ("changed item honesty", ChangedItemHonesty),
            ("playlist name validation", PlaylistNameValidation),
            ("duplicate suppression", DuplicateSuppression),
            ("recent history round trip", RecentHistoryRoundTrip),
            ("recent history fail-honest", RecentHistoryFailHonest),
            ("playlist moved-file relink", PlaylistMovedFileRelink),
            ("recent moved-file relink", RecentMovedFileRelink),
            ("pinned scene tools admitted", PinnedSceneToolsAdmitted),
            ("missing scene tools fail closed", MissingSceneToolsFailClosed),
            ("scene timestamps evenly span media", SceneTimestampsEvenlySpanMedia),
            ("scene thumbnails generate and reuse cache", SceneThumbnailsGenerateAndReuseCache),
            ("scene generation cancels cleanly", SceneGenerationCancelsCleanly),
            ("shot boundaries detect and segment", ShotBoundariesDetectAndSegment),
            ("shot thumbnails preserve detected positions", ShotThumbnailsPreserveDetectedPositions),
            ("bookmarks round trip with stable identity", BookmarksRoundTripWithStableIdentity),
            ("bookmark duplicate suppression", BookmarkDuplicateSuppression),
            ("bookmark fail-honest relink", BookmarkFailHonestRelink),
            ("bookmark notes and ranges round trip", BookmarkNotesAndRangesRoundTrip),
            ("legacy bookmarks migrate to annotation schema", LegacyBookmarksMigrateToAnnotationSchema),
            ("bookmark editor accessibility metadata", BookmarkEditorAccessibilityMetadata),
            ("Lowbeam v2 SOTA vision models hydrated", SotaVisionModelsHydrated),
            ("video comparison launch preserves identity", VideoComparisonLaunchPreservesIdentity),
            ("missing video comparison runtime fails closed", MissingVideoComparisonRuntimeFailsClosed),
            ("Lowbeam v2 SOTA audio models hydrated", SotaAudioModelsHydrated),
            ("video similarity launch is review only and bounded", VideoSimilarityLaunchIsReviewOnlyAndBounded),
            ("video similarity results preserve review identity", VideoSimilarityResultsPreserveReviewIdentity),
            ("missing video similarity runtime fails closed", MissingVideoSimilarityRuntimeFailsClosed),
            ("Lowbeam v2 ToolHealthService reports all core runtimes ready", ToolHealthReportsAllCoreRuntimesReady),
            ("NVEncC preview is bounded and non-destructive", NvencPreviewIsBoundedAndNonDestructive),
            ("saved range binds preview and comparison identity", SavedRangeBindsPreviewAndComparisonIdentity),
            ("missing NVEncC runtime fails closed", MissingNvencRuntimeFailsClosed),
            ("MediaRegistry covers all formats and expands folders", MediaRegistryCoversAllFormatsAndExpandsFolders),
            ("DurableFile concurrent writes and corrupt quarantine", DurableFileConcurrentWritesAndCorruptQuarantine),
            ("GpuJobCoordinator serializes and cancels process tree", GpuJobCoordinatorSerializesAndCancelsProcessTree),
            ("ToolHealthService reports honest environment", ToolHealthServiceReportsHonestEnvironment),
            ("LlmBatchTranslationParser validates exact cue mapping", LlmBatchTranslationParserValidatesExactCueMapping),
            ("TranscriptionCacheKey separates music removal and translation", TranscriptionCacheKeySeparatesMusicRemovalAndTranslation),
            ("JobRow allows cancel when queued", JobRowAllowsCancelWhenQueued),
            ("SubtitleCleaner drops repetition loops", SubtitleCleanerDropsRepetitionLoops),
            ("ExifStripService strips JPEG and PNG metadata losslessly", ExifStripServiceStripsJpegAndPngMetadataLosslessly),
            ("ZoomBoxMath maps region and clamps bounds", ZoomBoxMathMapsRegionAndClampsBounds),
            ("MasterDesignV3 XAML tokens and layout contract", MasterDesignV3XamlTokensAndLayoutContract),
            ("LocalTranscriptionOptions supports independent language and translate", LocalTranscriptionOptionsSupportsIndependentLanguageAndTranslate),
            ("WaveformService extracts normalized peaks", WaveformServiceExtractsNormalizedPeaks),
            ("LowbeamPaths resolves Phase 5 hidden gem scripts", LowbeamPathsResolvesPhase5HiddenGemScripts),
            ("WindowsFileAssociation covers all 35 media extensions", WindowsFileAssociationCoversAll35MediaExtensions),
            ("Anime features and shaders are completely removed", AnimeFeaturesAndShadersAreCompletelyRemoved),
            ("TranscriptExportService formats txt srt md and json with speakers", TranscriptExportServiceFormatsAllFourWithSpeakers),
            ("SilenceDetectionService parses and removes dead air non-destructively", SilenceDetectionServiceParsesAndRemovesDeadAir),
            ("LocalLlmTranslationService prefers cuda12 2.84.0 backend", LocalLlmPrefersCuda12Backend),
            ("MpvEngine switches media cleanly after stem filter and rapid reopen", MpvEngineSwitchesMediaCleanlyAfterStemFilter),
            ("PictureBlendService blends original and restored at 0 50 and 100 percent", PictureBlendServiceBlendsCorrectly),
            ("MpvEngine ParseUserConf filters comments blanks and unsafe keys", MpvEngineParseUserConfWorks),
            ("LocalTranscriptionEngine and CleanAudio separate cache keys", LocalTranscriptionEngineAndCleanAudioSeparateCacheKeys),
            ("SingleInstanceBridge batches multi-select paths over named pipe", SingleInstanceBridgeBatchesMultiSelectOverPipe),
            ("App.xaml ComboBox template uses PART_Popup", AppXamlComboBoxTemplateUsesPartPopup),
            ("MusicOffCacheFolder separates stem engines", MusicOffCacheFolderSeparatesStemEngines),
            ("SingleInstanceBridge rapid cancel and dispose has no ObjectDisposedException", SingleInstanceBridgeRapidCancelDisposeHasNoExceptions),
            ("LockedTranscriptStore locks toggles and unlocks subtitles", LockedTranscriptStoreRoundTripAndToggle),
            ("GeminiApiKeyStore encrypts and decrypts via Windows DPAPI", GeminiApiKeyStoreDpapiRoundTrip),
            ("Sound Mode exposes full subtitle parity controls and helpers", SoundModeSubtitleParityAndHelpersWork),
            ("SoundEventTagger detects and paces human SDH sound cues", SoundEventTaggerSdhPacingWorks),
            ("Kandinsky ImageSR 2.0 Pictures Mode wiring and helpers work", KandinskyImageSrPicturesWiringWorks),
            ("Pictures Mode UX upgrade controls and metadata formatter work", PicturesModeUxUpgradeWorks),
            ("Folder navigation and Windows natural sort order work across videos, audio, and images", FolderNavigationAndNaturalSortWork),
            ("Large photo folders, VideoSurfaceHost drop hook, and transport Next/Prev tooltips work", PicturesExplicitBatchAndLargeFolderNavigationWork),
            ("VideoSurfaceHost accepts real COM OLE CF_HDROP and WM_DROPFILES drops", VideoSurfaceHostAcceptsOleAndWmDropFiles),
            ("Queue return honesty, PageDown/Up suppression, and dropped photo batch preservation helpers exist", PlayQueueEntryAndPictureBatchPreservationChecks),
            ("Phase 2 UI bleed-through, Scenes gating, ToolRow clipping, and MossFormer2 chunking checks pass", Phase2UiVisualsAndMossFormerChecks),
            ("CloudGpuSettingsStore round-trips and defaults to local", CloudGpuSettingsStoreRoundTripsAndDefaultsToLocal),
            ("CloudGpuService parses real rclone progress lines", CloudGpuRcloneProgressParserHandlesRealStatsLines),
            ("CloudGpu notebook and UI controls meet contracts", CloudGpuNotebookAndUiControlsMeetContracts),
            ("Phase 3 vocal clarity, multi-language ASR, Qwen3-ASR, and Watch Text tab checks pass", Phase3VocalClarityAndSubtitlesChecks),
            ("Phase 4 AI enhance fixes, white balance, color-cast auto-fix, video repair, FastDVDnet, and RealPLKSR checks pass", Phase4EnhanceColorRepairAndDenoiseChecks),
            ("Audit runtime checks: libmpv whitebalance shader, Qwen3/stem cache keys, 5 stem normalizers, untrunc _fixed guard, full FFmpeg filter", AuditRuntimeBehaviorChecks),
            ("Subtitle quiet speech & fast speech pipeline regression checks", SubtitleQuietAndFastSpeechRegressionChecks),
            ("Option B: VideoRepair diagnosis/speed, unified range markers, Audio/Video split, and SeedVR2 3B checks", OptionBVidRepairMarkersAndSeedVr2Checks),
            ("Unified Master Plan Run 1 (Phases 0-2): Win32 JobObject, MpvEngine AF/NightMode/SplitWipe, Zero-PNG SPAN-ldl pipe, LavaSR 48kHz, DarkIR frame preview, and UI contracts", MasterPlanRun1Phases0To2Checks),
            ("Unified Master Plan Run 2 (Phases 3-5): SeedVR2 512px tuning, packet keyframes, fused Silero VAD, colored waveform, 6+2 translation, chunked chapters, Gemini cost guard, Live Voice Rescue & Blue-vs-Gold UI", MasterPlanRun2Phases3To5Checks),
            ("Singing removal (Bandit+ DnR default + Unison 2-pass), 3-hour cap, single-flight stem harmony & wrapped layman tooltips", SingingRemovalUnisonThreeHourCapAndWrappedTooltipsChecks),
            ("SeedVR2 multi-chunk progress, cross-window GPU lock status, RepeatButton frame-step & Trim Studio draggable handles", SeedVr2ProgressRepeatFrameAndTrimStudioChecks),
            ("Wave 1 adversarial audit fixes: streaming 48kHz stem separation, LavaSR non-MP4, feathered Spandrel, seek latch, Gemini guard & non-overlapping Trim Studio", Wave1AdversarialAuditHardeningChecks),
            ("Wave 2 & 3 elite features: Smart Cut, J/K/L shuttle, A-B Loop, Mini-Player PiP, FFmpeg vidstab stabilize, GIF/WebP, Crisp Live shader, Split Wipe slider & SAM 2.1 tracking", Wave2And3EliteFeaturesChecks),
            ("Meta SAM-Audio Lite integration, SeedVR2 3B FP8 face-quality fix & post-deploy audit hardening", SamAudioSeedVr2Fp8AndAuditHardeningChecks),
            ("Studio superpowers (CodeFormer, SAM 2.1 FX, MatAnyone 2, Depth Bokeh, Qwen3-TTS Dub/Swap, OmniGen, HDR->SDR) & UI overhaul", StudioSuperpowersAndUiOverhaulChecks),
            ("Final Lock Pass: rotated video pipe, Gemini VoiceDub cost guard, workflow lock, close cleanup, ToolHealth & pinned Studio UI", FinalLockPassAuditHardeningChecks),
            ("Tracks 1 & 2 Hardening: rotating LowbeamLog, stall watchdog, full cross-tool harmony, Look carry-over & whole-app UI de-clunk", Tracks1And2HardeningLogsHarmonyAndUiChecks),
            ("360 Plan Phase 1: HDR shaders, :0.0 log format, LRU cache protecting Locked subs, LLM multiline/<think>, mpv observe_property & child subclass", Master360Phase1HardeningChecks),
            ("360 Plan Phases 2-6: QoL/PerFileState/Presets, Shaders/3D LUT/VMAF, Harmonic Audio/alass/Stem-Fission, Pictures 1:1 Pan-Zoom/Geometry/Dedupe, Parallel Cloud GPU", Master360Phases2To6Checks)
        ];
        EnsureVideoFixturesExist();
        int failures = 0;
        foreach ((string name, Action test) in tests)
        {
            try
            {
                test();
                Console.WriteLine($"PASS  {name}");
            }
            catch (Exception exception)
            {
                failures++;
                Console.Error.WriteLine($"FAIL  {name}: {exception.Message}");
            }
        }

        Console.WriteLine($"{tests.Length - failures}/{tests.Length} acceptance checks passed.");
        return failures == 0 ? 0 : 1;
    }

    private static void PlaylistRoundTrip() => WithTestRoot(root =>
    {
        string first = CreateMedia(root, "first.mp4", [1, 2, 3]);
        string second = CreateMedia(root, "second.mkv", [4, 5, 6, 7]);
        StudioPlaylist playlist = PlaylistStore.Create(
            "Evening set",
            [
                QueueStateStore.CreateEntry(first, null),
                QueueStateStore.CreateEntry(second, null)
            ]);
        PlaylistStore store = new(root);

        store.Save([playlist]);
        StudioPlaylist loaded = Single(store.TryLoad(), "one saved playlist");

        Require(loaded.Name == "Evening set", "playlist name changed during round trip");
        Require(loaded.Items.Select(item => item.MediaPath).SequenceEqual([first, second]), "item order changed");
        Require(loaded.Items.All(item => item.Availability == PlaylistItemAvailability.Ready), "ready items did not reload ready");
        Require(!File.Exists(store.StatePath + ".tmp"), "temporary save file remained after success");
    });

    private static void PlaylistFoldersRoundTripAndMigrate() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "foldered.mp4", [1, 2, 3]);
        PlaylistStore store = new(root);
        StudioPlaylist foldered = PlaylistStore.Create(
            "Reference",
            [QueueStateStore.CreateEntry(media, null)],
            "Film school");
        store.Save([foldered]);

        StudioPlaylist loaded = Single(store.TryLoad(), "one foldered playlist");
        Require(loaded.Folder == "Film school", "playlist folder changed during round trip");

        Guid legacyId = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        File.WriteAllText(
            store.StatePath,
            $$"""
            {
              "schemaVersion": 1,
              "playlists": [
                {
                  "id": "{{legacyId}}",
                  "name": "Legacy list",
                  "items": [],
                  "createdAt": "{{now:O}}",
                  "updatedAt": "{{now:O}}"
                }
              ],
              "savedAt": "{{now:O}}"
            }
            """);

        StudioPlaylist migrated = Single(store.TryLoad(), "one legacy playlist");
        Require(
            migrated.Folder == PlaylistStore.DefaultFolderName,
            "legacy playlist was not migrated to Unfiled");
    });

    private static void PlaylistFolderMovePreservesIdentity() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "identity.mp4", [4, 5, 6]);
        StudioPlaylist original = PlaylistStore.Create(
            "Watchlist",
            [QueueStateStore.CreateEntry(media, null)],
            "Inbox");
        StudioPlaylist moved = PlaylistStore.MoveToFolder(original, "Favorites");

        Require(moved.Id == original.Id, "folder move changed durable playlist identity");
        Require(moved.Items.Select(item => item.Id).SequenceEqual(original.Items.Select(item => item.Id)), "folder move changed item identity or order");
        Require(moved.Folder == "Favorites", "folder move did not normalize the destination");
        Require(
            PlaylistStore.HasNameConflict([original], "Watchlist", "Inbox"),
            "same-folder duplicate was not detected");
        Require(
            !PlaylistStore.HasNameConflict([original], "Watchlist", "Favorites"),
            "same playlist name was incorrectly blocked across folders");

        bool rejected = false;
        try
        {
            PlaylistStore.NormalizeFolder(new string('x', 61));
        }
        catch (ArgumentException)
        {
            rejected = true;
        }

        Require(rejected, "overlong folder name was accepted");
    });

    private static void QueueRemovalUndoPreservesIdentityAndOrder() => WithTestRoot(root =>
    {
        StudioQueueEntry first = QueueStateStore.CreateEntry(CreateMedia(root, "first-undo.mp4", [1]), null);
        StudioQueueEntry second = QueueStateStore.CreateEntry(CreateMedia(root, "second-undo.mp4", [2]), null);
        List<StudioQueueEntry> queue = [first, second];
        QueueUndoBuffer undo = new();
        queue.Remove(first);
        undo.Capture(first, 0);

        StudioQueueEntry? restored = undo.Restore(queue);

        Require(restored?.Id == first.Id, "undo changed the queue item identity");
        Require(queue.Select(item => item.Id).SequenceEqual([first.Id, second.Id]), "undo did not restore queue order");
        Require(!undo.CanUndo, "undo remained available after restoration");
    });

    private static void WorkbenchAccessibilityMetadata()
    {
        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                MainWindow window = new(persistStartupQueue: false);
                foreach (string fieldName in new[]
                {
                    "NowPlayingRailButton",
                    "LibraryRailButton",
                    "QueueRailButton",
                    "ScenesRailButton",
                    "HistoryRailButton",
                    "TranscriptRailButton",
                    "SettingsRailButton",
                    "QueueList",
                    "UndoQueueButton",
                    "PlaylistFolderList",
                    "RefreshLibraryButton",
                    "PlaylistList",
                    "PlaylistItemsList",
                    "PlaylistItemActionButton",
                    "FindSimilarVideosButton",
                    "SimilarityScanButton",
                    "CancelSimilarityScanButton",
                    "SimilarityGroupsList",
                    "SimilarityItemsList",
                    "PlaySimilarityItemButton",
                    "RangeBookmarkButton",
                    "CancelRangeButton",
                    "BookmarkActionsButton",
                    "CreateEnhancedPreviewMenuItem",
                    "CancelEnhancedPreviewMenuItem",
                    "CompareEnhancedPreviewMenuItem",
                    "TranscriptSearchTextBox",
                    "TranscriptResultsList",
                    "TranscriptLanguageButton",
                    "HardToHearButton",
                    "HardToHearOriginalText",
                    "HardToHearRelaxedText",
                    "MarkOriginalUnclearButton",
                    "ExportOriginalReviewButton",
                    "MarkRelaxedUnclearButton",
                    "ExportRelaxedReviewButton",
                    "GenerateTranscriptButton",
                    "GoToTranscriptButton",
                    "RegisterFileAssociationButton",
                    "RemoveFileAssociationButton",
                    "OpenWindowsDefaultsButton",
                    "TimelineSlider",
                    "VolumeSlider",
                    "MuteButton",
                    "PlayPauseButton"
                })
                {
                    FrameworkElement element = GetWindowElement(window, fieldName);
                    Require(
                        !string.IsNullOrWhiteSpace(AutomationProperties.GetName(element)),
                        $"{fieldName} has no accessible name");
                }

                Require(
                    !string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(
                        GetWindowElement(window, "TimelineSlider"))),
                    "timeline slider has no keyboard guidance");
                Require(
                    !string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(
                        GetWindowElement(window, "VolumeSlider"))),
                    "volume slider has no keyboard guidance");
                foreach (string fieldName in new[]
                {
                    "ConnectionText",
                    "ActionStatusText",
                    "LibraryStatusText",
                    "SimilarityStatusText",
                    "RecentStatusText",
                    "ScenesStatusText",
                    "TranscriptStatusText",
                    "SettingsStatusText"
                })
                {
                    Require(
                        AutomationProperties.GetLiveSetting(GetWindowElement(window, fieldName)) ==
                            AutomationLiveSetting.Polite,
                        $"{fieldName} is not a polite live region");
                }

                window.Close();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }
    }

    private static FrameworkElement GetWindowElement(object window, string fieldName)
    {
        FieldInfo? field = window.GetType().GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return field?.GetValue(window) as FrameworkElement ??
            throw new InvalidOperationException($"WPF field {fieldName} was not found");
    }

    private static void KeyboardSliderCommitKeys()
    {
        foreach (Key key in new[]
        {
            Key.Left,
            Key.Right,
            Key.Up,
            Key.Down,
            Key.PageUp,
            Key.PageDown,
            Key.Home,
            Key.End
        })
        {
            Require(MainWindow.IsSliderCommitKey(key), $"{key} does not commit a slider action");
        }

        Require(!MainWindow.IsSliderCommitKey(Key.Tab), "Tab incorrectly commits a slider action");
        Require(!MainWindow.IsSliderCommitKey(Key.Enter), "Enter incorrectly commits a slider action");
    }

    private static void SrtIngestAndContextualSearch() => WithTestRoot(root =>
    {
        string path = Path.Combine(root, "dialogue.srt");
        File.WriteAllText(
            path,
            """
            1
            00:00:01,250 --> 00:00:02,500
            <i>Hello &amp; welcome</i>

            2
            00:00:03,000 --> 00:00:04,250
            This is Lowbeam.

            3
            00:00:05,500 --> 00:00:06,750
            Search finds this moment.
            """,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        TimedTextDocument document = TimedTextService.Load(path);
        Require(document.Format == TimedTextFormat.SubRip, "SRT format was not identified");
        Require(document.Cues.Count == 3, "SRT cue count changed");
        Require(document.Cues[0].StartMilliseconds == 1_250, "SRT start time parsed incorrectly");
        Require(document.Cues[0].Text == "Hello & welcome", "SRT markup or entities were not normalized");
        TimedTextSearchHit hit = Single(
            TimedTextService.Search(document, "lowBEAM"),
            "one case-insensitive SRT search result");
        Require(hit.StartMilliseconds == 3_000, "search result lost cue timestamp identity");
        Require(hit.ContextText.Contains("Hello & welcome", StringComparison.Ordinal), "previous cue context missing");
        Require(hit.ContextText.Contains("Search finds this moment", StringComparison.Ordinal), "next cue context missing");
        Require(document.Availability == TimedTextAvailability.Ready, "unchanged SRT did not remain ready");

        File.AppendAllText(path, "\n");
        Require(document.Availability == TimedTextAvailability.Changed, "changed SRT was not detected");
    });

    private static void WebVttIngestAndMetadataSkip() => WithTestRoot(root =>
    {
        string path = Path.Combine(root, "captions.vtt");
        File.WriteAllText(
            path,
            """
            WEBVTT
            Kind: captions

            NOTE this block is private metadata
            It is not a cue.

            opening
            00:01.000 --> 00:02.500 align:start position:10%
            First line
            continues here

            00:03.000 --> 00:04.000
            Second cue
            """,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        TimedTextDocument document = TimedTextService.Load(path);
        Require(document.Format == TimedTextFormat.WebVtt, "WebVTT format was not identified");
        Require(document.Cues.Count == 2, "WebVTT metadata became a cue");
        Require(document.Cues[0].StartMilliseconds == 1_000, "WebVTT minute timestamp parsed incorrectly");
        Require(document.Cues[0].Text == "First line continues here", "multiline WebVTT cue was not normalized");
        Require(document.IgnoredBlockCount == 0, "valid WebVTT metadata was reported malformed");
    });

    private static void TimedTextFailsBoundedAndHonest() => WithTestRoot(root =>
    {
        string empty = Path.Combine(root, "empty.srt");
        File.WriteAllText(empty, "not a timed cue");
        RequireThrows<InvalidDataException>(
            () => TimedTextService.Load(empty),
            "malformed SRT was admitted");

        string unsupported = Path.Combine(root, "captions.ass");
        File.WriteAllText(unsupported, "[Script Info]");
        RequireThrows<NotSupportedException>(
            () => TimedTextService.Load(unsupported),
            "unsupported timed-text format was admitted");

        TimedTextCue[] cues = Enumerable.Range(0, 105)
            .Select(index => new TimedTextCue(index + 1, index * 1_000, index * 1_000 + 500, $"match {index}"))
            .ToArray();
        TimedTextDocument document = new(
            empty,
            TimedTextFormat.SubRip,
            1,
            DateTimeOffset.UtcNow,
            cues,
            0);
        Require(
            TimedTextService.Search(document, "match").Count == TimedTextService.MaximumSearchResults,
            "timed-text search exceeded its result cap");
        RequireThrows<ArgumentException>(
            () => TimedTextService.Search(document, new string('q', 121)),
            "overlong transcript query was admitted");
    });

    private static void LocalTranscriptionCachesVerifiedOutput() => WithTestRoot(root =>
    {
        string media = FindRepositoryFile(Path.Combine("artifacts", "foundation-8s.mp4"));
        string runtimeRoot = Path.Combine(root, "runtime");
        Directory.CreateDirectory(runtimeRoot);
        LocalTranscriptionWorkerManifest manifest = CreateTranscriptionManifest(runtimeRoot);
        DeterministicTranscriptionWorker worker = new();
        LocalTranscriptionService service = new(
            Path.Combine(root, "transcription"),
            FfmpegRuntimeValidator.Validate(),
            manifest,
            worker);

        LocalTranscriptionResult generated = service.GenerateAsync(media).GetAwaiter().GetResult();
        LocalTranscriptionResult cached = service.GenerateAsync(media).GetAwaiter().GetResult();

        Require(!generated.FromCache, "first local transcription incorrectly reported a cache hit");
        Require(cached.FromCache, "second local transcription did not reuse verified output");
        Require(worker.RunCount == 1, "verified transcript cache reran the worker");
        Require(generated.Document.Cues.Count == 2, "generated transcript did not pass through timed-text validation");
        Require(generated.Document.Cues[1].Text == "Lowbeam keeps media local.", "generated transcript text changed");
        Require(!Directory.Exists(Path.Combine(root, "transcription", "Jobs")) ||
            !Directory.EnumerateFileSystemEntries(Path.Combine(root, "transcription", "Jobs")).Any(),
            "completed transcription left job artifacts");

        File.AppendAllText(generated.Document.SourcePath, "tampered");
        LocalTranscriptionResult repaired = service.GenerateAsync(media).GetAwaiter().GetResult();
        Require(!repaired.FromCache, "tampered transcript was trusted as a cache hit");
        Require(worker.RunCount == 2, "tampered transcript did not rerun the local worker");
    });

    private static void LocalTranscriptionRejectsChangedModel() => WithTestRoot(root =>
    {
        string runtimeRoot = Path.Combine(root, "runtime");
        Directory.CreateDirectory(runtimeRoot);
        LocalTranscriptionWorkerManifest manifest = CreateTranscriptionManifest(runtimeRoot);
        File.AppendAllBytes(manifest.ModelPath, [0x7F]);

        LocalTranscriptionAdmission admission = LocalTranscriptionWorkerValidator.Validate(manifest);

        Require(!admission.Ready, "changed transcription model was admitted");
        Require(admission.Summary.Contains("size", StringComparison.OrdinalIgnoreCase),
            "changed model failure did not explain the mismatch");
    });

    private static void LocalTranscriptionSeparatesLanguageChoices() => WithTestRoot(root =>
    {
        string media = FindRepositoryFile(Path.Combine("artifacts", "foundation-8s.mp4"));
        string runtimeRoot = Path.Combine(root, "runtime");
        Directory.CreateDirectory(runtimeRoot);
        DeterministicTranscriptionWorker worker = new();
        LocalTranscriptionService service = new(
            Path.Combine(root, "transcription"),
            FfmpegRuntimeValidator.Validate(),
            CreateTranscriptionManifest(runtimeRoot),
            worker);

        LocalTranscriptionResult english = service.GenerateAsync(
            media,
            new LocalTranscriptionOptions(LocalTranscriptionLanguage.English)).GetAwaiter().GetResult();
        LocalTranscriptionResult spanish = service.GenerateAsync(
            media,
            new LocalTranscriptionOptions(LocalTranscriptionLanguage.Spanish)).GetAwaiter().GetResult();
        LocalTranscriptionResult englishCached = service.GenerateAsync(
            media,
            new LocalTranscriptionOptions(LocalTranscriptionLanguage.English)).GetAwaiter().GetResult();

        Require(worker.RunCount == 2, "language-specific transcript caches were conflated or rerun");
        Require(english.Language == LocalTranscriptionLanguage.English &&
            spanish.Language == LocalTranscriptionLanguage.Spanish,
            "explicit transcription language was not retained");
        Require(englishCached.FromCache, "explicit-language transcript did not reuse its own cache");
        Require(worker.Options.Select(option => option.LanguageCode).SequenceEqual(["en", "es"]),
            "worker did not receive exact English and Spanish language codes");
    });

    private static void HardToHearReviewPreservesOriginalAndAlternative() => WithTestRoot(root =>
    {
        string media = FindRepositoryFile(Path.Combine("artifacts", "foundation-8s.mp4"));
        string runtimeRoot = Path.Combine(root, "runtime");
        Directory.CreateDirectory(runtimeRoot);
        DeterministicTranscriptionWorker worker = new();
        LocalTranscriptionService service = new(
            Path.Combine(root, "transcription"),
            FfmpegRuntimeValidator.Validate(),
            CreateTranscriptionManifest(runtimeRoot),
            worker);

        HardToHearTranscriptionResult generated = service.GenerateHardToHearRangeAsync(
            media,
            1_000,
            4_000,
            LocalTranscriptionLanguage.French).GetAwaiter().GetResult();
        HardToHearTranscriptionResult cached = service.GenerateHardToHearRangeAsync(
            media,
            1_000,
            4_000,
            LocalTranscriptionLanguage.French).GetAwaiter().GetResult();

        Require(!generated.FromCache && cached.FromCache, "hard-to-hear review cache provenance was wrong");
        Require(worker.RunCount == 2, "hard-to-hear review did not run exactly the original and relaxed passes");
        Require(worker.Options.All(option => option.LanguageCode == "fr"),
            "hard-to-hear review did not preserve the chosen spoken language");
        Require(!worker.Options[0].RelaxedSpeechFiltering && worker.Options[1].RelaxedSpeechFiltering,
            "hard-to-hear review did not keep normal and relaxed recognition distinct");
        Require(!generated.Original.SourcePath.Equals(
                generated.RelaxedAlternative.SourcePath,
                StringComparison.OrdinalIgnoreCase),
            "hard-to-hear alternatives overwrote one another");
        Require(generated.Original.Cues.All(cue => cue.EndMilliseconds > 1_000 && cue.StartMilliseconds < 4_000),
            "hard-to-hear original retained cues outside the selected range");
        Require(generated.RelaxedAlternative.Cues.Count > 0,
            "hard-to-hear relaxed alternative was not retained for review");
    });

    private static void HardToHearInvalidOutputBecomesUnclear() => WithTestRoot(root =>
    {
        string media = FindRepositoryFile(Path.Combine("artifacts", "foundation-8s.mp4"));
        string runtimeRoot = Path.Combine(root, "runtime");
        Directory.CreateDirectory(runtimeRoot);
        LocalTranscriptionService service = new(
            Path.Combine(root, "transcription"),
            FfmpegRuntimeValidator.Validate(),
            CreateTranscriptionManifest(runtimeRoot),
            new InvalidUnicodeTranscriptionWorker());

        HardToHearTranscriptionResult generated = service.GenerateHardToHearRangeAsync(
            media,
            1_000,
            4_000,
            LocalTranscriptionLanguage.Auto).GetAwaiter().GetResult();

        Require(
            generated.Original.Cues.Single().Text == "[unclear or inaudible]" &&
            generated.RelaxedAlternative.Cues.Single().Text == "[unclear or inaudible]",
            "invalid recognition output forced invented or unreadable text into review");
    });

    private static void HardToHearEditedCopyPreservesRangeAndSources() => WithTestRoot(root =>
    {
        string sourcePath = Path.Combine(root, "original.srt");
        TimedTextService.WriteSubRip(
            sourcePath,
            [new TimedTextCue(1, 1_000, 2_000, "Unconfirmed words")]);
        byte[] sourceBefore = File.ReadAllBytes(sourcePath);
        TimedTextDocument source = TimedTextService.Load(sourcePath);

        TimedTextDocument reviewed = HardToHearReviewStore.SaveReviewedCopy(
            source,
            3_000,
            6_000,
            "Corrected words");
        string exportPath = Path.Combine(root, "review-export.srt");
        HardToHearReviewStore.ExportReviewedCopy(exportPath, 3_000, 6_000, string.Empty);

        Require(File.ReadAllBytes(sourcePath).SequenceEqual(sourceBefore),
            "editing a review changed the generated original transcript");
        Require(reviewed.Cues.Single() is { StartMilliseconds: 3_000, EndMilliseconds: 6_000, Text: "Corrected words" },
            "edited review did not preserve the exact selected range and text");
        Require(TimedTextService.Load(exportPath).Cues.Single().Text == "[unclear or inaudible]",
            "empty reviewed export did not retain an honest unclear result");
        RequireThrows<IOException>(
            () => HardToHearReviewStore.ExportReviewedCopy(exportPath, 3_000, 6_000, "replacement"),
            "review export silently overwrote an existing subtitle");
    });

    private static void WindowsOpenWithRegistrationIsReversibleAndDefaultSafe() => WithTestRoot(root =>
    {
        string executable = Path.Combine(root, WindowsFileAssociationService.ApplicationExecutableName);
        File.WriteAllBytes(executable, [0x4D, 0x5A]);
        MemoryFileAssociationStore store = new();
        int notifications = 0;
        WindowsFileAssociationService service = new(store, () => notifications++);

        WindowsAssociationStatus empty = service.Inspect(executable);
        WindowsAssociationStatus registered = service.Register(executable);
        Require(empty.State == WindowsAssociationState.NotRegistered, "empty association store was not reported honestly");
        Require(registered.State == WindowsAssociationState.Registered, "Open with registration did not round trip");
        Require(notifications == 1, "Windows was not notified after registration");
        Require(
            store.Read(@"Software\Classes\.mp4", string.Empty) is null,
            "registration silently replaced the Windows default association");
        Require(
            store.Read(@"Software\Classes\.mp4\OpenWithProgids", WindowsFileAssociationService.ProgId) == string.Empty,
            "admitted MP4 Open with identity was not registered");
        string command = store.Read(
            @"Software\Classes\Lowbeam.Media\shell\open\command",
            string.Empty) ?? string.Empty;
        Require(command == $"\"{executable}\" --open-media \"%1\"",
            "Open with command did not route the exact selected path through Lowbeam");
        Require(
            store.Read(@"Software\Classes\SystemFileAssociations\.mp4\shell\LowbeamOpen", "MultiSelectModel") == "Player",
            "SystemFileAssociations LowbeamOpen MultiSelectModel=Player was not registered");
        Require(
            store.Read(@"Software\Classes\SystemFileAssociations\.mp4\shell\LowbeamOpen\command", string.Empty) == command,
            "SystemFileAssociations LowbeamOpen command was not registered");

        store.Write(
            @"Software\Classes\Lowbeam.Media\shell\open\command",
            string.Empty,
            "changed");
        Require(service.Inspect(executable).State == WindowsAssociationState.NeedsRepair,
            "changed association was not reported as repairable");
        Require(service.Register(executable).State == WindowsAssociationState.Registered,
            "registration repair did not restore the exact command");

        store.Write(
            @"Software\Classes\SystemFileAssociations\.mp4\shell\LowbeamOpen\command",
            string.Empty,
            "broken");
        Require(service.Inspect(executable).State == WindowsAssociationState.NeedsRepair,
            "changed SystemFileAssociations LowbeamOpen command was not reported as repairable");
        Require(service.Register(executable).State == WindowsAssociationState.Registered,
            "registration repair did not restore SystemFileAssociations LowbeamOpen command");

        WindowsAssociationStatus removed = service.Unregister(executable);
        Require(removed.State == WindowsAssociationState.NotRegistered,
            "owned Open with registration was not removed cleanly");
        Require(notifications == 4, "registration, repairs and removal did not each notify Windows");
        Require(!store.KeyExists(@"Software\Classes\Lowbeam.Media"),
            "owned ProgID remained after removal");
        Require(!store.KeyExists(@"Software\Classes\SystemFileAssociations\.mp4\shell\LowbeamOpen"),
            "owned SystemFileAssociations verb remained after removal");
        Require(store.KeyExists(@"Software\Classes\.mp4\OpenWithProgids"),
            "removal deleted the shared Windows extension key");
    });

    private static void LocalTranscriptionCancellationStartsClean() => WithTestRoot(root =>
    {
        string runtimeRoot = Path.Combine(root, "runtime");
        Directory.CreateDirectory(runtimeRoot);
        LocalTranscriptionWorkerManifest manifest = CreateTranscriptionManifest(runtimeRoot);
        string cacheRoot = Path.Combine(root, "transcription");
        LocalTranscriptionService service = new(
            cacheRoot,
            FfmpegRuntimeValidator.Validate(),
            manifest,
            new DeterministicTranscriptionWorker());
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        RequireThrows<OperationCanceledException>(
            () => service.GenerateAsync(
                FindRepositoryFile(Path.Combine("artifacts", "foundation-8s.mp4")),
                cancellationToken: cancellation.Token).GetAwaiter().GetResult(),
            "an already-cancelled transcription job continued");
        Require(!Directory.Exists(cacheRoot), "an already-cancelled transcription job created state");
    });

    private static void LocalTranscriptionRuntimeManifestRoundTrip() => WithTestRoot(root =>
    {
        string runtimeRoot = Path.Combine(root, "runtime");
        Directory.CreateDirectory(runtimeRoot);
        LocalTranscriptionWorkerManifest fixture = CreateTranscriptionManifest(runtimeRoot);
        File.WriteAllBytes(Path.Combine(runtimeRoot, "worker-core.dll"), [0x20, 0x21, 0x22]);
        LocalTranscriptionRuntimeStore store = new(Path.Combine(root, "state"));

        LocalTranscriptionAdmission registered = store.Register(
            fixture.EngineVersion,
            fixture.ExecutablePath,
            fixture.ModelName,
            fixture.ModelPath);
        LocalTranscriptionAdmission? loaded = store.TryLoad();

        Require(registered.Ready && loaded?.Ready == true, "registered local transcription runtime did not reload ready");
        LocalTranscriptionAdmission admitted = loaded ?? throw new InvalidOperationException("runtime manifest was not loaded");
        Require(admitted.Manifest.RuntimeFiles.Count == 1, "runtime companion manifest was not retained");
        Require(!File.Exists(store.ManifestPath + ".tmp"), "runtime manifest temporary file remained");
        File.AppendAllBytes(admitted.Manifest.RuntimeFiles[0].Path, [0x23]);
        Require(store.TryLoad()?.Ready == false, "changed runtime companion was admitted");
    });

    private static void MissingItemHonesty() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "missing.mp4", [1, 2, 3]);
        PlaylistStore store = new(root);
        store.Save([PlaylistStore.Create("Missing proof", [QueueStateStore.CreateEntry(media, null)])]);
        File.Delete(media);

        StudioPlaylistItem item = Single(Single(store.TryLoad(), "one playlist").Items, "one playlist item");

        Require(item.Availability == PlaylistItemAvailability.Missing, "missing item was not retained and labeled missing");
        Require(item.AvailabilityLabel == "MISSING", "missing label is not truthful");
    });

    private static void ChangedItemHonesty() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "changed.mp4", [1, 2, 3]);
        PlaylistStore store = new(root);
        store.Save([PlaylistStore.Create("Changed proof", [QueueStateStore.CreateEntry(media, null)])]);
        using (FileStream stream = new(media, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            stream.Write([4, 5]);
        }

        StudioPlaylistItem item = Single(Single(store.TryLoad(), "one playlist").Items, "one playlist item");

        Require(item.Availability == PlaylistItemAvailability.Changed, "changed item was not retained and labeled changed");
        Require(item.AvailabilityLabel == "CHANGED", "changed label is not truthful");
    });

    private static void PlaylistNameValidation() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "named.mp4", [1]);
        bool rejected = false;
        try
        {
            PlaylistStore.Create("   ", [QueueStateStore.CreateEntry(media, null)]);
        }
        catch (ArgumentException)
        {
            rejected = true;
        }

        Require(rejected, "blank playlist name was accepted");
    });

    private static void DuplicateSuppression() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "duplicate.mp4", [1]);
        StudioPlaylist playlist = PlaylistStore.Create(
            "No duplicates",
            [
                QueueStateStore.CreateEntry(media, null),
                QueueStateStore.CreateEntry(media.ToUpperInvariant(), null)
            ]);

        Require(playlist.Items.Count == 1, "duplicate media path was retained");
    });

    private static void RecentHistoryRoundTrip() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "recent.mp4", [1, 2, 3]);
        DateTimeOffset openedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        StudioRecentItem first = RecentStore.RecordOpen(
            null,
            media,
            null,
            12_000,
            60_000,
            true,
            openedAt);
        StudioRecentItem updated = RecentStore.UpdateProgress(first, 25_000, 60_000, false);
        RecentStore store = new(root);

        store.Save([updated]);
        StudioRecentItem loaded = Single(store.TryLoad(), "one recent item");

        Require(loaded.Id == first.Id, "recent identity changed during progress update");
        Require(loaded.LastOpenedAt == openedAt, "progress update changed open order");
        Require(loaded.LastPositionMilliseconds == 25_000, "recent position did not round trip");
        Require(loaded.TotalTimeMilliseconds == 60_000, "recent duration did not round trip");
        Require(!loaded.WasPlaying, "recent play state did not round trip");
        Require(loaded.Availability == PlaylistItemAvailability.Ready, "recent media did not reload ready");
        Require(!File.Exists(store.StatePath + ".tmp"), "recent temporary file remained after success");
    });

    private static void RecentHistoryFailHonest() => WithTestRoot(root =>
    {
        string missing = CreateMedia(root, "missing-recent.mp4", [1]);
        string changed = CreateMedia(root, "changed-recent.mp4", [2]);
        RecentStore store = new(root);
        store.Save([
            RecentStore.RecordOpen(null, missing, null, 0, 1_000, false),
            RecentStore.RecordOpen(null, changed, null, 0, 1_000, false)
        ]);
        File.Delete(missing);
        File.AppendAllBytes(changed, [3]);

        IReadOnlyList<StudioRecentItem> loaded = store.TryLoad();
        StudioRecentItem missingItem = loaded.Single(item => item.MediaPath == missing);
        StudioRecentItem changedItem = loaded.Single(item => item.MediaPath == changed);

        Require(missingItem.Availability == PlaylistItemAvailability.Missing, "missing recent media was hidden or mislabeled");
        Require(changedItem.Availability == PlaylistItemAvailability.Changed, "changed recent media was hidden or mislabeled");
    });

    private static void PlaylistMovedFileRelink() => WithTestRoot(root =>
    {
        string original = CreateMedia(root, "original.mp4", [1, 2, 3]);
        StudioPlaylistItem item = Single(
            PlaylistStore.Create("Moved", [QueueStateStore.CreateEntry(original, null)]).Items,
            "one playlist item");
        string moved = Path.Combine(root, "moved.mp4");
        File.Move(original, moved);

        StudioPlaylistItem relinked = PlaylistStore.Relink(item, moved, null);

        Require(relinked.Id == item.Id, "playlist relink changed durable item identity");
        Require(relinked.MediaPath == moved, "playlist relink did not store the replacement path");
        Require(relinked.Availability == PlaylistItemAvailability.Ready, "playlist relink did not return to ready");

        string wrong = CreateMedia(root, "wrong.mp4", [9, 9]);
        RequireThrows<InvalidDataException>(
            () => PlaylistStore.Relink(item, wrong, null),
            "playlist relink accepted the wrong file size");
    });

    private static void RecentMovedFileRelink() => WithTestRoot(root =>
    {
        string original = CreateMedia(root, "recent-original.mp4", [1, 2, 3, 4]);
        StudioRecentItem item = RecentStore.RecordOpen(null, original, null, 4_000, 12_000, false);
        string moved = Path.Combine(root, "recent-moved.mp4");
        File.Move(original, moved);

        StudioRecentItem relinked = RecentStore.Relink(item, moved, null);

        Require(relinked.Id == item.Id, "recent relink changed durable item identity");
        Require(relinked.LastPositionMilliseconds == 4_000, "recent relink discarded resume position");
        Require(relinked.MediaPath == moved, "recent relink did not store the replacement path");
        Require(relinked.Availability == PlaylistItemAvailability.Ready, "recent relink did not return to ready");

        string wrong = CreateMedia(root, "recent-wrong.mp4", [9]);
        RequireThrows<InvalidDataException>(
            () => RecentStore.Relink(item, wrong, null),
            "recent relink accepted the wrong file size");
    });

    private static void PinnedSceneToolsAdmitted()
    {
        FfmpegRuntimeValidation result = FfmpegRuntimeValidator.Validate();

        Require(result.Ready, result.Summary);
        Require(File.Exists(result.FfmpegPath), "admitted FFmpeg executable was not found");
        Require(File.Exists(result.FfprobePath), "admitted FFprobe executable was not found");
    }

    private static void MissingSceneToolsFailClosed() => WithTestRoot(root =>
    {
        FfmpegRuntimeValidation result = FfmpegRuntimeValidator.Validate(root);

        Require(!result.Ready, "missing scene tools were admitted");
        Require(result.Summary.Contains("missing", StringComparison.OrdinalIgnoreCase), "failure did not explain the missing tool");
    });

    private static void SceneTimestampsEvenlySpanMedia()
    {
        IReadOnlyList<long> timestamps = SceneThumbnailService.CalculateTimestamps(60_000, 6);

        Require(timestamps.SequenceEqual([5_000L, 15_000L, 25_000L, 35_000L, 45_000L, 55_000L]), "scene timestamps were not centered evenly across the duration");
        Require(timestamps.SequenceEqual(timestamps.Order()), "scene timestamps were not chronological");
    }

    private static void SceneThumbnailsGenerateAndReuseCache() => WithTestRoot(root =>
    {
        string media = FindRepositoryFile(Path.Combine("artifacts", "foundation target ü space 8s.mp4"));
        SceneThumbnailService service = new(root, FfmpegRuntimeValidator.Validate());

        SceneThumbnailResult generated = service.GenerateAsync(media, count: 4).GetAwaiter().GetResult();
        SceneThumbnailResult cached = service.GenerateAsync(media, count: 4).GetAwaiter().GetResult();

        Require(!generated.FromCache, "first scene pass incorrectly reported a cache hit");
        Require(cached.FromCache, "second scene pass did not reuse the verified cache");
        Require(generated.Scenes.Count == 4, "scene pass returned the wrong number of thumbnails");
        Require(generated.DurationMilliseconds is >= 7_900 and <= 8_100, "scene pass reported an unexpected duration");
        foreach (SceneThumbnail scene in generated.Scenes)
        {
            byte[] header = File.ReadAllBytes(scene.ImagePath)[..2];
            Require(header.SequenceEqual(new byte[] { 0xFF, 0xD8 }), "scene output was not a JPEG image");
            Require(scene.PositionMilliseconds > 0, "scene timestamp did not avoid the exact opening frame");
        }

        string firstImage = generated.Scenes[0].ImagePath;
        byte[] tampered = File.ReadAllBytes(firstImage);
        tampered[tampered.Length / 2] ^= 0x01;
        File.WriteAllBytes(firstImage, tampered);
        SceneThumbnailResult repaired = service.GenerateAsync(media, count: 4).GetAwaiter().GetResult();
        Require(!repaired.FromCache, "a tampered thumbnail was trusted as a cache hit");
    });

    private static void SceneGenerationCancelsCleanly() => WithTestRoot(root =>
    {
        string media = FindRepositoryFile(Path.Combine("artifacts", "foundation-8s.mp4"));
        SceneThumbnailService service = new(root, FfmpegRuntimeValidator.Validate());
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        RequireThrows<OperationCanceledException>(
            () => service.GenerateAsync(media, count: 4, cancellationToken: cancellation.Token).GetAwaiter().GetResult(),
            "an already-cancelled scene job continued");
        Require(!Directory.EnumerateFileSystemEntries(root).Any(), "cancelled scene job left cache artifacts");
    });

    private static void ShotBoundariesDetectAndSegment()
    {
        string media = FindRepositoryFile(Path.Combine("artifacts", "shot-boundaries-8s.mp4"));
        ShotDetectionResult result = ShotBoundaryDetector.DetectAsync(
            media,
            FfmpegRuntimeValidator.Validate(),
            threshold: 0.18).GetAwaiter().GetResult();

        Require(!result.UsedCenteredFallback, "clear synthetic cuts incorrectly used the centered fallback");
        Require(result.Boundaries.Select(boundary => boundary.PositionMilliseconds).SequenceEqual([2_000L, 4_000L, 6_000L]), "shot cuts did not land at 2, 4, and 6 seconds");
        Require(result.RepresentativePositions.SequenceEqual([1_000L, 3_000L, 5_000L, 7_000L]), "shot representatives were not centered inside each detected segment");
    }

    private static void ShotThumbnailsPreserveDetectedPositions() => WithTestRoot(root =>
    {
        string media = FindRepositoryFile(Path.Combine("artifacts", "shot-boundaries-8s.mp4"));
        FfmpegRuntimeValidation runtime = FfmpegRuntimeValidator.Validate();
        ShotDetectionResult detection = ShotBoundaryDetector.DetectAsync(media, runtime).GetAwaiter().GetResult();
        SceneThumbnailService service = new(root, runtime);

        SceneThumbnailResult generated = service.GenerateAtPositionsAsync(
            media,
            detection.RepresentativePositions,
            "SHOT").GetAwaiter().GetResult();
        SceneThumbnailResult cached = service.GenerateAtPositionsAsync(
            media,
            detection.RepresentativePositions,
            "SHOT").GetAwaiter().GetResult();

        Require(generated.Scenes.Select(scene => scene.PositionMilliseconds).SequenceEqual([1_000L, 3_000L, 5_000L, 7_000L]), "shot thumbnails drifted from detected segment centers");
        Require(generated.Scenes.All(scene => scene.Kind == "SHOT" && scene.OrdinalLabel.StartsWith("SHOT", StringComparison.Ordinal)), "shot thumbnails lost their visual identity");
        Require(cached.FromCache, "shot thumbnail cache was not reused");
    });

    private static void BookmarksRoundTripWithStableIdentity() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "bookmark.mp4", [1, 2, 3, 4]);
        StudioBookmark first = BookmarkStore.Create(media, 12_345, "Opening detail");
        StudioBookmark second = BookmarkStore.Create(media, 45_000, createdAt: first.CreatedAt.AddSeconds(1));
        BookmarkStore store = new(root);

        store.Save([first, second]);
        IReadOnlyList<StudioBookmark> loaded = store.TryLoad();

        Require(loaded.Count == 2, "bookmark count changed during round trip");
        Require(loaded[0].Id == first.Id && loaded[1].Id == second.Id, "bookmark identity or order changed");
        Require(loaded[0].PositionMilliseconds == 12_345, "bookmark timestamp changed");
        Require(loaded.All(bookmark => bookmark.Availability == PlaylistItemAvailability.Ready), "ready bookmarks did not reload ready");
        Require(!File.Exists(store.StatePath + ".tmp"), "bookmark temporary file remained after save");
    });

    private static void BookmarkDuplicateSuppression() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "duplicate-bookmark.mp4", [1]);
        StudioBookmark bookmark = BookmarkStore.Create(media, 10_000);

        Require(BookmarkStore.IsDuplicate([bookmark], media, 10_800), "nearby duplicate bookmark was not detected");
        Require(!BookmarkStore.IsDuplicate([bookmark], media, 12_000), "distinct bookmark was incorrectly suppressed");
    });

    private static void BookmarkFailHonestRelink() => WithTestRoot(root =>
    {
        string original = CreateMedia(root, "bookmark-original.mp4", [1, 2, 3]);
        StudioBookmark bookmark = BookmarkStore.Create(original, 9_000);
        string moved = Path.Combine(root, "bookmark-moved.mp4");
        File.Move(original, moved);

        Require(bookmark.Availability == PlaylistItemAvailability.Missing, "moved bookmark media was not marked missing");
        StudioBookmark relinked = BookmarkStore.Relink(bookmark, moved);
        Require(relinked.Id == bookmark.Id, "bookmark relink changed durable identity");
        Require(relinked.PositionMilliseconds == bookmark.PositionMilliseconds, "bookmark relink changed timestamp");
        Require(relinked.Availability == PlaylistItemAvailability.Ready, "bookmark relink did not restore readiness");

        string wrong = CreateMedia(root, "bookmark-wrong.mp4", [9]);
        RequireThrows<InvalidDataException>(
            () => BookmarkStore.Relink(bookmark, wrong),
            "bookmark relink accepted a different file size");
    });

    private static void BookmarkNotesAndRangesRoundTrip() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "annotated range.mp4", [1, 2, 3, 4]);
        StudioBookmark range = BookmarkStore.CreateRange(media, 24_000, 10_000);
        range = BookmarkStore.UpdateDetails(range, "Entrance and reveal", "Watch the lighting change before the cut.");
        string preview = CreateMedia(root, "enhanced preview.mp4", [9, 8, 7, 6]);
        range = BookmarkStore.AttachEnhancedPreview(range, preview);
        BookmarkStore store = new(root);
        store.Save([range]);

        StudioBookmark loaded = Single(store.TryLoad(), "saved range annotation");
        Require(loaded.Id == range.Id, "range annotation identity changed");
        Require(loaded.PositionMilliseconds == 10_000 && loaded.EndPositionMilliseconds == 24_000, "range boundaries changed");
        Require(loaded.Label == "Entrance and reveal", "range name changed");
        Require(loaded.NormalizedNote == "Watch the lighting change before the cut.", "range note changed");
        Require(loaded.LatestEnhancedPreviewPath == preview, "validated enhanced-preview identity changed");
        Require(loaded.IsRange && loaded.RangeLabel == "0:10–0:24", "range display contract changed");
        Require(BookmarkStore.IsDuplicateRange([loaded], media, 10_500, 23_500), "near-identical range was not detected");
        RequireThrows<ArgumentOutOfRangeException>(
            () => BookmarkStore.CreateRange(media, 10_000, 10_500),
            "sub-second range was accepted");
    });

    private static void LegacyBookmarksMigrateToAnnotationSchema() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "legacy bookmark.mp4", [1, 2, 3]);
        StudioBookmark bookmark = BookmarkStore.Create(media, 5_000, "Legacy mark");
        string statePath = Path.Combine(root, "bookmarks.json");
        File.WriteAllText(statePath, JsonSerializer.Serialize(
            new StudioBookmarkCatalog(1, [bookmark], DateTimeOffset.UtcNow)));

        BookmarkStore store = new(root);
        StudioBookmark loaded = Single(store.TryLoad(), "legacy bookmark");
        Require(!loaded.IsRange && loaded.NormalizedNote.Length == 0, "legacy bookmark gained invented annotation data");
        store.Save([loaded]);
        using JsonDocument saved = JsonDocument.Parse(File.ReadAllText(statePath));
        Require(saved.RootElement.GetProperty("SchemaVersion").GetInt32() == 3, "legacy bookmark was not migrated on save");
    });

    private static void BookmarkEditorAccessibilityMetadata() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "editor range.mp4", [1, 2, 3]);
        StudioBookmark bookmark = BookmarkStore.CreateRange(media, 1_000, 8_000, "Editor range", "Private note");
        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                BookmarkEditorWindow window = new(bookmark);
                foreach (string fieldName in new[]
                {
                    "NameTextBox",
                    "NoteTextBox",
                    "CloseBookmarkEditorButton",
                    "CancelBookmarkEditorButton",
                    "SaveBookmarkEditorButton"
                })
                {
                    FrameworkElement element = GetWindowElement(window, fieldName);
                    Require(!string.IsNullOrWhiteSpace(AutomationProperties.GetName(element)), $"{fieldName} has no accessible name");
                }
                System.Windows.Controls.TextBlock summary =
                    (System.Windows.Controls.TextBlock)GetWindowElement(window, "RangeSummaryText");
                Require(summary.Text.Contains("0:01–0:08", StringComparison.Ordinal), "editor did not identify the selected range");
                window.Close();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.ToString(), failure);
        }
    });

    private static void EnsureVideoFixturesExist()
    {
        string artifactsDir = Path.Combine(LowbeamPaths.RepoRoot, "artifacts");
        Directory.CreateDirectory(artifactsDir);
        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
        if (!ffmpeg.Ready)
        {
            return;
        }

        string foundation = Path.Combine(artifactsDir, "foundation-8s.mp4");
        string unicode = Path.Combine(artifactsDir, "foundation target ü space 8s.mp4");
        string shots = Path.Combine(artifactsDir, "shot-boundaries-8s.mp4");

        static void RunFfmpeg(string ff, string args)
        {
            using Process p = Process.Start(new ProcessStartInfo
            {
                FileName = ff,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            p.WaitForExit(30_000);
        }

        if (!File.Exists(foundation))
        {
            RunFfmpeg(ffmpeg.FfmpegPath,
                $"-hide_banner -loglevel error -y -f lavfi -i \"testsrc=size=640x360:rate=24:duration=8\" -f lavfi -i \"sine=frequency=440:duration=8\" -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac \"{foundation}\"");
        }
        if (!File.Exists(unicode) && File.Exists(foundation))
        {
            File.Copy(foundation, unicode, overwrite: true);
        }
        if (!File.Exists(shots))
        {
            RunFfmpeg(ffmpeg.FfmpegPath,
                $"-hide_banner -loglevel error -y -f lavfi -i \"color=c=navy:size=640x360:rate=24:duration=2\" -f lavfi -i \"testsrc=size=640x360:rate=24:duration=2\" -f lavfi -i \"color=c=white:size=640x360:rate=24:duration=2\" -f lavfi -i \"color=c=black:size=640x360:rate=24:duration=2\" -f lavfi -i \"anullsrc=r=48000:cl=stereo:d=8\" -filter_complex \"[0:v][1:v][2:v][3:v]concat=n=4:v=1:a=0[v]\" -map \"[v]\" -map \"4:a\" -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac \"{shots}\"");
        }
    }

    private static void SotaVisionModelsHydrated()
    {
        string modelsDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models");
        Require(File.Exists(Path.Combine(modelsDir, "BiRefNet", "birefnet.onnx")), "BiRefNet ONNX not hydrated");
        Require(File.Exists(Path.Combine(modelsDir, "LaMa", "lama.onnx")), "LaMa ONNX not hydrated");
        Require(EnhanceCopyService.FindUpscaleModel() is not null, "Real-world Spandrel upscale weight not hydrated");
        Require(File.Exists(Path.Combine(modelsDir, "RIFE", "rife-v4.26", "train_log", "flownet.pkl")), "RIFE v4.26 not hydrated");
    }

    private static void SotaAudioModelsHydrated()
    {
        string audioModelsDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "AudioModels");
        Require(File.Exists(Path.Combine(audioModelsDir, "model_mel_band_roformer_ep_3005_sdr_11.4360.ckpt")), "Mel-Band RoFormer checkpoint missing");
        Require(File.Exists(Path.Combine(audioModelsDir, "config_vocals_mel_band_roformer.yaml")), "Mel-Band RoFormer config missing");
        Require(File.Exists(LowbeamPaths.ResembleScript), "Resemble script missing");
        Require(File.Exists(LowbeamPaths.ParakeetAsrScript), "Parakeet script missing");
        Require(File.Exists(LowbeamPaths.MossFormerScript), "MossFormer2 script missing");
        Require(File.Exists(LowbeamPaths.DiarizeScript), "Speaker diarization script missing");
    }

    private static void ToolHealthReportsAllCoreRuntimesReady()
    {
        ToolHealthReport r = ToolHealthService.Inspect();
        Require(r.LibMpv.Ready, r.LibMpv.Detail);
        Require(r.Ffmpeg.Ready, r.Ffmpeg.Detail);
        Require(r.VisionPython.Ready, r.VisionPython.Detail);
        Require(r.AudioPython.Ready, r.AudioPython.Detail);
        Require(r.WhisperCuda.Ready, r.WhisperCuda.Detail);
        Require(r.EnhanceBinaries.Ready, r.EnhanceBinaries.Detail);
        Require(r.LocalLlm.Ready, r.LocalLlm.Detail);
    }

    private static void VideoComparisonLaunchPreservesIdentity() => WithTestRoot(root =>
    {
        string source = CreateMedia(root, "original ü source.mp4", [1, 2, 3]);
        string resultPath = CreateMedia(root, "processed result.mp4", [4, 5, 6]);
        VideoCompareLaunchPlan plan = VideoCompareService.CreatePlan(source, resultPath, 0.125);
        VideoCompareRuntimeValidation runtime = new(
            root,
            true,
            Path.Combine(root, "video-compare.exe"),
            "fixture",
            "ready");

        ProcessStartInfo startInfo = VideoCompareService.BuildStartInfo(runtime, plan);
        string[] arguments = [.. startInfo.ArgumentList];

        Require(arguments.SequenceEqual([
            "--no-auto-options-file",
            "--window-fit-display",
            "--auto-loop-mode",
            "on",
            "--time-shift",
            "0.125",
            source,
            resultPath]), "comparison arguments lost source/result identity or alignment");
        Require(!startInfo.UseShellExecute, "comparison launch used shell parsing");
        Require(VideoCompareService.CreatePlan(source, resultPath, 5_400).TimeShiftSeconds == 5_400, "comparison rejected an ordinary feature-length range offset");
        RequireThrows<ArgumentOutOfRangeException>(
            () => VideoCompareService.CreatePlan(source, resultPath, 86_401),
            "comparison accepted an unbounded alignment offset");
    });

    private static void MissingVideoComparisonRuntimeFailsClosed() => WithTestRoot(root =>
    {
        VideoCompareRuntimeValidation result = VideoCompareRuntimeValidator.Validate(root);

        Require(!result.Ready, "missing video comparison runtime was admitted");
        Require(result.Summary.Contains("incomplete", StringComparison.OrdinalIgnoreCase), "missing runtime failure was not explained");
    });

    private static void VideoSimilarityLaunchIsReviewOnlyAndBounded() => WithTestRoot(root =>
    {
        string mediaRoot = Path.Combine(root, "media");
        string jobsRoot = Path.Combine(root, "jobs");
        string jobRoot = Path.Combine(jobsRoot, new string('a', 32));
        Directory.CreateDirectory(mediaRoot);
        Directory.CreateDirectory(jobRoot);
        VideoSimilarityRuntimeValidation runtime = new(
            root,
            true,
            Path.Combine(root, "vdf-cli.exe"),
            "fixture",
            "ready");
        FfmpegRuntimeValidation ffmpeg = new(
            root,
            true,
            "ready",
            Path.Combine(root, "ffmpeg.exe"),
            Path.Combine(root, "ffprobe.exe"));
        VideoSimilarityService service = new(jobsRoot, runtime, ffmpeg);

        ProcessStartInfo startInfo = service.BuildStartInfo(
            new VideoSimilarityScanRequest([mediaRoot], IncludeSubdirectories: false, SimilarityPercent: 97),
            jobRoot);
        string[] arguments = [.. startInfo.ArgumentList];

        Require(arguments.Contains("--parallelism") && arguments.Contains("--matching-parallelism"), "similarity scan did not bound both worker pools");
        Require(arguments.Contains("--format") && arguments.Contains("json"), "similarity scan did not request reviewable JSON");
        Require(arguments.Contains("--no-subdirs"), "similarity scan ignored the selected folder boundary");
        Require(!arguments.Any(argument => argument.Contains("delete", StringComparison.OrdinalIgnoreCase) || argument == "--action"), "similarity scan exposed a mutation action");
        Require(!arguments.Any(argument => argument.StartsWith("--ai", StringComparison.Ordinal) || argument == "--partial-clip-detection"), "first similarity route enabled an unqualified optional matcher");
    });

    private static void VideoSimilarityResultsPreserveReviewIdentity() => WithTestRoot(root =>
    {
        string original = CreateMedia(root, "original.mp4", [1, 2, 3]);
        string restored = CreateMedia(root, "restored copy.mp4", [1, 2, 3]);
        Guid groupId = Guid.NewGuid();
        string resultsPath = Path.Combine(root, "results.json");
        var resultDocument = new[]
        {
            new
            {
                GroupId = groupId,
                Items = new[]
                {
                    new { GroupId = groupId, Path = original, SizeLong = 3, Similarity = 100.0, Duration = "00:00:12", FrameSize = "1280x720", Format = "h264", AudioFormat = "aac", Flags = "None", PartialClipOffset = "00:00:00" },
                    new { GroupId = groupId, Path = restored, SizeLong = 3, Similarity = 100.0, Duration = "00:00:12", FrameSize = "1280x720", Format = "h264", AudioFormat = "aac", Flags = "None", PartialClipOffset = "00:00:00" }
                }
            }
        };
        File.WriteAllText(resultsPath, JsonSerializer.Serialize(resultDocument));

        IReadOnlyList<VideoSimilarityGroup> groups = VideoSimilarityService.ParseResults(resultsPath, [root]);

        VideoSimilarityGroup group = Single(groups, "one similarity review group");
        Require(group.Id == groupId, "similarity group identity changed");
        Require(group.Items.Select(item => item.Path).SequenceEqual([original, restored]), "similarity result file identity/order changed");
        VideoSimilarityGroupDisplay display = new(1, group);
        Require(display.Title == "GROUP 01" && display.Summary == "2 files", "similarity review group labels are inaccurate");
        Require(group.Items[0].DisplayName == "original.mp4", "similarity review hid the exact result filename");
        Require(group.Items[0].ReviewSummary.Contains("100% match", StringComparison.Ordinal), "similarity review omitted the match confidence");
        Require(File.Exists(original) && File.Exists(restored), "review parsing changed a media file");
    });

    private static void MissingVideoSimilarityRuntimeFailsClosed() => WithTestRoot(root =>
    {
        VideoSimilarityRuntimeValidation result = VideoSimilarityRuntimeValidator.Validate(root);

        Require(!result.Ready, "missing video similarity runtime was admitted");
        Require(result.Summary.Contains("incomplete", StringComparison.OrdinalIgnoreCase), "missing similarity runtime failure was not explained");
    });

    private static void NvencPreviewIsBoundedAndNonDestructive() => WithTestRoot(root =>
    {
        string source = CreateMedia(root, "original ü source.mp4", [1, 2, 3]);
        string output = Path.Combine(root, "enhanced preview.mp4");
        NvencPreviewPlan plan = NvencEnhancedCopyService.CreatePlan(source, output, 2.5, 12);
        NvencRuntimeValidation runtime = new(
            root,
            true,
            Path.Combine(root, "NVEncC64.exe"),
            "fixture",
            "ready");

        ProcessStartInfo startInfo = NvencEnhancedCopyService.BuildStartInfo(runtime, plan);
        string[] arguments = [.. startInfo.ArgumentList];

        Require(arguments.Contains("--seek") && arguments.Contains("00:00:02.500"), "NVEncC preview lost its requested start");
        Require(arguments.Contains("--seekto") && arguments.Contains("00:00:14.500"), "NVEncC preview was not bounded to its requested end");
        Require(arguments.Contains("--audio-copy") && arguments.Contains("--chapter-copy"), "NVEncC preview did not preserve qualified companion content");
        Require(!arguments.Contains("--data-copy"), "NVEncC preview exposed the incompatible opaque-data passthrough");
        Require(arguments[^2] == "--output" && arguments[^1] == output, "NVEncC preview lost output identity");
        Require(!startInfo.UseShellExecute, "NVEncC launch used shell parsing");
        RequireThrows<InvalidDataException>(
            () => NvencEnhancedCopyService.CreatePlan(source, source),
            "NVEncC plan accepted source overwrite");
        RequireThrows<ArgumentOutOfRangeException>(
            () => NvencEnhancedCopyService.CreatePlan(source, output, durationSeconds: 61),
            "NVEncC plan accepted an unbounded preview");
    });

    private static void MissingNvencRuntimeFailsClosed() => WithTestRoot(root =>
    {
        NvencRuntimeValidation result = NvencRuntimeValidator.Validate(root);

        Require(!result.Ready, "missing NVEncC runtime was admitted");
        Require(result.Summary.Contains("incomplete", StringComparison.OrdinalIgnoreCase), "missing NVEncC failure was not explained");
    });

    private static void SavedRangeBindsPreviewAndComparisonIdentity() => WithTestRoot(root =>
    {
        string source = CreateMedia(root, "source range.mp4", [1, 2, 3]);
        string output = Path.Combine(root, "new enhanced preview.mp4");
        StudioBookmark range = BookmarkStore.CreateRange(source, 10_000, 24_000, "Bound range");
        NvencPreviewPlan encode = NvencEnhancedCopyService.CreatePlan(
            range.MediaPath,
            output,
            range.PositionMilliseconds / 1_000d,
            (range.EndPositionMilliseconds!.Value - range.PositionMilliseconds) / 1_000d);

        Require(encode.SourcePath == source && encode.StartSeconds == 10 && encode.DurationSeconds == 14, "saved range did not bind exact encode identity");
        File.WriteAllBytes(output, [9, 8, 7, 6]);
        range = BookmarkStore.AttachEnhancedPreview(range, output);
        VideoCompareLaunchPlan compare = VideoCompareService.CreatePlan(
            range.MediaPath,
            range.LatestEnhancedPreviewPath!,
            range.PositionMilliseconds / 1_000d);

        Require(compare.SourcePath == source && compare.ResultPath == output, "comparison lost saved source/result identity");
        Require(compare.TimeShiftSeconds == 10, "comparison did not align the range result to its original start");
    });

    private static void WithTestRoot(Action<string> test)
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "Lowbeam.AcceptanceTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            test(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateMedia(string root, string name, byte[] content)
    {
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static LocalTranscriptionWorkerManifest CreateTranscriptionManifest(string root)
    {
        string executablePath = Path.Combine(root, "local-worker.exe");
        string modelPath = Path.Combine(root, "local-model.bin");
        File.WriteAllBytes(executablePath, [0x4D, 0x5A, 0x01, 0x02]);
        File.WriteAllBytes(modelPath, [0x10, 0x20, 0x30, 0x40, 0x50]);
        return new(
            "acceptance-worker",
            "1.0.0",
            executablePath,
            new FileInfo(executablePath).Length,
            HashFile(executablePath),
            "acceptance-tiny",
            modelPath,
            new FileInfo(modelPath).Length,
            HashFile(modelPath),
            []);
    }

    private static string HashFile(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string FindRepositoryFile(string relativePath)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not find repository test asset: {relativePath}");
    }

    private static T Single<T>(IReadOnlyList<T> items, string expectation)
    {
        Require(items.Count == 1, $"expected {expectation}; found {items.Count}");
        return items[0];
    }

    private static void MediaRegistryCoversAllFormatsAndExpandsFolders() => WithTestRoot(root =>
    {
        Require(MediaRegistry.AllSupportedExtensions.Count >= 60, "expected at least 60 supported extensions");
        foreach (string ext in new[] { ".opus", ".aac", ".wma", ".mka", ".wmv", ".ts", ".mts", ".mxf", ".alac", ".ac3", ".jpg", ".png", ".webp", ".avif", ".heic", ".jxl", ".dng" })
        {
            Require(MediaRegistry.IsSupported("test" + ext), $"MediaRegistry missing {ext}");
        }

        string nested = Path.Combine(root, "drop_folder", "sub");
        Directory.CreateDirectory(nested);
        string mp4 = CreateMedia(root, "drop_folder\\a.mp4", [1]);
        string opus = CreateMedia(root, "drop_folder\\sub\\b.opus", [2]);
        string jpg = CreateMedia(root, "drop_folder\\sub\\c.jpg", [3]);
        CreateMedia(root, "drop_folder\\notes.txt", [4]);

        Require(MediaRegistry.HasAnySupportedDrop([Path.Combine(root, "drop_folder")]), "folder drop not accepted");
        IReadOnlyList<string> expanded = MediaRegistry.ExpandDroppedPaths([Path.Combine(root, "drop_folder")]);
        Require(expanded.Count == 3, $"expected 3 media files from folder drop, got {expanded.Count}");
        Require(expanded.Contains(Path.GetFullPath(mp4)), "missing mp4");
        Require(expanded.Contains(Path.GetFullPath(opus)), "missing opus");
        Require(expanded.Contains(Path.GetFullPath(jpg)), "missing jpg");
    });

    private static void DurableFileConcurrentWritesAndCorruptQuarantine() => WithTestRoot(root =>
    {
        string target = Path.Combine(root, "concurrent.json");
        Task[] writers = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            for (int j = 0; j < 5; j++)
            {
                DurableFile.WriteAllTextAtomic(target, $"{{\"writer\":{i},\"iter\":{j}}}");
                string? content = DurableFile.ReadAllTextLocked(target, out bool exists, out Exception? err);
                Require(exists && err is null && content is not null && content.StartsWith("{\"writer\":", StringComparison.Ordinal),
                    "concurrent read saw missing or partial JSON");
            }
        })).ToArray();
        Task.WaitAll(writers);

        PlaylistStore store = new(root);
        File.WriteAllText(store.StatePath, "{corrupt json!!!");
        IReadOnlyList<StudioPlaylist> loaded = store.TryLoad();
        Require(loaded.Count == 0, "corrupt playlist should return empty");
        string[] backups = Directory.GetFiles(root, "*.corrupt.*");
        Require(backups.Length == 1, $"expected 1 corrupt quarantine backup, got {backups.Length}");
    });

    private static void GpuJobCoordinatorSerializesAndCancelsProcessTree()
    {
        int active = 0;
        int maxActive = 0;
        double lastProgress = 0;
        Action<GpuJobItem> onUpdate = item =>
        {
            if (item.ProgressPercent is double p && p > lastProgress)
            {
                lastProgress = p;
            }
        };
        GpuJobCoordinator.Shared.JobUpdated += onUpdate;
        try
        {
            Task<int> j1 = GpuJobCoordinator.Shared.EnqueueAsync("Test 1", "a", async (ctx, ct) =>
            {
                int cur = Interlocked.Increment(ref active);
                maxActive = Math.Max(maxActive, cur);
                ctx.ReportProgress(50, "halfway");
                await Task.Delay(120, ct);
                Interlocked.Decrement(ref active);
                return 1;
            });
            Task<int> j2 = GpuJobCoordinator.Shared.EnqueueAsync("Test 2", "b", async (ctx, ct) =>
            {
                int cur = Interlocked.Increment(ref active);
                maxActive = Math.Max(maxActive, cur);
                await Task.Delay(80, ct);
                Interlocked.Decrement(ref active);
                return 2;
            });
            Task.WaitAll(j1, j2);
            Require(maxActive == 1, $"GpuJobCoordinator ran {maxActive} jobs concurrently");
            Require(lastProgress >= 50, $"expected progress >= 50, got {lastProgress}");

            using CancellationTokenSource cts = new();
            int spawnedPid = 0;
            Task<int> j3 = GpuJobCoordinator.Shared.EnqueueAsync("Cancel test", "ping", async (ctx, ct) =>
            {
                ProcessStartInfo psi = new("cmd.exe", "/c ping -n 20 127.0.0.1")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using Process proc = Process.Start(psi)!;
                spawnedPid = proc.Id;
                ctx.TrackProcess(proc);
                await proc.WaitForExitAsync(ct);
                return 0;
            }, cts.Token);

            SpinWait.SpinUntil(() => spawnedPid != 0, TimeSpan.FromSeconds(5));
            Require(spawnedPid != 0, "child process did not start");
            cts.Cancel();
            RequireThrows<OperationCanceledException>(() => j3.GetAwaiter().GetResult(), "cancelled job should throw");
            bool exited = SpinWait.SpinUntil(() =>
            {
                try { using Process p = Process.GetProcessById(spawnedPid); return p.HasExited; }
                catch (ArgumentException) { return true; }
            }, TimeSpan.FromSeconds(5));
            Require(exited, "cancelled job left child process alive");
        }
        finally
        {
            GpuJobCoordinator.Shared.JobUpdated -= onUpdate;
        }
    }

    private static void ToolHealthServiceReportsHonestEnvironment()
    {
        ToolHealthReport report = ToolHealthService.Inspect();
        Require(report.LibMpv.Ready, $"libmpv missing: {report.LibMpv.Detail}");
        Require(report.Ffmpeg.Ready, $"ffmpeg missing: {report.Ffmpeg.Detail}");
        Require(report.VisionPython.Ready, $"vision python missing: {report.VisionPython.Detail}");
        Require(report.AudioPython.Ready, $"audio python missing: {report.AudioPython.Detail}");
        Require(report.DeepFilterNet.Ready, $"deepfilter missing: {report.DeepFilterNet.Detail}");
        Require(report.EnhanceBinaries.Ready, $"enhance binaries missing: {report.EnhanceBinaries.Detail}");
        Require(report.LocalLlm.Ready, $"llama-server or GGUF missing: {report.LocalLlm.Detail}");
    }

    private static void LlmBatchTranslationParserValidatesExactCueMapping()
    {
        string good = "```\n[1] Hello world\n[2] Good morning\n```";
        Require(LocalLlmTranslationService.TryParseNumberedTranslations(good, 2, out List<string> parsed), "expected valid 1:1 parse");
        Require(parsed[0] == "Hello world" && parsed[1] == "Good morning", "unexpected parsed values");

        string bad = "[1] Only one line";
        Require(!LocalLlmTranslationService.TryParseNumberedTranslations(bad, 2, out _), "mismatch should return false");

        List<TimedTextCue> original =
        [
            new(1, 1000, 2500, "Hola"),
            new(2, 3000, 4500, "Adios")
        ];
        List<string> best = LocalLlmTranslationService.ParseNumberedTranslationsBestEffort(bad, original);
        Require(best[0] == "Only one line" && best[1] == "Adios", "best-effort fallback should preserve original cue on missing slot");

        string srt = LocalLlmTranslationService.BuildSrt([original[0] with { Text = best[0] }, original[1] with { Text = best[1] }]);
        Require(srt.Contains("00:00:01,000 --> 00:00:02,500", StringComparison.Ordinal) &&
                srt.Contains("00:00:03,000 --> 00:00:04,500", StringComparison.Ordinal),
            "SRT timestamps were altered");

        string gemmaFormats = "<thought>\nLet me translate.\n</thought>\n1. Hello there\n2) Good evening\n**[3]** See you soon";
        Require(LocalLlmTranslationService.TryParseNumberedTranslations(gemmaFormats, 3, out List<string> fmtParsed),
            "expected dotted, paren, and bold numbered lines without thought tags to parse");
        Require(fmtParsed[0] == "Hello there" && fmtParsed[1] == "Good evening" && fmtParsed[2] == "See you soon",
            "unexpected parsed values for Gemma numbered variants");

        string bareDigitLine = "[1] Yes\n2024 was great\n[2] Indeed";
        Require(LocalLlmTranslationService.TryParseNumberedTranslations(bareDigitLine, 2, out List<string> bareParsed),
            "bare leading year digits must not be parsed as a numbered cue");
        Require(bareParsed[0] == "Yes" && bareParsed[1] == "Indeed", "unexpected values when bare digit line present");
    }

    private static void TranscriptionCacheKeySeparatesMusicRemovalAndTranslation() => WithTestRoot(root =>
    {
        string mediaPath = CreateMedia(root, "clip.mp4", [1, 2, 3, 4]);
        FileInfo info = new(mediaPath);
        LocalTranscriptionWorkerManifest manifest = CreateTranscriptionManifest(root);
        LocalTranscriptionService svc = new(root, FfmpegRuntimeValidator.Validate(), manifest, new WhisperCppTranscriptionWorker());

        string kRaw = svc.CreateCacheKey(info, new LocalTranscriptionOptions(LocalTranscriptionLanguage.Spanish, RemoveMusic: false));
        string kSep = svc.CreateCacheKey(info, new LocalTranscriptionOptions(LocalTranscriptionLanguage.Spanish, RemoveMusic: true));
        string kTrans = svc.CreateCacheKey(info, new LocalTranscriptionOptions(LocalTranscriptionLanguage.Translate, RemoveMusic: false));
        string kTrack1 = svc.CreateCacheKey(info, new LocalTranscriptionOptions(LocalTranscriptionLanguage.Spanish, AudioStreamIndex: 1));

        Require(kRaw != kSep, "separated key must differ from raw key");
        Require(kRaw != kTrans, "translated key must differ from native key");
        Require(kRaw != kTrack1, "audio stream index must affect cache key");
    });

    private static void JobRowAllowsCancelWhenQueued()
    {
        JobRow row = new("Test", "file.mp4", () => { });
        row.State = "queued";
        Require(row.CanCancel, "queued job must be cancellable");
        row.State = "working";
        Require(row.CanCancel, "working job must be cancellable");
        row.State = "done";
        Require(!row.CanCancel, "done job must not be cancellable");
    }

    private static void SubtitleCleanerDropsRepetitionLoops()
    {
        string srt = "1\n00:00:01,000 --> 00:00:05,000\nGo, go, go, go, go, go, go, go.\n\n";
        string cleaned = SubtitleCleaner.Clean(srt);
        Require(string.IsNullOrWhiteSpace(cleaned), $"expected repetition loop to be dropped, got '{cleaned}'");
    }

    private static void ExifStripServiceStripsJpegAndPngMetadataLosslessly() => WithTestRoot(root =>
    {
        // Minimal JPEG with SOI + APP1(Exif/GPS) + DQT + SOS + EOI
        byte[] sosPayload = [0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0xAA, 0xBB, 0xFF, 0xD9];
        byte[] app1 = [0xFF, 0xE1, 0x00, 0x10, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'G', (byte)'P', (byte)'S', (byte)'_', (byte)'T', (byte)'E', (byte)'S', (byte)'T'];
        byte[] dqt = [0xFF, 0xDB, 0x00, 0x04, 0x00, 0x01];
        byte[] jpg = [0xFF, 0xD8, .. app1, .. dqt, .. sosPayload];
        string jpgPath = Path.Combine(root, "photo.jpg");
        File.WriteAllBytes(jpgPath, jpg);

        string strippedJpg = ExifStripService.StripToCopy(jpgPath);
        Require(File.Exists(strippedJpg) && strippedJpg != jpgPath, "expected new stripped JPEG copy");
        byte[] outJpg = File.ReadAllBytes(strippedJpg);
        Require(!System.Text.Encoding.ASCII.GetString(outJpg).Contains("GPS_TEST", StringComparison.Ordinal), "GPS metadata remained in stripped JPEG");
        Require(outJpg.AsSpan(outJpg.Length - sosPayload.Length).SequenceEqual(sosPayload), "JPEG scan data was altered");

        // Minimal PNG with Signature + IHDR + tEXt + IDAT + IEND
        byte[] sig = [137, 80, 78, 71, 13, 10, 26, 10];
        byte[] ihdr = [0, 0, 0, 1, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0x42, 0, 0, 0, 0];
        byte[] textChunk = [0, 0, 0, 4, (byte)'t', (byte)'E', (byte)'X', (byte)'t', (byte)'G', (byte)'P', (byte)'S', (byte)'!', 0, 0, 0, 0];
        byte[] idat = [0, 0, 0, 2, (byte)'I', (byte)'D', (byte)'A', (byte)'T', 0x11, 0x22, 0, 0, 0, 0];
        byte[] iend = [0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0, 0, 0, 0];
        byte[] png = [.. sig, .. ihdr, .. textChunk, .. idat, .. iend];
        string pngPath = Path.Combine(root, "shot.png");
        File.WriteAllBytes(pngPath, png);

        string strippedPng = ExifStripService.StripToCopy(pngPath);
        byte[] outPng = File.ReadAllBytes(strippedPng);
        Require(!System.Text.Encoding.ASCII.GetString(outPng).Contains("tEXt", StringComparison.Ordinal), "tEXt chunk remained in stripped PNG");
        Require(System.Text.Encoding.ASCII.GetString(outPng).Contains("IDAT", StringComparison.Ordinal), "IDAT chunk missing in stripped PNG");

        // Minimal RIFF WEBP with VP8 + EXIF + XMP chunks
        static byte[] RiffChunk(string fourCc, byte[] payload)
        {
            byte[] pad = (payload.Length & 1) == 1 ? [0] : [];
            return [.. System.Text.Encoding.ASCII.GetBytes(fourCc), .. BitConverter.GetBytes((uint)payload.Length), .. payload, .. pad];
        }
        byte[] vp8Chunk = RiffChunk("VP8 ", [0x10, 0x20, 0x30, 0x40]);
        byte[] exifChunk = RiffChunk("EXIF", System.Text.Encoding.ASCII.GetBytes("SecretGPS"));
        byte[] xmpChunk = RiffChunk("XMP ", System.Text.Encoding.ASCII.GetBytes("SecretXMP"));
        uint riffSize = (uint)(4 + vp8Chunk.Length + exifChunk.Length + xmpChunk.Length);
        byte[] webp = [.. System.Text.Encoding.ASCII.GetBytes("RIFF"), .. BitConverter.GetBytes(riffSize), .. System.Text.Encoding.ASCII.GetBytes("WEBP"), .. vp8Chunk, .. exifChunk, .. xmpChunk];
        string webpPath = Path.Combine(root, "photo.webp");
        File.WriteAllBytes(webpPath, webp);

        string strippedWebp = ExifStripService.StripToCopy(webpPath);
        Require(File.Exists(strippedWebp) && strippedWebp != webpPath, "expected new stripped WebP copy");
        byte[] outWebp = File.ReadAllBytes(strippedWebp);
        string webpText = System.Text.Encoding.ASCII.GetString(outWebp);
        Require(webpText.StartsWith("RIFF", StringComparison.Ordinal) && webpText.Substring(8, 4) == "WEBP", "stripped WebP missing RIFF/WEBP header");
        Require(webpText.Contains("VP8 ", StringComparison.Ordinal), "stripped WebP missing VP8 chunk");
        Require(!webpText.Contains("EXIF", StringComparison.Ordinal) && !webpText.Contains("SecretGPS", StringComparison.Ordinal), "EXIF metadata remained in stripped WebP");
        Require(!webpText.Contains("XMP ", StringComparison.Ordinal) && !webpText.Contains("SecretXMP", StringComparison.Ordinal), "XMP metadata remained in stripped WebP");
        Require(BitConverter.ToUInt32(outWebp, 4) == (uint)(outWebp.Length - 8), "stripped WebP RIFF size header mismatch");
        Require(File.ReadAllBytes(webpPath).SequenceEqual(webp), "original WebP was modified");
    });

    private static void ZoomBoxMathMapsRegionAndClampsBounds()
    {
        foreach (double z in new[] { 1.0, 2.0, 4.0, 6.0 })
        {
            System.Windows.Rect box = ZoomBoxMath.ZoomToRegion(z, 0.35, 0.65);
            (double gotZ, double gotCx, double gotCy) = ZoomBoxMath.RegionToZoom(box);
            Require(Math.Abs(gotZ - z) < 0.01, $"zoom round-trip mismatch at {z}: got {gotZ}");
            Require(box.Left >= 0 && box.Top >= 0 && box.Right <= 1.0001 && box.Bottom <= 1.0001, "box out of [0..1] bounds");
            _ = (gotCx, gotCy);
        }
    }

    private static void MasterDesignV3XamlTokensAndLayoutContract()
    {
        string xamlPath = Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);
        foreach (string token in new[] { "#0F1012", "#14161A", "#181B20", "#262B33", "#E6BC6A", "#5EA8DC", "#52C48A", "#E06B58" })
        {
            Require(xaml.Contains(token, StringComparison.OrdinalIgnoreCase), $"Missing Obsidian/Graphite token {token}");
        }
        foreach (string legacyBrown in new[] { "#120E0C", "#30251F", "#2a211a", "#4a3c2d" })
        {
            Require(!xaml.Contains(legacyBrown, StringComparison.OrdinalIgnoreCase), $"Legacy brown token {legacyBrown} must not exist in MainWindow.xaml");
        }
        Require(!xaml.Contains("#5fd0d6", StringComparison.OrdinalIgnoreCase), "Neon cyan #5fd0d6 must not exist in MainWindow.xaml");
        Require(xaml.Contains("<ColumnDefinition x:Name=\"RailColumn\" Width=\"72\"", StringComparison.Ordinal), "Left RailColumn must be 72px");
        Require(xaml.Contains("<ColumnDefinition x:Name=\"DrawerColumn\" Width=\"332\"", StringComparison.Ordinal), "Right DrawerColumn must be 332px");
        Require(xaml.Contains("x:Name=\"GpuStatusBarButton\"", StringComparison.Ordinal), "Missing GpuStatusBarButton");
        int gpuIdx = xaml.IndexOf("x:Name=\"GpuStatusBarButton\"", StringComparison.Ordinal);
        string gpuSnippet = xaml.Substring(gpuIdx, Math.Min(600, xaml.Length - gpuIdx));
        Require(gpuSnippet.Contains("CornerRadius=\"6\"", StringComparison.Ordinal), "GpuStatusBarButton must use rectangular CornerRadius=6");
        foreach (string requiredName in new[]
        {
            "InspectorTabLook", "InspectorTabAudioSubs", "InspectorTabCutAi", "InspectorTabFrame",
            "PicturesStage", "SoundStage", "CommandPaletteOverlay", "JobsDrawer"
        })
        {
            Require(xaml.Contains($"x:Name=\"{requiredName}\"", StringComparison.Ordinal), $"Missing required v3 element {requiredName}");
        }
    }

    private static void LocalTranscriptionOptionsSupportsIndependentLanguageAndTranslate()
    {
        LocalTranscriptionOptions opts = new(
            LocalTranscriptionLanguage.French,
            SoundCaptions: true,
            TranslateToEnglishFlag: true);
        Require(opts.WhisperLanguage == "fr", $"Expected WhisperLanguage=fr, got {opts.WhisperLanguage}");
        Require(opts.TranslateToEnglish, "Expected TranslateToEnglish=true");
    }

    private static void WaveformServiceExtractsNormalizedPeaks() => WithTestRoot(root =>
    {
        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
        Require(ffmpeg.Ready, "FFmpeg required for waveform extraction test");
        string wavPath = Path.Combine(root, "tone.wav");
        using (Process p = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpeg.FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = $"-hide_banner -loglevel error -y -f lavfi -i sine=frequency=440:duration=1.5 \"{wavPath}\""
        })!)
        {
            p.WaitForExit(10_000);
            Require(p.ExitCode == 0 && File.Exists(wavPath), "Failed to synthesize test WAV");
        }
        double[] peaks = WaveformService.ExtractPeaksAsync(wavPath, 64).GetAwaiter().GetResult();
        Require(peaks.Length == 64, $"Expected 64 peaks, got {peaks.Length}");
        Require(peaks.All(v => v >= 0.0 && v <= 1.0), "Peaks out of [0..1] range");
        Require(peaks.Max() > 0.5, "Expected strong normalized signal in test tone");
    });

    private static void LowbeamPathsResolvesPhase5HiddenGemScripts()
    {
        Require(File.Exists(LowbeamPaths.ProPainterScript), $"Missing {LowbeamPaths.ProPainterScript}");
        Require(File.Exists(LowbeamPaths.Siglip2Script), $"Missing {LowbeamPaths.Siglip2Script}");
        Require(File.Exists(LowbeamPaths.ResembleScript), $"Missing {LowbeamPaths.ResembleScript}");
        Require(File.Exists(LowbeamPaths.RifeV426Script), $"Missing {LowbeamPaths.RifeV426Script}");
        Require(File.Exists(LowbeamPaths.ParakeetAsrScript), $"Missing {LowbeamPaths.ParakeetAsrScript}");
        Require(File.Exists(LowbeamPaths.MossFormerScript), $"Missing {LowbeamPaths.MossFormerScript}");
        Require(File.Exists(LowbeamPaths.PmrfFacesScript), $"Missing {LowbeamPaths.PmrfFacesScript}");
        Require(File.Exists(LowbeamPaths.OcrFrameScript), $"Missing {LowbeamPaths.OcrFrameScript}");
        Require(File.Exists(LowbeamPaths.DiarizeScript), $"Missing {LowbeamPaths.DiarizeScript}");
    }

    private static void AnimeFeaturesAndShadersAreCompletelyRemoved()
    {
        string animeShader = Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "Shaders", "lb_anime4k_lite.glsl");
        Require(!File.Exists(animeShader), $"Anime shader must not exist: {animeShader}");
        Require(EnhanceCopyService.Tools.All(t => t.Id != "cartoon"), "cartoon/waifu2x tool must not exist in EnhanceCopyService.Tools");
    }

    private static void TranscriptExportServiceFormatsAllFourWithSpeakers()
    {
        TimedTextDocument doc = new(
            "demo.srt",
            TimedTextFormat.SubRip,
            0,
            DateTimeOffset.UtcNow,
            [
                new TimedTextCue(1, 1000, 3200, "Hello everyone."),
                new TimedTextCue(2, 3500, 6000, "Welcome back.")
            ],
            0);
        IReadOnlyList<SpeakerSegment> speakers =
        [
            new SpeakerSegment(800, 3300, "Speaker 1"),
            new SpeakerSegment(3400, 6100, "Speaker 2")
        ];
        string txt = TranscriptExportService.Format(doc, ".txt", "demo.wav", speakers);
        string srt = TranscriptExportService.Format(doc, ".srt", "demo.wav", speakers);
        string md = TranscriptExportService.Format(doc, ".md", "demo.wav", speakers, "Short summary.");
        string json = TranscriptExportService.Format(doc, ".json", "demo.wav", speakers, "Short summary.");

        Require(txt.Contains("[Speaker 1] Hello everyone.", StringComparison.Ordinal), "TXT missing speaker 1");
        Require(srt.Contains("00:00:01,000 --> 00:00:03,200", StringComparison.Ordinal) && srt.Contains("[Speaker 2] Welcome back.", StringComparison.Ordinal), "SRT mismatch");
        Require(md.Contains("## Summary", StringComparison.Ordinal) && md.Contains("Short summary.", StringComparison.Ordinal), "MD missing summary");
        Require(json.Contains("\"speaker\": \"Speaker 1\"", StringComparison.Ordinal), "JSON missing speaker field");
    }

    private static void SilenceDetectionServiceParsesAndRemovesDeadAir() => WithTestRoot(root =>
    {
        (IReadOnlyList<SilenceSpan> parsed, long dur) = SilenceDetectionService.ParseSilenceDetectOutput(
            "Duration: 00:00:06.00\n[silencedetect] silence_start: 1.5\n[silencedetect] silence_end: 4.0");
        Require(dur == 6000 && parsed.Count == 1 && parsed[0].StartMs == 1500 && parsed[0].EndMs == 4000, "Silence parser mismatch");

        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
        Require(ffmpeg.Ready, "FFmpeg required for dead air trim test");
        string inWav = Path.Combine(root, "with_silence.wav");
        string outWav = Path.Combine(root, "trimmed.wav");
        using (Process p = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpeg.FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = $"-hide_banner -loglevel error -y -f lavfi -i \"sine=f=440:d=1.2\" -f lavfi -i \"anullsrc=r=24000:cl=mono:d=2.2\" -f lavfi -i \"sine=f=660:d=1.2\" -filter_complex \"[0:a][1:a][2:a]concat=n=3:v=0:a=1[a]\" -map \"[a]\" \"{inWav}\""
        })!)
        {
            p.WaitForExit(10_000);
            Require(p.ExitCode == 0 && File.Exists(inWav), "Failed to create silence test WAV");
        }
        SilenceDetectionService.ExportWithoutSilenceAsync(inWav, outWav, ffmpeg.FfmpegPath).GetAwaiter().GetResult();
        Require(File.Exists(outWav) && new FileInfo(outWav).Length < new FileInfo(inWav).Length * 0.85, "Dead-air export did not shrink file");
    });

    private static void LocalLlmPrefersCuda12Backend()
    {
        IReadOnlyList<string> ordered = LocalLlmTranslationService.FindLlamaServersOrdered();
        Require(ordered.Count > 0, "Expected at least one llama-server.exe backend on disk");
        Require(ordered[0].Contains("cuda12", StringComparison.OrdinalIgnoreCase),
            $"Expected cuda12 llama-server.exe first, got {ordered[0]}");
        string model = LocalLlmTranslationService.FindTranslationModel();
        Require(File.Exists(model), $"Expected Gemma GGUF translation model on disk, got '{model}'");
    }

    private static void MpvEngineSwitchesMediaCleanlyAfterStemFilter()
    {
        Exception? failure = null;
        Thread sta = new(() =>
        {
            try
            {
                RunMpvSwitchingCore();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static void RunMpvSwitchingCore() => WithTestRoot(root =>
    {
        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
        Require(ffmpeg.Ready, "FFmpeg required for MpvEngine switching test");

        string v1 = Path.Combine(root, "vid1.mp4");
        string v2 = Path.Combine(root, "vid2.mp4");
        string a1 = Path.Combine(root, "aud1.wav");
        string s1 = Path.Combine(root, "vid1.srt");
        File.WriteAllText(s1, "1\n00:00:00,000 --> 00:00:01,500\nFirst clip caption\n\n");

        static void MakeClip(string ff, string args)
        {
            using Process p = Process.Start(new ProcessStartInfo
            {
                FileName = ff,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            p.WaitForExit(15_000);
            Require(p.ExitCode == 0, "FFmpeg clip synthesis failed");
        }

        MakeClip(ffmpeg.FfmpegPath, $"-hide_banner -loglevel error -y -f lavfi -i \"testsrc=size=320x180:rate=24:duration=2\" -f lavfi -i \"sine=f=440:d=2\" -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac \"{v1}\"");
        MakeClip(ffmpeg.FfmpegPath, $"-hide_banner -loglevel error -y -f lavfi -i \"color=c=blue:size=320x180:rate=24:duration=4\" -f lavfi -i \"sine=f=660:d=4\" -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac \"{v2}\"");
        MakeClip(ffmpeg.FfmpegPath, $"-hide_banner -loglevel error -y -f lavfi -i \"sine=f=330:d=3\" -ar 44100 -ac 1 \"{a1}\"");

        using MpvEngine? engine = MpvEngine.TryCreate(out string reason);
        Require(engine is not null, $"MpvEngine.TryCreate failed: {reason}");

        System.Windows.Interop.HwndSourceParameters hp = new("LowbeamSwitchTest") { Width = 320, Height = 180, WindowStyle = 0 };
        using System.Windows.Interop.HwndSource hwndSrc = new(hp);
        nint hwnd = hwndSrc.Handle;

        static EngineSnapshot WaitLoaded(MpvEngine eng, int timeoutMs = 6000)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                EngineSnapshot? snap = eng.Read();
                if (snap is not null && snap.StateCode != 2)
                {
                    return snap;
                }
                Thread.Sleep(35);
            }
            return eng.Read() ?? new EngineSnapshot(0, 0, 2, 0, false, 1.0, 0, 0, 0);
        }

        // 1. Open v1 with subtitle, attach external audio & lavfi-complex stem filter
        Require(engine!.Open(v1, s1, hwnd, 0, startPaused: true), "Failed to open v1");
        EngineSnapshot s1Snap = WaitLoaded(engine);
        Require(s1Snap.StateCode != 7 && s1Snap.LengthMilliseconds is >= 1500 and <= 2600, $"v1 failed or wrong duration: state={s1Snap.StateCode}, len={s1Snap.LengthMilliseconds}");

        engine.AddAudioTrack(a1, "Voice");
        engine.SetStemMix(1, 2, voiceOn: true, musicOn: false, originalTrack: 1);

        // 2. Rapidly switch to v2 (must clear lavfi-complex & NOT fail with end-file error or stale duration)
        Require(engine.Open(v2, null, hwnd, 0, startPaused: true), "Failed to open v2");
        EngineSnapshot? immediate = engine.Read();
        Require(immediate is null || immediate.StateCode == 2 && immediate.LengthMilliseconds == 0,
            "Read() leaked previous file's length before new file loaded");

        EngineSnapshot s2Snap = WaitLoaded(engine);
        Require(s2Snap.StateCode != 7 && s2Snap.LengthMilliseconds >= 3400, $"v2 failed after stem filter: state={s2Snap.StateCode}, len={s2Snap.LengthMilliseconds}");

        // 3. Switch to audio a1 and back to v1 cleanly
        Require(engine.Open(a1, null, hwnd, 0, startPaused: true), "Failed to open audio a1");
        EngineSnapshot a1Snap = WaitLoaded(engine);
        Require(a1Snap.StateCode != 7 && a1Snap.LengthMilliseconds >= 2400, $"a1 failed: state={a1Snap.StateCode}, len={a1Snap.LengthMilliseconds}");

        Require(engine.Open(v1, s1, hwnd, 0, startPaused: false), "Failed to reopen v1");
        EngineSnapshot s1Reopen = WaitLoaded(engine);
        Require(s1Reopen.StateCode != 7 && s1Reopen.LengthMilliseconds is >= 1500 and <= 2600, $"v1 reopen failed: state={s1Reopen.StateCode}, len={s1Reopen.LengthMilliseconds}");

        // 4. Rapid back-to-back switch (abort v1 mid-load and switch to v2 after 20ms)
        Require(engine.Open(v1, null, hwnd, 0, startPaused: true), "Failed to start rapid v1");
        Thread.Sleep(20);
        Require(engine.Open(v2, null, hwnd, 0, startPaused: true), "Failed to preempt with rapid v2");
        EngineSnapshot rapidV2 = WaitLoaded(engine);
        Require(rapidV2.StateCode != 7 && rapidV2.LengthMilliseconds >= 3400, $"rapid v2 failed: state={rapidV2.StateCode}, len={rapidV2.LengthMilliseconds}");
    });

    private static void PictureBlendServiceBlendsCorrectly()
    {
        static System.Windows.Media.Imaging.BitmapSource MakeSolid(int w, int h, byte v)
        {
            byte[] buf = new byte[w * h * 4];
            for (int i = 0; i < buf.Length; i += 4)
            {
                buf[i] = v; buf[i + 1] = v; buf[i + 2] = v; buf[i + 3] = 255;
            }
            var wb = new System.Windows.Media.Imaging.WriteableBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            wb.WritePixels(new System.Windows.Int32Rect(0, 0, w, h), buf, w * 4, 0);
            wb.Freeze();
            return wb;
        }

        var orig = MakeSolid(2, 2, 0);
        var rest2x = MakeSolid(4, 4, 255);

        var b0 = PictureBlendService.Blend(orig, rest2x, 0.0);
        Require(b0.PixelWidth == 4 && b0.PixelHeight == 4, "0% blend must match restored 2x size");
        byte[] p0 = PictureBlendService.CopyBgra32(b0, out _);
        Require(p0[0] == 0 && p0[1] == 0 && p0[2] == 0, $"0% blend expected 0, got {p0[0]}");

        var b50 = PictureBlendService.Blend(orig, rest2x, 0.5);
        byte[] p50 = PictureBlendService.CopyBgra32(b50, out _);
        Require(p50[0] is >= 127 and <= 128, $"50% blend expected ~128, got {p50[0]}");

        var b100 = PictureBlendService.Blend(orig, rest2x, 1.0);
        byte[] p100 = PictureBlendService.CopyBgra32(b100, out _);
        Require(p100[0] == 255, $"100% blend expected 255, got {p100[0]}");
    }

    private static void MpvEngineParseUserConfWorks()
    {
        var parsed = MpvEngine.ParseUserConf(
            "# comment line\n\ndeband=yes\nwid=999\nconfig=yes\ninput-default-bindings=yes\nsub-font-size = 46\n");
        Require(parsed.Count == 2, $"Expected 2 safe overrides, got {parsed.Count}");
        Require(parsed[0] == ("deband", "yes"), $"Unexpected first override: {parsed[0]}");
        Require(parsed[1] == ("sub-font-size", "46"), $"Unexpected second override: {parsed[1]}");
        Require(File.Exists(LowbeamPaths.PulseUpscaleScript), "Missing pulse_upscale.py");
    }

    private static void WindowsFileAssociationCoversAll35MediaExtensions()
    {
        Require(WindowsFileAssociationService.AdmittedExtensions.Count == MediaRegistry.AllSupportedExtensions.Count,
            $"Expected {MediaRegistry.AllSupportedExtensions.Count} extensions, got {WindowsFileAssociationService.AdmittedExtensions.Count}");
        foreach (string ext in new[] { ".mp4", ".opus", ".jpg", ".webp", ".heic", ".jxl", ".mts", ".alac", ".dng" })
        {
            Require(WindowsFileAssociationService.AdmittedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase),
                $"Missing admitted extension {ext}");
        }
    }

    private static int VerifyHardToHearMatrix(string manifestPath, string outputPath)
    {
        string fullManifestPath = Path.GetFullPath(manifestPath);
        string fullOutputPath = Path.GetFullPath(outputPath);
        SpeechFixtureManifest? fixtureManifest = JsonSerializer.Deserialize<SpeechFixtureManifest>(
            File.ReadAllText(fullManifestPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (fixtureManifest is null || fixtureManifest.Fixtures.Count == 0)
        {
            Console.Error.WriteLine("The authorized speech-fixture manifest is empty or invalid.");
            return 1;
        }

        LocalTranscriptionRuntimeStore runtimeStore = new();
        LocalTranscriptionAdmission? admission = runtimeStore.TryLoad() ?? runtimeStore.TryRegisterInstalledDefault();
        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
        if (admission?.Ready != true || !ffmpeg.Ready)
        {
            Console.Error.WriteLine(admission?.Summary ?? ffmpeg.Summary);
            return 1;
        }

        string outputDirectory = Path.GetDirectoryName(fullOutputPath) ?? Path.GetTempPath();
        Directory.CreateDirectory(outputDirectory);
        string cacheRoot = Path.Combine(outputDirectory, "hard-to-hear-evaluation-cache");
        LocalTranscriptionService service = new(
            cacheRoot,
            ffmpeg,
            admission.Manifest,
            new WhisperCppTranscriptionWorker());
        List<object> results = [];
        int failedFixtures = 0;
        foreach (SpeechFixtureDefinition fixture in fixtureManifest.Fixtures)
        {
            Console.WriteLine($"RUN   {fixture.Id} · {fixture.Category} · {fixture.Language}");
            try
            {
                LocalTranscriptionLanguage language = fixture.Language.ToLowerInvariant() switch
                {
                    "english" => LocalTranscriptionLanguage.English,
                    "spanish" => LocalTranscriptionLanguage.Spanish,
                    "french" => LocalTranscriptionLanguage.French,
                    _ => LocalTranscriptionLanguage.Auto
                };
                HardToHearTranscriptionResult generated = service.GenerateHardToHearRangeAsync(
                    fixture.Path,
                    checked((long)Math.Round(fixture.RangeStartSeconds * 1000)),
                    checked((long)Math.Round(fixture.RangeEndSeconds * 1000)),
                    language).GetAwaiter().GetResult();
                string originalText = JoinTranscript(generated.Original);
                string relaxedText = JoinTranscript(generated.RelaxedAlternative);
                WordComparison originalComparison = CompareWords(fixture.ExpectedText, originalText);
                WordComparison relaxedComparison = CompareWords(fixture.ExpectedText, relaxedText);
                results.Add(new
                {
                    fixture.Id,
                    fixture.Category,
                    fixture.Language,
                    fixture.Path,
                    fixture.ExpectSpeech,
                    fixture.ExpectedText,
                    fixture.Notes,
                    original = new
                    {
                        text = originalText,
                        generated.Original.SourcePath,
                        comparison = originalComparison,
                        inventedSpeech = !fixture.ExpectSpeech && originalComparison.Insertions > 0
                    },
                    relaxed = new
                    {
                        text = relaxedText,
                        generated.RelaxedAlternative.SourcePath,
                        comparison = relaxedComparison,
                        inventedSpeech = !fixture.ExpectSpeech && relaxedComparison.Insertions > 0
                    },
                    generated.FromCache,
                    status = "completed"
                });
                Console.WriteLine($"      original: {originalText}");
                Console.WriteLine($"      relaxed:  {relaxedText}");
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or InvalidOperationException or
                InvalidDataException or ArgumentException)
            {
                failedFixtures++;
                results.Add(new
                {
                    fixture.Id,
                    fixture.Category,
                    fixture.Language,
                    fixture.Path,
                    fixture.ExpectSpeech,
                    fixture.ExpectedText,
                    fixture.Notes,
                    error = exception.Message,
                    status = "failed"
                });
                Console.WriteLine($"FAIL  {fixture.Id}: {exception.Message}");
            }
        }

        object report = new
        {
            schemaVersion = 1,
            evaluatedAtUtc = DateTimeOffset.UtcNow,
            fixtureManifest.Authorization,
            fixtureManifest.Limitations,
            engine = admission.Manifest.EngineId,
            engineVersion = admission.Manifest.EngineVersion,
            model = admission.Manifest.ModelName,
            resultCount = results.Count,
            results
        };
        File.WriteAllText(
            fullOutputPath,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        Console.WriteLine(fullOutputPath);
        return failedFixtures == 0 ? 0 : 1;
    }

    private static string JoinTranscript(TimedTextDocument document)
    {
        string text = string.Join(" ", document.Cues.Select(cue => cue.Text)).Trim();
        return text.Equals("[unclear or inaudible]", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : text;
    }

    private static WordComparison CompareWords(string expectedText, string actualText)
    {
        string[] expected = NormalizeWords(expectedText);
        string[] actual = NormalizeWords(actualText);
        int[,] cost = new int[expected.Length + 1, actual.Length + 1];
        for (int row = 0; row <= expected.Length; row++)
        {
            cost[row, 0] = row;
        }
        for (int column = 0; column <= actual.Length; column++)
        {
            cost[0, column] = column;
        }
        for (int row = 1; row <= expected.Length; row++)
        {
            for (int column = 1; column <= actual.Length; column++)
            {
                int substitution = cost[row - 1, column - 1] +
                    (expected[row - 1] == actual[column - 1] ? 0 : 1);
                cost[row, column] = Math.Min(
                    substitution,
                    Math.Min(cost[row - 1, column] + 1, cost[row, column - 1] + 1));
            }
        }

        int substitutions = 0;
        int deletions = 0;
        int insertions = 0;
        int i = expected.Length;
        int j = actual.Length;
        while (i > 0 || j > 0)
        {
            if (i > 0 && j > 0 && expected[i - 1] == actual[j - 1] && cost[i, j] == cost[i - 1, j - 1])
            {
                i--;
                j--;
            }
            else if (i > 0 && j > 0 && cost[i, j] == cost[i - 1, j - 1] + 1)
            {
                substitutions++;
                i--;
                j--;
            }
            else if (i > 0 && cost[i, j] == cost[i - 1, j] + 1)
            {
                deletions++;
                i--;
            }
            else
            {
                insertions++;
                j--;
            }
        }

        double? wordErrorRate = expected.Length == 0
            ? null
            : Math.Round((double)(substitutions + deletions + insertions) / expected.Length, 4);
        return new(
            expected.Length,
            actual.Length,
            substitutions,
            deletions,
            insertions,
            wordErrorRate,
            substitutions == 0 && deletions == 0 && insertions == 0);
    }

    private static string[] NormalizeWords(string text)
    {
        StringBuilder builder = new(text.Length);
        foreach (char character in text.ToLowerInvariant())
        {
            builder.Append(char.IsLetterOrDigit(character) ? character : ' ');
        }
        return builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed record SpeechFixtureManifest(
        int SchemaVersion,
        string Authorization,
        string Limitations,
        IReadOnlyList<SpeechFixtureDefinition> Fixtures);

    private sealed record SpeechFixtureDefinition(
        string Id,
        string Category,
        string Language,
        string Path,
        double DurationSeconds,
        double RangeStartSeconds,
        double RangeEndSeconds,
        bool ExpectSpeech,
        string ExpectedText,
        string Notes);

    private sealed record WordComparison(
        int ExpectedWords,
        int ActualWords,
        int Substitutions,
        int Deletions,
        int Insertions,
        double? WordErrorRate,
        bool LiteralMatch);

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void RequireThrows<TException>(Action action, string message)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private sealed class DeterministicTranscriptionWorker : ILocalTranscriptionWorker
    {
        internal int RunCount { get; private set; }

        internal List<LocalTranscriptionOptions> Options { get; } = [];

        public Task RunAsync(
            LocalTranscriptionWorkerManifest manifest,
            string wavePath,
            string outputSrtPath,
            LocalTranscriptionOptions options,
            IProgress<LocalTranscriptionProgress>? progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(File.Exists(wavePath) && new FileInfo(wavePath).Length > 44,
                "local worker did not receive prepared audio");
            RunCount++;
            Options.Add(options);
            progress?.Report(new("transcribing", 0.75, "Acceptance transcript generated locally"));
            File.WriteAllText(
                outputSrtPath,
                "1\n00:00:00,250 --> 00:00:01,500\nPrivate playback.\n\n" +
                "2\n00:00:01,500 --> 00:00:03,750\nLowbeam keeps media local.\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return Task.CompletedTask;
        }
    }

    private sealed class InvalidUnicodeTranscriptionWorker : ILocalTranscriptionWorker
    {
        public Task RunAsync(
            LocalTranscriptionWorkerManifest manifest,
            string wavePath,
            string outputSrtPath,
            LocalTranscriptionOptions options,
            IProgress<LocalTranscriptionProgress>? progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.WriteAllBytes(outputSrtPath, [0xFF, 0xFE, 0xFF]);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryFileAssociationStore : IFileAssociationStore
    {
        private readonly Dictionary<string, Dictionary<string, string>> _keys =
            new(StringComparer.OrdinalIgnoreCase);

        public string? Read(string keyPath, string valueName) =>
            _keys.TryGetValue(keyPath, out Dictionary<string, string>? values) &&
            values.TryGetValue(valueName, out string? value)
                ? value
                : null;

        public bool KeyExists(string keyPath) => _keys.ContainsKey(keyPath);

        public void Write(string keyPath, string valueName, string value)
        {
            if (!_keys.TryGetValue(keyPath, out Dictionary<string, string>? values))
            {
                values = new(StringComparer.OrdinalIgnoreCase);
                _keys[keyPath] = values;
            }
            values[valueName] = value;
        }

        public void DeleteValue(string keyPath, string valueName)
        {
            if (_keys.TryGetValue(keyPath, out Dictionary<string, string>? values))
            {
                values.Remove(valueName);
            }
        }

        public void DeleteTree(string keyPath)
        {
            string prefix = keyPath + "\\";
            foreach (string path in _keys.Keys
                .Where(path => path.Equals(keyPath, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToArray())
            {
                _keys.Remove(path);
            }
        }
    }

    private static void LocalTranscriptionEngineAndCleanAudioSeparateCacheKeys() => WithTestRoot(root =>
    {
        string mediaPath = CreateMedia(root, "sample.mp4", [1, 2, 3, 4]);
        FileInfo media = new(mediaPath);
        LocalTranscriptionWorkerManifest manifest = CreateTranscriptionManifest(root);
        LocalTranscriptionService service = new(
            Path.Combine(root, "cache"),
            FfmpegRuntimeValidator.Validate(),
            manifest,
            new WhisperCppTranscriptionWorker());

        string fwKey = service.CreateCacheKey(media, new LocalTranscriptionOptions(
            Engine: LocalTranscriptionEngine.FasterWhisperLargeV3,
            CleanAudio: false));
        string turboKey = service.CreateCacheKey(media, new LocalTranscriptionOptions(
            Engine: LocalTranscriptionEngine.WhisperCppTurbo,
            CleanAudio: false));
        string parakeetKey = service.CreateCacheKey(media, new LocalTranscriptionOptions(
            Engine: LocalTranscriptionEngine.ParakeetV3,
            CleanAudio: false));
        string cleanTurboKey = service.CreateCacheKey(media, new LocalTranscriptionOptions(
            Engine: LocalTranscriptionEngine.WhisperCppTurbo,
            CleanAudio: true));
        string geminiKey = service.CreateCacheKey(media, new LocalTranscriptionOptions(
            Engine: LocalTranscriptionEngine.GeminiTranscribe1,
            CleanAudio: false));

        Require(fwKey != turboKey, "FasterWhisperLargeV3 and WhisperCppTurbo must not share cache keys");
        Require(turboKey != parakeetKey, "WhisperCppTurbo and ParakeetV3 must not share cache keys");
        Require(fwKey != parakeetKey, "FasterWhisperLargeV3 and ParakeetV3 must not share cache keys");
        Require(turboKey != cleanTurboKey, "CleanAudio=true and CleanAudio=false must not share cache keys");
        Require(geminiKey != fwKey && geminiKey != turboKey && geminiKey != parakeetKey,
            "GeminiTranscribe1 must have its own distinct cache key");
    });

    private static void SingleInstanceBridgeBatchesMultiSelectOverPipe()
    {
        string id = Guid.NewGuid().ToString("N");
        string mutexName = $@"Local\Lowbeam.Test.Mutex.{id}";
        string pipeName = $"Lowbeam.Test.Pipe.{id}";
        using SingleInstanceBridge primary = new(mutexName, pipeName);
        Require(primary.TryAcquirePrimary(), "Expected primary test bridge to acquire mutex");

        using ManualResetEventSlim gotBatch = new(false);
        IReadOnlyList<string>? received = null;
        primary.StartListening(onBatch: null, burstWindowMs: 450);

        using SingleInstanceBridge secondary = new(mutexName, pipeName);
        Require(!secondary.TryAcquirePrimary(), "Expected secondary test bridge to detect primary");
        Require(SingleInstanceBridge.SendPaths([@"C:\media\a.mp4", @"C:\media\b.mp4"], pipeName), "First pipe send failed");
        Thread.Sleep(30);
        Require(SingleInstanceBridge.SendPaths([@"C:\media\c.mp4"], pipeName), "Second pipe send failed");

        Thread.Sleep(260);
        primary.AttachBatchHandler(batch =>
        {
            received = batch;
            gotBatch.Set();
        });

        Require(gotBatch.Wait(3000), "Timed out waiting for multi-select batch");
        Require(received is not null && received.Count == 3, $"Expected 3 batched paths, got {received?.Count ?? 0}");
        Require(received![0] == @"C:\media\a.mp4" && received[1] == @"C:\media\b.mp4" && received[2] == @"C:\media\c.mp4",
            "Batched paths arrived out of order or corrupted");

        Thread.Sleep(550);
        using SingleInstanceBridge nextWindow = new(mutexName, pipeName);
        Require(nextWindow.TryAcquirePrimary(), "Expected new instance to acquire primary after burst window expires");
    }

    private static void AppXamlComboBoxTemplateUsesPartPopup()
    {
        string appXaml = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "App.xaml"));
        Require(appXaml.Contains("x:Name=\"PART_Popup\"", StringComparison.Ordinal),
            "App.xaml ComboBox ControlTemplate must name its Popup PART_Popup");
        Require(!appXaml.Contains("Popup x:Name=\"Popup\"", StringComparison.Ordinal),
            "App.xaml ComboBox ControlTemplate must not use non-standard x:Name=\"Popup\"");
    }

    private static void MusicOffCacheFolderSeparatesStemEngines() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "song.mp4", [1, 2, 3, 4]);
        string origEngine = EnhanceCopyService.StemEngine;
        try
        {
            EnhanceCopyService.StemEngine = "sub_roformer";
            string subDir = EnhanceCopyService.MusicOffCacheFolder(media);
            EnhanceCopyService.StemEngine = "sc_former";
            string scDir = EnhanceCopyService.MusicOffCacheFolder(media);
            Require(!string.Equals(subDir, scDir, StringComparison.OrdinalIgnoreCase),
                "MusicOffCacheFolder must separate sub_roformer and sc_former caches");
        }
        finally
        {
            EnhanceCopyService.StemEngine = origEngine;
        }
    });

    private static void SingleInstanceBridgeRapidCancelDisposeHasNoExceptions()
    {
        List<Exception> unobserved = [];
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            lock (unobserved)
            {
                unobserved.Add(args.Exception);
            }
            args.SetObserved();
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            for (int round = 0; round < 5; round++)
            {
                string id = Guid.NewGuid().ToString("N");
                string mutexName = $@"Local\Lowbeam.Race.Mutex.{id}";
                string pipeName = $"Lowbeam.Race.Pipe.{id}";
                using SingleInstanceBridge bridge = new(mutexName, pipeName);
                Require(bridge.TryAcquirePrimary(), "Expected race test bridge to acquire primary");
                bridge.StartListening(_ => { }, burstWindowMs: 40);
                for (int i = 0; i < 6; i++)
                {
                    SingleInstanceBridge.SendPaths([$"C:\\media\\clip_{i}.mp4"], pipeName, timeoutMs: 250);
                }
                bridge.ReleaseBurstWindow();
                bridge.Dispose();
            }
            Thread.Sleep(100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            lock (unobserved)
            {
                Require(unobserved.Count == 0,
                    $"Unexpected unobserved task exceptions: {string.Join("; ", unobserved.Select(e => e.GetBaseException().Message))}");
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    private static void LockedTranscriptStoreRoundTripAndToggle() => WithTestRoot(root =>
    {
        string media = CreateMedia(root, "movie.mp4", [1, 2, 3, 4]);
        string srcSrt = Path.Combine(root, "src.srt");
        File.WriteAllText(srcSrt, "1\r\n00:00:00,500 --> 00:00:02,000\r\nLocked line\r\n\r\n");
        string lockRoot = Path.Combine(root, "locked");

        Require(!LockedTranscriptStore.TryGetState(media, lockRoot).Exists, "Unlocked file should report Exists=false");
        LockedTranscriptState locked = LockedTranscriptStore.Lock(media, srcSrt, "Gemini Transcribe 1", lockRoot);
        Require(locked.Exists && locked.UseLocked && File.Exists(locked.SrtPath), "Locked state did not persist");
        Require(File.ReadAllText(locked.SrtPath).Contains("Locked line", StringComparison.Ordinal), "Locked SRT content mismatch");

        LockedTranscriptState paused = LockedTranscriptStore.SetUseLocked(media, false, lockRoot);
        Require(paused.Exists && !paused.UseLocked, "SetUseLocked(false) did not persist");
        LockedTranscriptState resumed = LockedTranscriptStore.SetUseLocked(media, true, lockRoot);
        Require(resumed.Exists && resumed.UseLocked, "SetUseLocked(true) did not persist");

        LockedTranscriptStore.Unlock(media, lockRoot);
        Require(!LockedTranscriptStore.TryGetState(media, lockRoot).Exists, "Unlock did not remove locked state");

        string srcVtt = Path.Combine(root, "src.vtt");
        File.WriteAllText(srcVtt, "WEBVTT\r\n\r\n00:01.000 --> 00:02.500\r\nWebVTT line\r\n\r\n");
        LockedTranscriptState lockedVtt = LockedTranscriptStore.Lock(media, srcVtt, "VTT sidecar", lockRoot);
        TimedTextDocument parsedLockedVtt = TimedTextService.Load(lockedVtt.SrtPath);
        Require(parsedLockedVtt.Format == TimedTextFormat.SubRip && parsedLockedVtt.Cues.Count == 1 && parsedLockedVtt.Cues[0].Text == "WebVTT line",
            "Locking a WebVTT file must convert cleanly to valid SubRip SRT");
    });

    private static void GeminiApiKeyStoreDpapiRoundTrip() => WithTestRoot(root =>
    {
        string keyPath = Path.Combine(root, "gemini-key.dpapi");
        Require(string.IsNullOrEmpty(GeminiApiKeyStore.Load(keyPath)) || !GeminiApiKeyStore.HasSavedKey(keyPath),
            "New DPAPI path should not report saved key");
        GeminiApiKeyStore.Save("AIzaTestKey1234567890", keyPath);
        Require(GeminiApiKeyStore.HasSavedKey(keyPath), "Saved DPAPI file missing");
        string rawBytesAsText = File.ReadAllText(keyPath);
        Require(!rawBytesAsText.Contains("AIzaTestKey", StringComparison.Ordinal), "API key must be DPAPI-encrypted on disk");
        Require(GeminiApiKeyStore.Load(keyPath) == "AIzaTestKey1234567890", "DPAPI round trip failed");
        GeminiApiKeyStore.Clear(keyPath);
        Require(!GeminiApiKeyStore.HasSavedKey(keyPath), "Clear did not delete DPAPI file");
    });

    private static void SoundModeSubtitleParityAndHelpersWork() => WithTestRoot(root =>
    {
        Require(MainWindow.ResolveNonDuplicateSpeakerBadge("Speaker 1", "Speaker 1: Hola") == string.Empty,
            "Should suppress duplicate speaker badge when cue already starts with Speaker 1:");
        Require(MainWindow.ResolveNonDuplicateSpeakerBadge("Speaker 2", "Hello there") == "[Speaker 2] ",
            "Should keep speaker badge when cue text has no Speaker N: prefix");

        string stemPath = Path.Combine(root, "stem-engine.txt");
        Require(MainWindow.LoadStemEngine(stemPath) == "bandit_v2", "Default stem engine should be bandit_v2");
        MainWindow.SaveStemEngine("sc_former", stemPath);
        Require(MainWindow.LoadStemEngine(stemPath) == "sc_former", "Stem engine round trip failed for sc_former");
        MainWindow.SaveStemEngine("unknown_value", stemPath);
        Require(MainWindow.LoadStemEngine(stemPath) == "bandit_v2", "Invalid stem engine should normalize to bandit_v2");

        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                MainWindow window = new();
                try
                {
                    string[] requiredControls =
                    [
                        "SoundTabTranscribe", "SoundTabRestore",
                        "SoundTranscribeTabContent", "SoundRestoreTabContent",
                        "SoundAutoSubsToggle", "SoundRedoSubsButton",
                        "SoundSubEngineCombo", "SoundSpokenLangCombo",
                        "SoundTranslateToggle", "SoundSoundCuesToggle",
                        "SoundIgnoreMusicToggle", "SoundCatchQuietToggle",
                        "SoundLockSubsButton", "SoundUseLockedToggle",
                        "SoundStemEngineCombo", "SoundInspectorVoicesValueText",
                        "SoundTextFilterBox", "SoundTextFilterClearBtn",
                        "SoundTranscribeProgressBar", "SoundInlineEditBar",
                        "SoundTranscriptEmptyPanel"
                    ];
                    foreach (string name in requiredControls)
                    {
                        Require(window.FindName(name) is not null, $"Sound Mode control missing: {name}");
                    }
                }
                finally
                {
                    window.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }
    });

    private static void SoundEventTaggerSdhPacingWorks()
    {
        Require(SoundEventTagger.IsInstalled(), "SoundEventTagger.IsInstalled() should be true once YAMNet is installed");

        string speechSrt = "1\r\n00:00:01,000 --> 00:00:03,000\r\nHold on.\r\n";
        List<SoundEventTagger.SoundCue> cues =
        [
            new(0.5, 1.5, "[Heavy breathing]", true),
            new(2.0, 3.0, "[Heavy breathing]", true),
            new(2.2, 2.8, "[Slapping]", true),
            new(6.8, 7.8, "[Heavy breathing]", true),
            new(7.1, 8.1, "[Moaning]", true)
        ];
        string merged = SoundEventTagger.MergeIntoSrt(speechSrt, cues);
        TimedTextDocument doc = TimedTextService.ParseSubRipText(merged);
        int breathingCount = doc.Cues.Count(c => c.Text == "[Heavy breathing]");
        Require(breathingCount == 2, $"Expected 2 [Heavy breathing] cues after 6s SDH cooldown, got {breathingCount}");
        Require(doc.Cues.Any(c => c.Text == "[Slapping]"), "Distinct [Slapping] cue should not be blocked by [Heavy breathing] cooldown");
        Require(doc.Cues.Any(c => c.Text == "[Moaning]"), "Distinct [Moaning] cue should be preserved");

        WithTestRoot(root =>
        {
            string wavPath = Path.Combine(root, "yamnet_smoke.wav");
            byte[] wav = new byte[44 + (32000 * 2)];
            System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
            BitConverter.TryWriteBytes(wav.AsSpan(4), wav.Length - 8);
            System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8);
            BitConverter.TryWriteBytes(wav.AsSpan(16), 16);
            BitConverter.TryWriteBytes(wav.AsSpan(20), (short)1);
            BitConverter.TryWriteBytes(wav.AsSpan(22), (short)1);
            BitConverter.TryWriteBytes(wav.AsSpan(24), 16000);
            BitConverter.TryWriteBytes(wav.AsSpan(28), 32000);
            BitConverter.TryWriteBytes(wav.AsSpan(32), (short)2);
            BitConverter.TryWriteBytes(wav.AsSpan(34), (short)16);
            System.Text.Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
            BitConverter.TryWriteBytes(wav.AsSpan(40), 32000 * 2);
            File.WriteAllBytes(wavPath, wav);

            List<SoundEventTagger.SoundCue> tagged = SoundEventTagger.Tag(wavPath, CancellationToken.None);
            Require(tagged is not null, "SoundEventTagger.Tag must execute cleanly on 16 kHz mono WAV");
        });
    }

    private static void KandinskyImageSrPicturesWiringWorks()
    {
        Require(File.Exists(LowbeamPaths.KandinskySrScript), $"Missing Kandinsky script: {LowbeamPaths.KandinskySrScript}");
        string gguf = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "KandinskySR", "Kandinsky-ImageSR-2.0-x1-Q8_0.gguf");
        Require(File.Exists(gguf), $"Missing Kandinsky Q8_0 weights: {gguf}");

        Require(MainWindow.FormatKandinskyCreativityLabel(0) == "0 · Strict", "Level 0 label mismatch");
        Require(MainWindow.FormatKandinskyCreativityLabel(2) == "2 · Safe Faces", "Level 2 label mismatch");
        Require(MainWindow.FormatKandinskyCreativityLabel(4) == "4 · Balanced", "Level 4 label mismatch");
        Require(MainWindow.FormatKandinskyCreativityLabel(5) == "5 · Balanced", "Level 5 label mismatch");
        Require(MainWindow.FormatKandinskyCreativityLabel(6) == "6 · Extreme", "Level 6 label mismatch");
        Require(MainWindow.FormatKandinskyCreativityLabel(8) == "8 · Extreme", "Level 8 label mismatch");
        Require(MainWindow.FormatKandinskyCreativityHint(2).Contains("Most accurate", StringComparison.Ordinal), "Level 2 hint mismatch");
        Require(MainWindow.FormatKandinskyCreativityHint(4).Contains("Balanced", StringComparison.Ordinal), "Level 4 hint mismatch");
        Require(MainWindow.FormatKandinskyCreativityHint(7).Contains("bad for real faces", StringComparison.Ordinal), "Level 7 hint mismatch");

        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                MainWindow window = new();
                try
                {
                    foreach (string name in new[]
                    {
                        "PictureKandinskyScale1Radio",
                        "PictureKandinskyScale2Radio",
                        "PictureKandinskyScale4Radio",
                        "PictureKandinskyCreativitySlider",
                        "PictureKandinskyCreativityText",
                        "PictureKandinskyCreativityHintText",
                        "PictureKandinskyRunBtn"
                    })
                    {
                        Require(window.FindName(name) is not null, $"Missing Kandinsky UI control: {name}");
                    }
                }
                finally
                {
                    window.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }
    }

    private static void PicturesModeUxUpgradeWorks()
    {
        string stdMeta = MainWindow.FormatPictureMeta(2, 12, 1920, 1080, null, null, ".png", 2_097_152);
        Require(stdMeta == "Photo 3 of 12 · 1920×1080 · PNG · 2.0 MB", $"Unexpected standard meta: {stdMeta}");
        string upMeta = MainWindow.FormatPictureMeta(0, 5, 160, 240, 640, 960, ".jpg", 420_000);
        Require(upMeta == "Photo 1 of 5 · 160×240 → 640×960 · JPG · 410 KB", $"Unexpected upscaled meta: {upMeta}");

        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                MainWindow window = new();
                try
                {
                    foreach (string name in new[]
                    {
                        "PictureTabRestore", "PictureTabEdit",
                        "PictureRestoreTabContent", "PictureEditTabContent",
                        "PictureEmptyState", "PictureCheckerBackdrop",
                        "PicturePrevBtn", "PictureNextBtn",
                        "PictureCommitRestoreBtn", "PictureCopyImageBtn",
                        "EraseBrushSizeSlider", "EraseBrushSizeText"
                    })
                    {
                        Require(window.FindName(name) is not null, $"Missing Pictures UX control: {name}");
                    }
                }
                finally
                {
                    window.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }
    }

    private static void FolderNavigationAndNaturalSortWork() => WithTestRoot(root =>
    {
        string ep1 = CreateMedia(root, "ep1.mp4", [1]);
        string ep2 = CreateMedia(root, "ep2.mp4", [1]);
        string ep10 = CreateMedia(root, "ep10.mp4", [1]);
        string song1 = CreateMedia(root, "song1.mp3", [1]);
        string song2 = CreateMedia(root, "song2.mp3", [1]);
        string img1 = CreateMedia(root, "img1.png", [1]);
        string img2 = CreateMedia(root, "img2.png", [1]);
        string img10 = CreateMedia(root, "img10.png", [1]);
        string textFile = CreateMedia(root, "readme.txt", [1]);
        string srtFile = CreateMedia(root, "ep1.srt", [1]);

        MediaFolderNavigator.AdjacentMediaResult? v1Next = MediaFolderNavigator.FindAdjacent(ep1, +1, MediaRegistry.IsVideo);
        Require(v1Next is not null && v1Next.TargetPath == ep2 && v1Next.TargetIndexZeroBased == 1 && v1Next.TotalCount == 3,
            $"Unexpected video next from ep1: {v1Next?.TargetPath}");

        MediaFolderNavigator.AdjacentMediaResult? v2Next = MediaFolderNavigator.FindAdjacent(ep2, +1, MediaRegistry.IsVideo);
        Require(v2Next is not null && v2Next.TargetPath == ep10 && v2Next.TargetIndexZeroBased == 2 && v2Next.TotalCount == 3,
            $"Unexpected video next from ep2: {v2Next?.TargetPath}");

        MediaFolderNavigator.AdjacentMediaResult? v10Next = MediaFolderNavigator.FindAdjacent(ep10, +1, MediaRegistry.IsVideo);
        Require(v10Next is not null && v10Next.TargetPath == ep1 && v10Next.TargetIndexZeroBased == 0 && v10Next.TotalCount == 3,
            $"Unexpected video wrap from ep10: {v10Next?.TargetPath}");

        MediaFolderNavigator.AdjacentMediaResult? v1Prev = MediaFolderNavigator.FindAdjacent(ep1, -1, MediaRegistry.IsVideo);
        Require(v1Prev is not null && v1Prev.TargetPath == ep10 && v1Prev.TargetIndexZeroBased == 2 && v1Prev.TotalCount == 3,
            $"Unexpected video prev wrap from ep1: {v1Prev?.TargetPath}");

        MediaFolderNavigator.AdjacentMediaResult? i2Next = MediaFolderNavigator.FindAdjacent(img2, +1, MediaRegistry.IsImage);
        Require(i2Next is not null && i2Next.TargetPath == img10 && i2Next.TargetIndexZeroBased == 2 && i2Next.TotalCount == 3,
            $"Unexpected image natural next from img2: {i2Next?.TargetPath}");

        IReadOnlyList<string> songs = MediaFolderNavigator.GetSiblingFiles(song1, MediaRegistry.IsAudio);
        Require(songs.SequenceEqual([song1, song2]), "Audio sibling lookup included non-audio or wrong order");

        IReadOnlyList<string> expandedVideos = MediaRegistry.ExpandDroppedPaths([root])
            .Where(MediaRegistry.IsVideo)
            .ToArray();
        Require(expandedVideos.SequenceEqual([ep1, ep2, ep10]), "Folder expansion did not preserve natural sort order");
        Require(MediaRegistry.HasAnySupportedDrop([srtFile]), "HasAnySupportedDrop rejected .srt file");
        Require(!MediaRegistry.HasAnySupportedDrop([textFile]), "HasAnySupportedDrop accepted .txt file");
    });

    private static void PicturesExplicitBatchAndLargeFolderNavigationWork() => WithTestRoot(root =>
    {
        for (int i = 1; i <= 95; i++)
        {
            CreateMedia(root, $"photo_{i}.png", [1]);
        }

        string p9 = Path.Combine(root, "photo_9.png");
        string p10 = Path.Combine(root, "photo_10.png");
        string p85 = Path.Combine(root, "photo_85.png");
        string p86 = Path.Combine(root, "photo_86.png");

        IReadOnlyList<string> allPhotos = MediaFolderNavigator.GetSiblingFiles(p9, MediaRegistry.IsImage);
        Require(allPhotos.Count == 95, $"Expected all 95 photos, got {allPhotos.Count}");
        MediaFolderNavigator.AdjacentMediaResult? from9 = MediaFolderNavigator.FindAdjacent(p9, +1, MediaRegistry.IsImage);
        Require(from9 is not null && from9.TargetPath == p10, $"Expected photo_10.png after photo_9.png, got {from9?.TargetPath}");
        MediaFolderNavigator.AdjacentMediaResult? from85 = MediaFolderNavigator.FindAdjacent(p85, +1, MediaRegistry.IsImage);
        Require(from85 is not null && from85.TargetPath == p86 && from85.TotalCount == 95,
            $"Expected photo_86.png after photo_85.png in 95-file folder, got {from85?.TargetPath}");

        Type hostType = typeof(MainWindow).Assembly.GetType("Lowbeam.App.VideoSurfaceHost")
            ?? throw new InvalidOperationException("VideoSurfaceHost type not found");
        Require(hostType.GetEvent("FilesDropped", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is not null,
            "VideoSurfaceHost.FilesDropped event missing");
        Require(hostType.GetMethod("EnsureDropPassthrough", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is not null,
            "VideoSurfaceHost.EnsureDropPassthrough method missing");

        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                MainWindow window = new();
                try
                {
                    var prevBtn = (System.Windows.Controls.Button)GetWindowElement(window, "PreviousButton");
                    var nextBtn = (System.Windows.Controls.Button)GetWindowElement(window, "TransportNextButton");
                    Require((prevBtn.ToolTip?.ToString() ?? "").Contains("previous", StringComparison.OrdinalIgnoreCase),
                        "PreviousButton tooltip did not mention previous file");
                    Require((nextBtn.ToolTip?.ToString() ?? "").Contains("folder", StringComparison.OrdinalIgnoreCase),
                        "TransportNextButton tooltip did not mention folder navigation");
                }
                finally
                {
                    window.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }
    });

    private static void VideoSurfaceHostAcceptsOleAndWmDropFiles() => WithTestRoot(root =>
    {
        string mp4A = CreateMedia(root, "drop_a.mp4", [1, 2, 3]);
        string mp4B = CreateMedia(root, "drop_b.mp4", [4, 5, 6]);
        string txt = CreateMedia(root, "ignore.txt", [7, 8, 9]);

        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                VideoSurfaceHost host = new();
                List<string[]> received = [];
                host.FilesDropped += paths => received.Add(paths);

                Window w = new()
                {
                    Width = 200,
                    Height = 150,
                    Left = -20000,
                    Top = -20000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    Content = host
                };
                w.Show();
                try
                {
                    Require(host.ChildHandle != nint.Zero, "VideoSurfaceHost failed to create ChildHandle");
                    nint oleProp = GetPropW(host.ChildHandle, "OleDropTargetInterface");
                    Require(oleProp != nint.Zero, "RegisterDragDrop did not attach OleDropTargetInterface to ChildHandle");
                    Require(host.OleDropTarget is not null, "VideoSurfaceHost.OleDropTarget was null");

                    VideoSurfaceHost.IOleDropTarget target = host.OleDropTarget!;
                    VideoSurfaceHost.Win32Point pt = new() { X = 10, Y = 10 };

                    uint effMp4 = 1u;
                    var mp4Obj = new CfHdropDataObject([mp4A, mp4B]);
                    Require(target.DragEnter(mp4Obj, 0, pt, ref effMp4) == 0 && effMp4 == 1u,
                        "OLE DragEnter rejected valid MP4 drop");
                    uint dropEff = 1u;
                    Require(target.Drop(mp4Obj, 0, pt, ref dropEff) == 0 && dropEff == 1u,
                        "OLE Drop failed for valid MP4 drop");
                    Require(received.Count == 1 && received[0].SequenceEqual([mp4A, mp4B]),
                        "OLE Drop did not forward exact MP4 paths");

                    uint effTxt = 1u;
                    var txtObj = new CfHdropDataObject([txt]);
                    Require(target.DragEnter(txtObj, 0, pt, ref effTxt) == 0 && effTxt == 0u,
                        "OLE DragEnter accepted unsupported .txt file");
                    _ = target.DragLeave();

                    nint hDrop = AllocCfHdrop([mp4A, mp4B]);
                    _ = SendMessage(host.ChildHandle, 0x0233, hDrop, nint.Zero);
                    Require(received.Count == 2 && received[1].SequenceEqual([mp4A, mp4B]),
                        "WM_DROPFILES did not forward exact MP4 paths");
                }
                finally
                {
                    w.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }
    });

    private static void PlayQueueEntryAndPictureBatchPreservationChecks()
    {
        MethodInfo? playQueue = typeof(MainWindow).GetMethod(
            "PlayQueueEntryAsync",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Require(playQueue is not null && playQueue.ReturnType == typeof(Task<bool>),
            "PlayQueueEntryAsync must return Task<bool>");

        Require(typeof(MainWindow).GetMethod(
            "ShouldSuppressPageMediaNav",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is not null,
            "ShouldSuppressPageMediaNav helper missing");

        Require(typeof(MainWindow).GetMethod(
            "RefreshPictureFilmstripAfterOutput",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is not null,
            "RefreshPictureFilmstripAfterOutput helper missing");

        Require(typeof(MainWindow).GetField(
            "_queueNavigationActive",
            BindingFlags.Instance | BindingFlags.NonPublic) is not null,
            "_queueNavigationActive state field missing");
    }

    private static void Phase2UiVisualsAndMossFormerChecks()
    {
        string mossPy = File.ReadAllText(FindRepositoryFile(Path.Combine("python", "mossformer_rescue.py")));
        Require(mossPy.Contains("chunk_sec = 30.0", StringComparison.Ordinal), "mossformer_rescue.py missing 30s chunking");
        string resemblePy = File.ReadAllText(FindRepositoryFile(Path.Combine("python", "resemble_voice.py")));
        Require(resemblePy.Contains("dry_orig_np", StringComparison.Ordinal), "resemble_voice.py missing true dry audio blend");

        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                MainWindow window = new();
                try
                {
                    var sessionPanel = (System.Windows.FrameworkElement)GetWindowElement(window, "SessionTitlePanel");
                    var scenesRail = (System.Windows.FrameworkElement)GetWindowElement(window, "ScenesRailButton");
                    MethodInfo switchMode = typeof(MainWindow).GetMethod("SwitchMode", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("SwitchMode not found");
                    Type appModeType = typeof(MainWindow).GetNestedType("AppMode", BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("AppMode not found");

                    switchMode.Invoke(window, [Enum.Parse(appModeType, "Pictures")]);
                    Require(sessionPanel.Visibility == Visibility.Collapsed, "SessionTitlePanel bled into Pictures mode");
                    Require(scenesRail.Visibility == Visibility.Collapsed, "ScenesRailButton remained visible in Pictures mode");

                    switchMode.Invoke(window, [Enum.Parse(appModeType, "Sound")]);
                    Require(sessionPanel.Visibility == Visibility.Collapsed, "SessionTitlePanel bled into Sound mode");
                    Require(scenesRail.Visibility == Visibility.Collapsed, "ScenesRailButton remained visible in Sound mode");

                    switchMode.Invoke(window, [Enum.Parse(appModeType, "Watch")]);
                    Require(scenesRail.Visibility == Visibility.Visible, "ScenesRailButton hidden in Watch mode");
                }
                finally
                {
                    window.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }
    }

    private sealed class CfHdropDataObject(string[] paths) : System.Runtime.InteropServices.ComTypes.IDataObject
    {
        private const short CfHdrop = 15;
        private const int DV_E_FORMATETC = unchecked((int)0x80040064);

        public int QueryGetData(ref FORMATETC format) =>
            format.cfFormat == CfHdrop && format.tymed.HasFlag(TYMED.TYMED_HGLOBAL) ? 0 : DV_E_FORMATETC;

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            if (QueryGetData(ref format) != 0)
            {
                throw new COMException("Unsupported format", DV_E_FORMATETC);
            }
            medium = new STGMEDIUM
            {
                tymed = TYMED.TYMED_HGLOBAL,
                unionmember = AllocCfHdrop(paths),
                pUnkForRelease = null
            };
        }

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new NotImplementedException();
        public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut) { formatOut = formatIn; return 1; }
        public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) => throw new NotImplementedException();
        public IEnumFORMATETC EnumFormatEtc(DATADIR direction) => throw new NotImplementedException();
        public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection) { connection = 0; return unchecked((int)0x80040003); }
        public void DUnadvise(int connection) { }
        public int EnumDAdvise(out IEnumSTATDATA? enumAdvise) { enumAdvise = null; return unchecked((int)0x80040003); }
    }

    private static nint AllocCfHdrop(string[] paths)
    {
        string payload = string.Join('\0', paths) + "\0\0";
        byte[] strBytes = Encoding.Unicode.GetBytes(payload);
        const int headerSize = 20; // sizeof(DROPFILES)
        nint hGlobal = GlobalAlloc(0x0042, (nuint)(headerSize + strBytes.Length));
        if (hGlobal == nint.Zero)
        {
            throw new OutOfMemoryException("GlobalAlloc failed");
        }
        nint ptr = GlobalLock(hGlobal);
        try
        {
            Marshal.WriteInt32(ptr, 0, headerSize); // pFiles
            Marshal.WriteInt32(ptr, 4, 0);          // pt.x
            Marshal.WriteInt32(ptr, 8, 0);          // pt.y
            Marshal.WriteInt32(ptr, 12, 0);         // fNC
            Marshal.WriteInt32(ptr, 16, 1);         // fWide = TRUE
            Marshal.Copy(strBytes, 0, ptr + headerSize, strBytes.Length);
        }
        finally
        {
            _ = GlobalUnlock(hGlobal);
        }
        return hGlobal;
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint GetPropW(nint hWnd, string lpString);

    [DllImport("user32")]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("kernel32")]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32")]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32")]
    private static extern bool GlobalUnlock(nint hMem);

    private static void CloudGpuSettingsStoreRoundTripsAndDefaultsToLocal()
    {
        CloudGpuSettings defaults = new();
        Require(!defaults.Enabled, "Cloud GPU must default to local (Enabled=false)");

        string tempDir = Path.Combine(Path.GetTempPath(), "lowbeam_cloud_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string settingsPath = Path.Combine(tempDir, "cloud-gpu.json");
            CloudGpuSettings missingLoaded = CloudGpuSettingsStore.Load(settingsPath);
            Require(!missingLoaded.Enabled, "Missing settings file should default to Enabled=false");

            CloudGpuSettings custom = new(
                Enabled: true,
                RcloneRemote: "gdrive:",
                RemoteFolder: "/LowbeamCloud/",
                NotebookUrl: " https://colab.research.google.com/drive/abc ",
                PollIntervalSeconds: 99,
                TimeoutMinutes: 1);

            CloudGpuSettingsStore.Save(settingsPath, custom);
            CloudGpuSettings loaded = CloudGpuSettingsStore.Load(settingsPath);
            Require(loaded.Enabled, "Saved Enabled=true did not round-trip");
            Require(loaded.RcloneRemote == "gdrive", "RcloneRemote should trim trailing colon");
            Require(loaded.RemoteFolder == "LowbeamCloud", "RemoteFolder should trim slashes");
            Require(loaded.NotebookUrl == "https://colab.research.google.com/drive/abc", "NotebookUrl should trim whitespace");
            Require(loaded.PollIntervalSeconds == 30, "PollIntervalSeconds should clamp to 30");
            Require(loaded.TimeoutMinutes == 5, "TimeoutMinutes should clamp to 5");

            foreach (string toolId in new[] { "darkir", "propainter", "sharper", "smoother" })
            {
                string json = CloudGpuService.BuildJobManifestJson("job-1", toolId, "sample.mp4", toolId == "propainter", 10.5);
                using JsonDocument doc = JsonDocument.Parse(json);
                Require(doc.RootElement.GetProperty("tool").GetString() == toolId, $"Manifest missing tool={toolId}");
                Require(doc.RootElement.GetProperty("input_file").GetString() == "input.mp4", "Manifest missing input_file");
            }

            bool threw = false;
            try
            {
                _ = CloudGpuService.BuildJobManifestJson("job-bad", "unknown_tool", "sample.mp4", false, 5);
            }
            catch (ArgumentException)
            {
                threw = true;
            }
            Require(threw, "Unknown Cloud GPU tool ID must throw ArgumentException");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void CloudGpuRcloneProgressParserHandlesRealStatsLines()
    {
        Require(CloudGpuService.TryParseRcloneProgress("12.34 MiB / 25.00 MiB, 49%, 5.2 MiB/s, ETA 2s", out double p49) && Math.Abs(p49 - 49) < 0.01,
            "Failed to parse 49% from rclone stats line");
        Require(CloudGpuService.TryParseRcloneProgress("100%", out double p100) && Math.Abs(p100 - 100) < 0.01,
            "Failed to parse 100%");
        Require(CloudGpuService.TryParseRcloneProgress("0%", out double p0) && Math.Abs(p0) < 0.01,
            "Failed to parse 0%");
        Require(!CloudGpuService.TryParseRcloneProgress("NOTICE: transferring files", out _),
            "Plain text without % should return false");
    }

    private static void CloudGpuNotebookAndUiControlsMeetContracts()
    {
        string repoRoot = LowbeamPaths.RepoRoot;
        string nbPath = Path.Combine(repoRoot, "colab", "lowbeam_cloud_worker.ipynb");
        Require(File.Exists(nbPath), $"Missing Colab worker notebook: {nbPath}");
        string nbJson = File.ReadAllText(nbPath);
        using JsonDocument doc = JsonDocument.Parse(nbJson);
        Require(doc.RootElement.GetProperty("nbformat").GetInt32() == 4, "Notebook nbformat must be 4");
        Require(nbJson.Contains("MIN_VRAM_GB", StringComparison.Ordinal), "Notebook missing MIN_VRAM_GB guard");
        Require(nbJson.Contains("runtime.unassign()", StringComparison.Ordinal), "Notebook missing runtime.unassign()");
        foreach (string toolId in new[] { "darkir", "propainter", "sharper", "smoother" })
        {
            Require(nbJson.Contains(toolId, StringComparison.Ordinal), $"Notebook missing handler for {toolId}");
        }

        string xamlPath = Path.Combine(repoRoot, "src", "Lowbeam.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);
        foreach (string name in new[]
        {
            "x:Name=\"WatchCloudGpuToggle\"",
            "x:Name=\"SettingsCloudGpuEnabledToggle\"",
            "x:Name=\"SettingsTestCloudGpuButton\"",
            "x:Name=\"SettingsOpenColabWorkerButton\""
        })
        {
            Require(xaml.Contains(name, StringComparison.Ordinal), $"MainWindow.xaml missing {name}");
        }
    }

    private static void Phase3VocalClarityAndSubtitlesChecks()
    {
        Require(EnhanceCopyService.StemEngine == "bandit_v2", $"Default StemEngine should be bandit_v2, got {EnhanceCopyService.StemEngine}");
        string tmpDir = Path.Combine(Path.GetTempPath(), "lowbeam_p3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string stemFile = Path.Combine(tmpDir, "stem-engine.txt");
            Require(MainWindow.LoadStemEngine(stemFile) == "bandit_v2", "Missing stem-engine.txt must default to bandit_v2");
            MainWindow.SaveStemEngine("bandit_roformer_unison", stemFile);
            Require(MainWindow.LoadStemEngine(stemFile) == "bandit_roformer_unison", "bandit_roformer_unison must persist");
            MainWindow.SaveStemEngine("bandit_dnr", stemFile);
            Require(MainWindow.LoadStemEngine(stemFile) == "bandit_dnr", "bandit_dnr must persist");
            MainWindow.SaveStemEngine("bs_roformer", stemFile);
            Require(MainWindow.LoadStemEngine(stemFile) == "bs_roformer", "bs_roformer must persist");
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }

        Require(new LocalTranscriptionOptions(LocalTranscriptionLanguage.Japanese).LanguageCode == "ja", "Japanese code mismatch");
        Require(new LocalTranscriptionOptions(LocalTranscriptionLanguage.Korean).LanguageCode == "ko", "Korean code mismatch");
        Require(new LocalTranscriptionOptions(LocalTranscriptionLanguage.German).LanguageCode == "de", "German code mismatch");
        Require(new LocalTranscriptionOptions(LocalTranscriptionLanguage.Italian).LanguageCode == "it", "Italian code mismatch");
        Require(new LocalTranscriptionOptions(LocalTranscriptionLanguage.Chinese).LanguageCode == "zh", "Chinese code mismatch");
        Require(new LocalTranscriptionOptions(LocalTranscriptionLanguage.Russian).LanguageCode == "ru", "Russian code mismatch");
        Require(new LocalTranscriptionOptions(LocalTranscriptionLanguage.Arabic).LanguageCode == "ar", "Arabic code mismatch");
        Require(new LocalTranscriptionOptions(LocalTranscriptionLanguage.Hindi).LanguageCode == "hi", "Hindi code mismatch");
        Require(new LocalTranscriptionOptions(Engine: LocalTranscriptionEngine.Qwen3Asr).EffectiveEngine == LocalTranscriptionEngine.Qwen3Asr, "Qwen3Asr engine enum mismatch");
        Require(File.Exists(LowbeamPaths.QwenPython), $"Missing .venv-qwen python: {LowbeamPaths.QwenPython}");
        Require(File.Exists(LowbeamPaths.Qwen3AsrScript), $"Missing qwen3_asr.py: {LowbeamPaths.Qwen3AsrScript}");

        string serviceCs = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "LocalTranscriptionService.cs"));
        Require(serviceCs.Contains("pan=mono|c0=0.707*c2+0.5*c0+0.5*c1", StringComparison.Ordinal), "5.1 downmix fix missing");
        Require(serviceCs.Contains("options.Language != LocalTranscriptionLanguage.English", StringComparison.Ordinal), "English-skip Gemma guard missing");
        Require(serviceCs.Contains("preserveEnglish: options.Language == LocalTranscriptionLanguage.BilingualEnEs", StringComparison.Ordinal), "Bilingual preserveEnglish flag missing");

        string xaml = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string expected in new[]
        {
            "Tag=\"bs_roformer\"",
            "Tag=\"bandit_dnr\"",
            "Tag=\"qwen3_asr\"",
            "x:Name=\"WatchTextEngineBadgeText\"",
            "x:Name=\"WatchTranscribeProgressPanel\"",
            "x:Name=\"WatchTranscribeCancelBtn\"",
            "x:Name=\"WatchTranscribeNowBtn\""
        })
        {
            Require(xaml.Contains(expected, StringComparison.Ordinal), $"MainWindow.xaml missing {expected}");
        }
    }

    private static void Phase4EnhanceColorRepairAndDenoiseChecks()
    {
        string shaderPath = Path.Combine(AppContext.BaseDirectory, "Shaders", "lb_whitebalance.glsl");
        Require(File.Exists(shaderPath), $"Missing compiled white balance shader: {shaderPath}");
        string shader = File.ReadAllText(shaderPath);
        Require(shader.Contains("//!PARAM WB_TEMP", StringComparison.Ordinal) && shader.Contains("//!PARAM WB_TINT", StringComparison.Ordinal),
            "lb_whitebalance.glsl missing WB_TEMP/WB_TINT params");

        // Synthetic pink/magenta cast image (R=180, G=110, B=170) -> negative SuggestedTint (pulls green to neutralize pink)
        byte[] pinkBgra = new byte[10 * 10 * 4];
        for (int i = 0; i < pinkBgra.Length; i += 4)
        {
            pinkBgra[i] = 170;     // B
            pinkBgra[i + 1] = 110; // G
            pinkBgra[i + 2] = 180; // R
            pinkBgra[i + 3] = 255; // A
        }
        ColorCastResult pinkRes = ColorCastAnalyzer.AnalyzeBgraBytes(pinkBgra, 10, 10);
        Require(pinkRes.SuggestedTint < -15, $"Expected negative Tint for pink cast, got {pinkRes.SuggestedTint}");
        string filter = ColorCastAnalyzer.BuildFfmpegFilter(new PictureLook(0, 0, 0, 0, 0, 0, 0, 0, pinkRes.SuggestedTemp, pinkRes.SuggestedTint));
        Require(filter.Contains("colorbalance=", StringComparison.Ordinal), $"Expected colorbalance filter, got {filter}");

        string? untrunc = VideoRepairService.FindUntruncExe();
        Require(!string.IsNullOrEmpty(untrunc) && File.Exists(untrunc), "untrunc.exe not found under LocalAppData");

        string? upscale = EnhanceCopyService.FindUpscaleModel();
        Require(!string.IsNullOrEmpty(upscale) && Path.GetFileName(upscale).Contains("realplksr", StringComparison.OrdinalIgnoreCase),
            $"Expected RealPLKSR preferred upscale model, got {upscale}");

        string? fastdvd = EnhanceCopyService.FindFastDvdNetModel();
        Require(!string.IsNullOrEmpty(fastdvd) && File.Exists(fastdvd), "fastdvdnet.pth not found under LocalAppData");
        Require(File.Exists(LowbeamPaths.FastDvdNetScript), $"Missing {LowbeamPaths.FastDvdNetScript}");

        string enhCs = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "EnhanceCopyService.cs"));
        Require(enhCs.Contains("h264_nvenc", StringComparison.Ordinal), "EnhanceCopyService missing h264_nvenc");
        Require(enhCs.Contains("\"-map\", \"0:v:0?\"", StringComparison.Ordinal), "CreateCleanVoicesAsync missing -map 0:v:0?");

        string xaml = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string name in new[]
        {
            "x:Name=\"PicTemp\"",
            "x:Name=\"PicTint\"",
            "x:Name=\"WatchAutoColorFixBtn\"",
            "x:Name=\"WatchExportColorFixBtn\"",
            "x:Name=\"EnhDenoiseCheck\"",
            "x:Name=\"WatchRepairVideoButton\"",
            "x:Name=\"PictureTintSlider\"",
            "x:Name=\"PictureAutoColorFixBtn\"",
            ">10s preview<"
        })
        {
            Require(xaml.Contains(name, StringComparison.Ordinal), $"MainWindow.xaml missing {name}");
        }
    }

    private static void AuditRuntimeBehaviorChecks()
    {
        // 1. Stem engine normalizer covers all 7 engines cleanly without reverting bandit_v2 / bandit_dnr / bandit_roformer_unison / bs_roformer / mel_band_roformer
        foreach (string eng in new[] { "bandit_v2", "bandit_dnr", "bandit_roformer_unison", "bs_roformer", "mel_band_roformer", "sub_roformer", "sc_former" })
        {
            Require(MainWindow.NormalizeStemEngine(eng) == eng, $"NormalizeStemEngine failed for {eng}");
        }
        Require(MainWindow.NormalizeStemEngine("bogus") == "bandit_v2", "Unknown stem engine must default to bandit_v2");

        // 2. Cache key uniqueness: Qwen3Asr != WhisperCppTurbo, and RemoveMusic separates stem engines
        FileInfo dummyMedia = new(Path.Combine(LowbeamPaths.RepoRoot, "artifacts", "foundation-8s.mp4"));
        LocalTranscriptionService svc = new(
            Path.Combine(Path.GetTempPath(), "lowbeam_cache_test_" + Guid.NewGuid().ToString("N")),
            FfmpegRuntimeValidator.Validate(),
            new LocalTranscriptionWorkerManifest("whispercpp", "1", "", 0, "", "", "ggml-large-v3-turbo", 0, "", []),
            new WhisperCppTranscriptionWorker());
        string kWhisper = svc.CreateCacheKey(dummyMedia, new LocalTranscriptionOptions(Engine: LocalTranscriptionEngine.WhisperCppTurbo));
        string kQwen = svc.CreateCacheKey(dummyMedia, new LocalTranscriptionOptions(Engine: LocalTranscriptionEngine.Qwen3Asr));
        Require(kWhisper != kQwen, "Qwen3Asr cache key must not collide with WhisperCppTurbo");

        string prevStem = EnhanceCopyService.StemEngine;
        try
        {
            EnhanceCopyService.StemEngine = "bs_roformer";
            string kBs = svc.CreateCacheKey(dummyMedia, new LocalTranscriptionOptions(RemoveMusic: true));
            EnhanceCopyService.StemEngine = "bandit_dnr";
            string kDn = svc.CreateCacheKey(dummyMedia, new LocalTranscriptionOptions(RemoveMusic: true));
            Require(kBs != kDn, "RemoveMusic cache key must separate stem engines");
        }
        finally
        {
            EnhanceCopyService.StemEngine = prevStem;
        }

        // 3. untrunc FindRecoveredFile ignores staged input even if filename contains _fixed
        string workDir = Path.Combine(Path.GetTempPath(), "lowbeam_untrunc_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            string staged = Path.Combine(workDir, "clip_fixed.mp4");
            File.WriteAllBytes(staged, new byte[2048]);
            Require(VideoRepairService.FindRecoveredFile(workDir, staged) is null,
                "FindRecoveredFile must never return stagedCorrupt itself");
            string realOut = Path.Combine(workDir, "clip_fixed.mp4_fixed.mp4");
            File.WriteAllBytes(realOut, new byte[2048]);
            Require(string.Equals(VideoRepairService.FindRecoveredFile(workDir, staged), realOut, StringComparison.OrdinalIgnoreCase),
                "FindRecoveredFile must return the actual untrunc output file");
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }

        // 4. ColorCastAnalyzer builds full filter chain (colorbalance + eq + hue + deband + hqdn3d + unsharp)
        string fullVf = ColorCastAnalyzer.BuildFfmpegFilter(new PictureLook(
            Shadows: 20, Brightness: 10, Contrast: 15, Colour: 10, Grain: 30, Sharp: 25, Banding: 40, Clarity: 20, Temp: -15, Tint: -35, Hue: 12));
        foreach (string tok in new[] { "colorbalance=", "eq=", "hue=h=12", "deband=", "hqdn3d=", "unsharp=" })
        {
            Require(fullVf.Contains(tok, StringComparison.Ordinal), $"BuildFfmpegFilter missing {tok}: {fullVf}");
        }

        // 4b. Self-contained restormer.py / ddcolor.py + ProPainter Watch the new copy state
        Require(File.Exists(LowbeamPaths.RestormerScript), $"Missing {LowbeamPaths.RestormerScript}");
        Require(File.Exists(LowbeamPaths.DdColorScript), $"Missing {LowbeamPaths.DdColorScript}");
        string enhUi = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.Enhance.cs"));
        Require(enhUi.Contains("_propainterResult", StringComparison.Ordinal), "MainWindow.Enhance.cs missing _propainterResult");

        // 5. Real libmpv-2.dll load test of Shaders/lb_whitebalance.glsl (catches RPN stack underflow)
        if (File.Exists(LowbeamPaths.VisionPython))
        {
            string shaderPath = Path.Combine(AppContext.BaseDirectory, "Shaders", "lb_whitebalance.glsl").Replace('\\', '/');
            string mpvDll = Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll").Replace('\\', '/');
            string pyScript = $@"
import ctypes, time
mpv = ctypes.CDLL(r'{mpvDll}')
mpv.mpv_create.restype = ctypes.c_void_p
mpv.mpv_initialize.argtypes = [ctypes.c_void_p]
mpv.mpv_terminate_destroy.argtypes = [ctypes.c_void_p]
mpv.mpv_set_option_string.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_char_p]
mpv.mpv_request_log_messages.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
mpv.mpv_command_string.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
mpv.mpv_wait_event.argtypes = [ctypes.c_void_p, ctypes.c_double]
class MpvEvent(ctypes.Structure):
    _fields_ = [('event_id', ctypes.c_int), ('error', ctypes.c_int), ('reply_userdata', ctypes.c_uint64), ('data', ctypes.c_void_p)]
class LogMsg(ctypes.Structure):
    _fields_ = [('prefix', ctypes.c_char_p), ('level', ctypes.c_char_p), ('text', ctypes.c_char_p), ('log_level', ctypes.c_int)]
mpv.mpv_wait_event.restype = ctypes.POINTER(MpvEvent)
h = mpv.mpv_create()
mpv.mpv_request_log_messages(h, b'warn')
mpv.mpv_set_option_string(h, b'vo', b'gpu-next')
mpv.mpv_set_option_string(h, b'ao', b'null')
mpv.mpv_set_option_string(h, b'glsl-shaders', rb'{shaderPath}')
mpv.mpv_set_option_string(h, b'glsl-shader-opts', b'WB_TEMP=0.25,WB_TINT=-0.35')
mpv.mpv_initialize(h)
mpv.mpv_command_string(h, b'loadfile ""{dummyMedia.FullName.Replace("\\", "/")}""')
t0 = time.time()
errs = []
while time.time() - t0 < 2.0:
    ev = mpv.mpv_wait_event(h, 0.1).contents
    if ev.event_id == 2 and ev.data:
        lm = ctypes.cast(ev.data, ctypes.POINTER(LogMsg)).contents
        txt = lm.text.decode('utf-8', 'replace').strip()
        if any(w in txt.lower() for w in ('underflow', 'failed executing hook')):
            errs.append(txt)
mpv.mpv_terminate_destroy(h)
assert not errs, f'Shader errors: {{errs}}'
";
            ProcessStartInfo psi = new()
            {
                FileName = LowbeamPaths.VisionPython,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(pyScript);
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start python for mpv shader check.");
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit(15_000);
            Require(p.ExitCode == 0, $"lb_whitebalance.glsl failed in libmpv: {err}");
        }
    }

    private static void SubtitleQuietAndFastSpeechRegressionChecks()
    {
        // 1. SubtitleCleaner preserves 3x natural emphasis ("Sí, sí, sí." / "No, no, no!") and drops 5x loops
        string naturalSrt = """
            1
            00:00:01,000 --> 00:00:02,200
            Sí, sí, sí.

            2
            00:00:02,500 --> 00:00:03,700
            No, no, no!

            3
            00:00:04,000 --> 00:00:05,500
            no no no no no
            """;
        string cleaned = SubtitleCleaner.Clean(naturalSrt);
        Require(cleaned.Contains("Sí, sí, sí.", StringComparison.Ordinal), "SubtitleCleaner dropped natural 3x Spanish emphasis");
        Require(cleaned.Contains("No, no, no!", StringComparison.Ordinal), "SubtitleCleaner dropped natural 3x emphasis");
        Require(!cleaned.Contains("no no no no no", StringComparison.Ordinal), "SubtitleCleaner failed to drop 5x repetition loop");

        // Short rapid turns (< 0.45s avg) must not be merged by RegroupWords
        StringBuilder phraseSrt = new();
        for (int i = 0; i < 9; i++)
        {
            double s = i * 0.6;
            phraseSrt.AppendLine((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            phraseSrt.AppendLine($"00:00:{(int)s:00},{(int)((s % 1) * 1000):000} --> 00:00:{(int)(s + 0.35):00},{(int)(((s + 0.35) % 1) * 1000):000}");
            phraseSrt.AppendLine($"Turn{i} ok");
            phraseSrt.AppendLine();
        }
        string phraseCleaned = SubtitleCleaner.Clean(phraseSrt.ToString());
        int phraseCues = phraseCleaned.Split("-->", StringSplitOptions.None).Length - 1;
        Require(phraseCues == 9, $"Expected 9 unmerged rapid turns, got {phraseCues}");

        // 1b. MusicOffCachedAsrVoice must never fall back to legacy crushed speech_effects.wav
        WithTestRoot(root =>
        {
            string fakeMedia = CreateMedia(root, "clip.mp4", [1, 2, 3, 4]);
            string voicesDir = Path.Combine(EnhanceCopyService.MusicOffCacheFolder(fakeMedia), "voices");
            Directory.CreateDirectory(voicesDir);
            File.WriteAllBytes(Path.Combine(voicesDir, "speech_effects.wav"), new byte[8192]);
            File.WriteAllBytes(Path.Combine(voicesDir, "music.wav"), new byte[8192]);
            Require(EnhanceCopyService.MusicOffCachedAsrVoice(fakeMedia) is null,
                "MusicOffCachedAsrVoice must return null when asr_voice.wav is absent");

            // 1c. useCache: false never writes to Cache\ and never reuses unapproved runs
            string txRoot = Path.Combine(root, "tx");
            string rtRoot = Path.Combine(root, "rt");
            Directory.CreateDirectory(rtRoot);
            LocalTranscriptionWorkerManifest manifest = CreateTranscriptionManifest(rtRoot);
            DeterministicTranscriptionWorker worker = new();
            LocalTranscriptionService svc = new(txRoot, FfmpegRuntimeValidator.Validate(), manifest, worker);
            string media = FindRepositoryFile(Path.Combine("artifacts", "foundation-8s.mp4"));
            var r1 = svc.GenerateAsync(media, new LocalTranscriptionOptions(), useCache: false).GetAwaiter().GetResult();
            var r2 = svc.GenerateAsync(media, new LocalTranscriptionOptions(), useCache: false).GetAwaiter().GetResult();
            Require(!r1.FromCache && !r2.FromCache && worker.RunCount == 2, "useCache: false must never reuse cached runs");
            Require(!Directory.Exists(Path.Combine(txRoot, "Cache")), "useCache: false must not create Cache directory");
        });

        // 1d. SoundEventTagger excludes sneeze/snort/burp and supports [Slapping] + [Thumping]
        string taggerCs = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "SoundEventTagger.cs"));
        Require(!taggerCs.Contains("[Sneezing]", StringComparison.Ordinal) &&
                !taggerCs.Contains("[Snorting]", StringComparison.Ordinal) &&
                !taggerCs.Contains("[Burping]", StringComparison.Ordinal),
            "SoundEventTagger must not emit [Sneezing], [Snorting], or [Burping]");
        Require(taggerCs.Contains("\"[Slapping]\"", StringComparison.Ordinal) &&
                taggerCs.Contains("\"[Thumping]\"", StringComparison.Ordinal),
            "SoundEventTagger must include [Slapping] and [Thumping]");

        // 2. Python unit checks in .venv-audio & .venv-qwen (no live API calls)
        string pyDir = Path.Combine(LowbeamPaths.RepoRoot, "python").Replace('\\', '/');
        string audioTest = $@"
import os, sys, tempfile, numpy as np, soundfile as sf
sys.path.insert(0, r'{pyDir}')
import _speech_prep, audio_separate, gemini_transcribe, ced_tagger

sr = 16000
rng = np.random.default_rng(42)
# 2s room noise floor (-54 dB) followed by 2s quiet speech (-35 dB) + 5ms spike
noise = rng.normal(0, 0.002, 2 * sr).astype(np.float32)
t2 = np.linspace(0, 2.0, 2 * sr, endpoint=False, dtype=np.float32)
quiet_speech = 0.018 * np.sin(2 * np.pi * 220.0 * t2) + rng.normal(0, 0.002, 2 * sr).astype(np.float32)
quiet_speech[100:180] = 0.95
sig = np.concatenate([noise, quiet_speech])
leveled = _speech_prep.prepare_speech_audio(sig, quiet=True, sr=sr)
assert float(np.max(np.abs(leveled))) <= 0.95, 'leveled peak exceeded 0.95'
noise_ratio = float(np.sqrt(np.mean(leveled[:sr]**2))) / float(np.sqrt(np.mean(noise[:sr]**2)))
assert noise_ratio < 1.35, f'noise floor pumped: ratio={{noise_ratio:.2f}}'
speech_in = float(np.sqrt(np.mean(sig[2*sr+4000:]**2)))
speech_out = float(np.sqrt(np.mean(leveled[2*sr+4000:]**2)))
assert speech_out > speech_in * 2.5, f'quiet speech not lifted: in={{speech_in:.4f}} out={{speech_out:.4f}}'

with tempfile.TemporaryDirectory() as tmp:
    in_wav = os.path.join(tmp, 'in.wav')
    sf.write(in_wav, sig, sr, subtype='FLOAT')
    mp3 = os.path.join(tmp, 'out.mp3')
    dur = gemini_transcribe._compress_to_mp3(in_wav, mp3, quiet=True)
    assert os.path.exists(mp3) and os.path.getsize(mp3) > 1000 and dur > 3.5, f'bad mp3 dur={{dur}}'

# 0-indexed speaker diarization preserved
words, _ = gemini_transcribe.extract_words_from_response({{'words': [
    {{'word': 'Hola', 'start_time': 0.0, 'end_time': 0.3, 'speaker_tag': 0}},
    {{'word': 'Hey', 'start_time': 1.0, 'end_time': 1.3, 'speaker_tag': 1}},
]}})
assert len(words) == 2 and words[0]['start'] == 0.0 and words[0]['speaker'] == '0', f'bad words: {{words}}'
srt_2spk = gemini_transcribe.build_srt_from_words(words)
assert 'Speaker 1: Hola' in srt_2spk and 'Speaker 2: Hey' in srt_2spk, f'missing speaker labels: {{srt_2spk}}'

# Rhythmic slapping detector fires on synthetic rhythmic impacts and ignores steady sine
imp = np.zeros(4 * sr, dtype=np.float32)
for k in range(10):
    p = int((0.3 + k * 0.32) * sr)
    imp[p:p+400] = 0.6 * np.hanning(400) * rng.normal(0, 1, 400)
hits = ced_tagger.detect_rhythmic_impacts(imp, sr=sr)
assert any(h['label'] == '[Slapping]' for h in hits), f'missed synthetic slapping: {{hits}}'
steady = 0.2 * np.sin(2 * np.pi * 440.0 * np.linspace(0, 4.0, 4 * sr, dtype=np.float32))
assert len(ced_tagger.detect_rhythmic_impacts(steady, sr=sr)) == 0, 'false positive on steady tone'
";
        string qwenTest = $@"
import sys
sys.path.insert(0, r'{pyDir}')
import _speech_prep, qwen3_asr
class Tok:
    def __init__(self, text, start_time, end_time):
        self.text, self.start_time, self.end_time = text, start_time, end_time
cues = qwen3_asr._cues_from_timestamps('Overlap leak', [Tok('Overlap', 0.1, 0.3), Tok('leak', 0.3, 0.5)], 10.0, 20.0, keep_start_s=10.75, keep_end_s=20.0)
assert cues == [], f'Qwen overlap leaked into full-window cue: {{cues}}'
";
        foreach (string pyExe in new[] { LowbeamPaths.AudioPython, LowbeamPaths.QwenPython })
        {
            if (!File.Exists(pyExe)) continue;
            string scriptToRun = pyExe == LowbeamPaths.QwenPython ? qwenTest : audioTest;
            ProcessStartInfo psi = new()
            {
                FileName = pyExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(scriptToRun);
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {pyExe}");
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit(30_000);
            Require(p.ExitCode == 0, $"Python speech prep check failed in {pyExe}: {err}");
        }
    }

    private static void OptionBVidRepairMarkersAndSeedVr2Checks()
    {
        // 1. VideoRepairService BuildAtempoChain & DiagnoseAsync
        Require(VideoRepairService.BuildAtempoChain(0.25) == "atempo=0.5,atempo=0.5", "0.25x atempo chain mismatch");
        Require(VideoRepairService.BuildAtempoChain(0.5) == "atempo=0.5", "0.5x atempo chain mismatch");
        Require(VideoRepairService.BuildAtempoChain(4.0) == "atempo=2.0,atempo=2.0", "4.0x atempo chain mismatch");

        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        Require(ff.Ready, "FFmpeg must be ready for VideoRepairService.DiagnoseAsync");
        string sample = FindRepositoryFile(Path.Combine("artifacts", "foundation-8s.mp4"));
        VideoDiagnosis diag = VideoRepairService.DiagnoseAsync(ff.FfmpegPath, sample, CancellationToken.None).GetAwaiter().GetResult();
        Require(diag.CanOpen && diag.VideoDurationSec > 5.0, $"DiagnoseAsync failed on foundation-8s.mp4: {diag.Summary}");

        // Verify VideoRepairWindow.xaml.cs reads radio buttons on UI thread before Task.Run
        string repairCs = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "VideoRepairWindow.xaml.cs"));
        Require(!repairCs.Contains("fixSpeedAndAudio: ModeRepaceRadio.IsChecked", StringComparison.Ordinal),
            "VideoRepairWindow.xaml.cs still accesses ModeRepaceRadio inside Task.Run!");

        // 2. Unified ComputeEnhanceRange (Preview10s, Marked 2 markers, Marked 1 marker, WholeVideo)
        var (s1, d1) = MainWindow.ComputeEnhanceRange(EnhanceScopeMode.Preview10s, null, null, 25.0, 100.0, 10.0);
        Require(Math.Abs(s1 - 25.0) < 0.01 && Math.Abs(d1 - 10.0) < 0.01, $"Preview10s mismatch: {s1}, {d1}");

        var (s2, d2) = MainWindow.ComputeEnhanceRange(EnhanceScopeMode.MarkedRange, 14_000, 42_000, 5.0, 100.0, 10.0);
        Require(Math.Abs(s2 - 14.0) < 0.01 && Math.Abs(d2 - 28.0) < 0.01, $"Marked 2-marker mismatch: {s2}, {d2}");

        var (s3, d3) = MainWindow.ComputeEnhanceRange(EnhanceScopeMode.MarkedRange, 30_000, null, 5.0, 100.0, 10.0);
        Require(Math.Abs(s3 - 30.0) < 0.01 && Math.Abs(d3 - 70.0) < 0.01, $"Marked 1-marker mismatch: {s3}, {d3}");

        var (s4, d4) = MainWindow.ComputeEnhanceRange(EnhanceScopeMode.WholeVideo, 14_000, 42_000, 25.0, 105.8, 10.0);
        Require(Math.Abs(s4) < 0.01 && Math.Abs(d4 - 105.8) < 0.01, $"WholeVideo mismatch: {s4}, {d4}");

        // 3. SeedVR2 3B & Resemble default mix wiring
        Require(Math.Abs(EnhanceCopyService.ResembleMix - 0.45) < 0.01, $"Expected ResembleMix default 0.45, got {EnhanceCopyService.ResembleMix}");
        Require(File.Exists(LowbeamPaths.SeedVr2Script), $"Missing {LowbeamPaths.SeedVr2Script}");
        EnhanceTool? seedTool = EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == "seedvr2");
        Require(seedTool is not null && EnhanceCopyService.WhyNot(seedTool) is null,
            $"SeedVR2 3B tool not ready: {(seedTool is null ? "missing tool" : EnhanceCopyService.WhyNot(seedTool))}");

        // 4. XAML UI split + Tandem Stack contracts
        string xaml = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string id in new[] { "AudioScopeWholeBtn", "VideoScopeWholeBtn", "EnhSeedVr2Check", "EnhRunStackButton", "CutRtxQuickBtn", "AudioRangeSummaryText", "VideoRangeSummaryText" })
        {
            Require(xaml.Contains($"x:Name=\"{id}\"", StringComparison.Ordinal), $"MainWindow.xaml missing {id}");
        }

        // 5. STA VideoRepairWindow XAML instantiation (proves SoftButton/PrimaryButton resolve with 0 XamlParseException)
        Exception? staEx = null;
        Thread sta = new(() =>
        {
            try
            {
                VideoRepairWindow w = new(null);
                w.Close();
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        Require(staEx is null, $"VideoRepairWindow XAML failed to load: {staEx}");

        // 6. DarkIR MaxSeconds == 600 + Auto-speed repair (video stretches, audio stays)
        Require(Math.Abs(DarkIrCopyService.MaxSeconds - 600) < 0.01, $"Expected DarkIrCopyService.MaxSeconds == 600, got {DarkIrCopyService.MaxSeconds}");
        string autoSpeedTmp = Path.Combine(Path.GetTempPath(), $"lowbeam_autospeed_{Guid.NewGuid():N}.mp4");
        File.Copy(sample, autoSpeedTmp, overwrite: true);
        string? autoSpeedOut = null;
        try
        {
            autoSpeedOut = VideoRepairService.RepairTimestampsAndSyncAsync(
                ff.FfmpegPath, autoSpeedTmp, true, null, CancellationToken.None,
                speedFactor: 0.5, boostQuietAudio: false, adjustAudioSpeed: false).GetAwaiter().GetResult();
            VideoDiagnosis autoDiag = VideoRepairService.DiagnoseAsync(ff.FfmpegPath, autoSpeedOut, CancellationToken.None).GetAwaiter().GetResult();
            Require(autoDiag.VideoDurationSec > 13.0 && autoDiag.AudioDurationSec < 11.0,
                $"Auto-speed mismatch: video={autoDiag.VideoDurationSec:F2}s, audio={autoDiag.AudioDurationSec:F2}s");
        }
        finally
        {
            try { if (File.Exists(autoSpeedTmp)) File.Delete(autoSpeedTmp); } catch { }
            try { if (autoSpeedOut is not null && File.Exists(autoSpeedOut)) File.Delete(autoSpeedOut); } catch { }
        }

        // 7. Tandem pipeline ordering & mutual exclusion + live 2-tool CreatePipelineAsync
        List<string> ordered = EnhanceCopyService.OrderPipelineTools(["smoother", "voices", "sharper", "denoise", "darkir"]);
        Require(string.Join(",", ordered) == "denoise,darkir,sharper,smoother,voices",
            $"Unexpected pipeline order: {string.Join(",", ordered)}");
        List<string> dedupUpscalers = EnhanceCopyService.OrderPipelineTools(["sharper", "seedvr2"]);
        Require(string.Join(",", dedupUpscalers) == "seedvr2",
            $"Expected SeedVR2 to exclude RealPLKSR: {string.Join(",", dedupUpscalers)}");

        string pipeDir = Path.Combine(Path.GetTempPath(), $"lowbeam_pipe_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(pipeDir);
        string pipeSrc = Path.Combine(pipeDir, "sample.mp4");
        File.Copy(sample, pipeSrc, overwrite: true);
        try
        {
            string pipeOut = EnhanceCopyService.CreatePipelineAsync(
                ["voices", "sharper"], pipeSrc, 0, 2.0, false, ff, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
            Require(File.Exists(pipeOut) && new FileInfo(pipeOut).Length > 10_000, $"Tandem pipeline output missing or empty: {pipeOut}");
            string[] filesInDir = Directory.GetFiles(pipeDir);
            Require(filesInDir.Length == 2, $"Expected only original + 1 tandem copy, found {filesInDir.Length}");
        }
        finally
        {
            try { if (Directory.Exists(pipeDir)) Directory.Delete(pipeDir, true); } catch { }
        }

        // 8. Adversarial-review fixes: silent video, odd size, temp-folder prefix, caps, UI contracts
        string silentDir = Path.Combine(Path.GetTempPath(), $"lowbeam_silent_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(silentDir);
        try
        {
            string silent = Path.Combine(silentDir, "silent.mp4");
            RunFfmpegForTest(ff.FfmpegPath, "-hide_banner", "-loglevel", "error", "-y", "-i", sample, "-t", "2", "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", silent);
            Require(File.Exists(silent), "Could not build the silent test clip");
            string silentOut = EnhanceCopyService.CreatePipelineAsync(
                ["voices", "sharper"], silent, 0, 2.0, false, ff, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
            Require(File.Exists(silentOut) && new FileInfo(silentOut).Length > 10_000,
                "Silent video with voice cleanup should skip the voice step and still finish");

            string odd = Path.Combine(silentDir, "odd.mp4");
            RunFfmpegForTest(ff.FfmpegPath, "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=161x120:rate=25:duration=1",
                "-pix_fmt", "yuv444p", "-c:v", "libx264", odd);
            Require(File.Exists(odd) && new FileInfo(odd).Length > 1024, "Could not build the odd-size test clip");
            {
                string oddOut = VideoRepairService.RepairTimestampsAndSyncAsync(
                    ff.FfmpegPath, odd, true, null, CancellationToken.None, boostQuietAudio: true).GetAwaiter().GetResult();
                Require(File.Exists(oddOut) && new FileInfo(oddOut).Length > 1024, "Odd-size video repair failed");
            }
        }
        finally
        {
            try { if (Directory.Exists(silentDir)) Directory.Delete(silentDir, true); } catch { }
        }

        string enhSrc = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "EnhanceCopyService.cs"));
        Require(enhSrc.Contains("\"lowbeam_pipe_\"", StringComparison.Ordinal) && !enhSrc.Contains("lowbeam_enh_pipe_", StringComparison.Ordinal),
            "Tandem work folder must not use the 30-minute swept prefix");
        Require(Math.Abs(EnhanceCopyService.MaxSeedVr2Seconds - 120) < 0.01, "SeedVR2 must be capped at 2 minutes");
        string xamlNow = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string needle in new[] { "GoldCtaButton", "LIVE WHILE PLAYING", "SAVES A NEW COPY" })
        {
            Require(xamlNow.Contains(needle, StringComparison.Ordinal), $"MainWindow.xaml missing {needle}");
        }

        // Run.Text bindings are TwoWay by default and crash on read-only properties (the transcript crash).
        foreach (string xamlFile in Directory.GetFiles(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App"), "*.xaml"))
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                File.ReadAllText(xamlFile), "<Run\\s+Text=\"\\{Binding[^}]*\\}\""))
            {
                Require(m.Value.Contains("Mode=OneWay", StringComparison.Ordinal),
                    $"{Path.GetFileName(xamlFile)}: Run Text binding must be OneWay: {m.Value}");
            }
        }
    }

    private static void MasterPlanRun1Phases0To2Checks()
    {
        // 1. Win32 Job Object terminates assigned child process atomically
        using (Win32JobObject job = new())
        {
            System.Diagnostics.ProcessStartInfo childPsi = new()
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 20 127.0.0.1 >nul",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using System.Diagnostics.Process child = System.Diagnostics.Process.Start(childPsi)!;
            job.Assign(child);
            job.TerminateAll();
            Require(child.WaitForExit(3000) && child.HasExited, "Win32JobObject failed to terminate assigned child process");
        }

        // 2. Cloud GPU safety gate: never ready without rclone + notebook URL
        Require(!CloudGpuService.IsCloudEnabledAndReady(new CloudGpuSettings(Enabled: true, NotebookUrl: "")),
            "CloudGpuService must refuse when NotebookUrl is blank");
        if (CloudGpuService.FindRcloneExe() is null)
        {
            Require(!CloudGpuService.IsCloudEnabledAndReady(new CloudGpuSettings(Enabled: true, NotebookUrl: "https://colab.research.google.com/drive/test")),
                "CloudGpuService must refuse when rclone.exe is missing");
        }

        // 3. MpvEngine unified BuildAfString (NightMode + Voice + Noise + auto-pitch) & Split Wipe GLSL
        string af15 = MpvEngine.BuildAfString(
            playbackRate: 1.5, rubberbandSupported: false, voiceBoost: true, voiceAmount: 60,
            voiceSurround: false, nightMode: true, noiseReduction: true, autoLevelVolume: false);
        Require(af15.Contains("speechnorm", StringComparison.Ordinal), $"NightMode missing speechnorm: {af15}");
        Require(af15.Contains("highpass", StringComparison.Ordinal), $"VoiceBoost missing highpass: {af15}");
        Require(af15.Contains("afftdn", StringComparison.Ordinal), $"NoiseReduction missing afftdn: {af15}");
        Require(af15.Contains("scaletempo2", StringComparison.Ordinal), $"1.5x rate missing scaletempo2: {af15}");

        string af25Rb = MpvEngine.BuildAfString(
            playbackRate: 2.5, rubberbandSupported: true, voiceBoost: false, voiceAmount: 0,
            voiceSurround: false, nightMode: false, noiseReduction: false, autoLevelVolume: false);
        Require(af25Rb.Contains("rubberband", StringComparison.Ordinal), $"2.5x with rubberband missing filter: {af25Rb}");

        string wipeGlsl = MpvEngine.BuildSplitWipeGlsl(0.5);
        Require(wipeGlsl.Contains("//!WIDTH HOOKED.w 2 /", StringComparison.Ordinal), "Split wipe GLSL must declare half-width output");
        Require(wipeGlsl.Contains("//!HEIGHT HOOKED.h", StringComparison.Ordinal), "Split wipe GLSL must declare HOOKED.h output");

        // 4. Model discovery & pipeline order
        string? fastModel = EnhanceCopyService.FindFastUpscaleModel();
        string? qualModel = EnhanceCopyService.FindUpscaleModel();
        Require(fastModel is not null && Path.GetFileName(fastModel).Contains("span_multijpg_ldl", StringComparison.OrdinalIgnoreCase),
            $"Expected SPAN-ldl fast upscale model, got: {fastModel}");
        Require(qualModel is not null && Path.GetFileName(qualModel).Contains("realplksr", StringComparison.OrdinalIgnoreCase),
            $"Expected RealPLKSR quality upscale model, got: {qualModel}");

        Require(string.Join(",", EnhanceCopyService.OrderPipelineTools(["fast_sharper", "sharper"])) == "sharper",
            "RealPLKSR should supersede SPAN-ldl when both checked");
        Require(string.Join(",", EnhanceCopyService.OrderPipelineTools(["fast_sharper", "seedvr2"])) == "seedvr2",
            "SeedVR2 should supersede SPAN-ldl when both checked");
        Require(string.Join(",", EnhanceCopyService.OrderPipelineTools(["lavasr", "denoise", "fast_sharper"])) == "denoise,fast_sharper,lavasr",
            "Unexpected order for denoise + fast_sharper + lavasr");

        // 5. Real-media benchmarks: Zero-PNG piped SPAN-ldl on 10s Lj2.mp4 (<15s), LavaSR 48kHz, DarkIR --image
        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        Require(ff.Ready, "FFmpeg runtime must be ready");

        string sample = Path.Combine(LowbeamPaths.RepoRoot, "tests", "Lowbeam.AcceptanceTests", "Fixtures", "foundation-8s.mp4");
        string lj2 = @"C:\Users\ianrl\Downloads\cdrivers\Lj2.mp4";
        string benchClip = File.Exists(lj2) ? lj2 : sample;
        string tmpDir = Path.Combine(Path.GetTempPath(), $"lowbeam_run1_bench_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 5a. Piped SPAN-ldl (0 temp PNGs)
            string[] enhBefore = Directory.GetDirectories(Path.GetTempPath(), "lowbeam_enh_*");
            string spanOut = Path.Combine(tmpDir, "span_10s.mp4");
            System.Diagnostics.Stopwatch swSpan = System.Diagnostics.Stopwatch.StartNew();
            RunProcessChecked(LowbeamPaths.VisionPython, LowbeamPaths.PythonScriptsDir,
                LowbeamPaths.SpandrelUpscaleScript,
                "--video-in", benchClip, "--video-out", spanOut,
                "--start", "0", "--seconds", "10",
                "--prepass", "atadenoise",
                "--ffmpeg", ff.FfmpegPath, "--ffprobe", ff.FfprobePath,
                "--model", fastModel!);
            swSpan.Stop();
            string[] enhAfter = Directory.GetDirectories(Path.GetTempPath(), "lowbeam_enh_*");
            Require(File.Exists(spanOut) && new FileInfo(spanOut).Length > 20_000, "SPAN-ldl piped output missing or empty");
            Require(enhAfter.Length <= enhBefore.Length, "Piped SPAN-ldl must create zero lowbeam_enh_* temp PNG directories");
            Console.WriteLine($"  [BENCH] Piped SPAN-ldl 10s ({Path.GetFileName(benchClip)}): {swSpan.Elapsed.TotalSeconds:F2}s");
            Require(swSpan.Elapsed.TotalSeconds < 20.0, $"Piped SPAN-ldl 10s took too long: {swSpan.Elapsed.TotalSeconds:F2}s");

            // 5b. LavaSR v2 48 kHz muffled speech rescue
            string lavaOut = Path.Combine(tmpDir, "lavasr_2s.mp4");
            System.Diagnostics.Stopwatch swLava = System.Diagnostics.Stopwatch.StartNew();
            RunProcessChecked(LowbeamPaths.AudioPython, LowbeamPaths.PythonScriptsDir,
                LowbeamPaths.LavaSrScript,
                "--input", benchClip, "--output", lavaOut,
                "--start", "0", "--duration", "2",
                "--ffmpeg", ff.FfmpegPath);
            swLava.Stop();
            Require(File.Exists(lavaOut) && new FileInfo(lavaOut).Length > 10_000, "LavaSR output missing or empty");
            string srProbe = RunProcessChecked(ff.FfprobePath, null,
                "-v", "error", "-select_streams", "a:0", "-show_entries", "stream=sample_rate", "-of", "csv=p=0", lavaOut).Trim();
            Require(srProbe == "48000", $"Expected 48000 Hz output from LavaSR, got: {srProbe}");
            Console.WriteLine($"  [BENCH] LavaSR v2 2s ({Path.GetFileName(benchClip)}): {swLava.Elapsed.TotalSeconds:F2}s -> {srProbe} Hz");

            // 5c. DarkIR --image 1-frame preview
            string frameIn = Path.Combine(tmpDir, "frame_in.png");
            string frameOut = Path.Combine(tmpDir, "frame_darkir.png");
            RunFfmpegForTest(ff.FfmpegPath, "-hide_banner", "-loglevel", "error", "-y", "-ss", "0.5", "-i", benchClip, "-frames:v", "1", frameIn);
            Require(File.Exists(frameIn), "Could not extract 1 frame for DarkIR preview test");
            RunProcessChecked(LowbeamPaths.VisionPython, LowbeamPaths.PythonScriptsDir,
                LowbeamPaths.DarkIrFastScript, "--image", frameIn, frameOut);
            Require(File.Exists(frameOut) && new FileInfo(frameOut).Length > 1024, "DarkIR --image output missing or empty");

            // 5d. FastDVDnet piped --video-in (regression test for P0 Tensor boolean bug)
            string? dvdModel = EnhanceCopyService.FindFastDvdNetModel();
            Require(dvdModel is not null, "FastDVDnet model missing");
            string dvdOut = Path.Combine(tmpDir, "dvd_2s.mp4");
            RunProcessChecked(LowbeamPaths.VisionPython, LowbeamPaths.PythonScriptsDir,
                LowbeamPaths.FastDvdNetScript,
                "--video-in", benchClip, "--video-out", dvdOut,
                "--start", "0", "--seconds", "2",
                "--ffmpeg", ff.FfmpegPath, "--ffprobe", ff.FfprobePath,
                "--model", dvdModel!, "--sigma", "22");
            Require(File.Exists(dvdOut) && new FileInfo(dvdOut).Length > 10_000, "FastDVDnet piped output missing or empty");
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
        }

        // 6. UI contract check for Run 1 controls
        string xaml = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string ctrl in new[]
        {
            "WatchNightModeToggle", "TimelineHoverPopup", "SoundTranscribeProgressFill",
            "PictureAiProgressBar", "SoundEnhanceProgressBar", "EnhFastSharperCheck",
            "EnhPreviewFrameBtn", "SoundLavaSrBtn", "EnhLavaSrButton", "WatchCompareBar"
        })
        {
            Require(xaml.Contains($"x:Name=\"{ctrl}\"", StringComparison.Ordinal), $"MainWindow.xaml missing x:Name=\"{ctrl}\"");
        }
    }

    private static void MasterPlanRun2Phases3To5Checks()
    {
        // 1. SeedVR2 768/128 encode+decode tile tuning & VRAM ceiling flags
        string seedSrc = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "python", "seedvr2_rescue.py"));
        foreach (string flag in new[]
        {
            "--vae_encode_tile_size", "--vae_decode_tile_size", "768",
            "--vae_encode_tile_overlap", "--vae_decode_tile_overlap", "128",
            "--blocks_to_swap", "20", "--swap_io_components", "PREFLIGHT_VRAM_FREE_MB"
        })
        {
            Require(seedSrc.Contains(flag, StringComparison.Ordinal), $"seedvr2_rescue.py missing {flag}");
        }

        // 2. Packet keyframe parser, prior-keyframe snapping, and live ffprobe packet scan
        long[] parsedKf = MainWindow.ParsePacketKeyframesMs("0.000000,K__\n0.040000,___\n2.500000,K_D\n5.000000,K__\n");
        Require(parsedKf.Length == 3 && parsedKf[0] == 0 && parsedKf[1] == 2500 && parsedKf[2] == 5000,
            $"Unexpected parsed keyframes: {string.Join(",", parsedKf)}");
        Require(MainWindow.FindNearestPriorKeyframeMs(parsedKf, 3100) == 2500, "Expected prior keyframe snap 3100 -> 2500");
        Require(MainWindow.FindNearestPriorKeyframeMs(parsedKf, 5000) == 5000, "Expected exact keyframe snap 5000 -> 5000");

        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        Require(ff.Ready, "FFmpeg runtime must be ready");
        string sample = FindRepositoryFile(Path.Combine("artifacts", "foundation-8s.mp4"));
        long[] liveKf = MainWindow.ProbeKeyframesAsync(ff.FfprobePath, sample, CancellationToken.None).GetAwaiter().GetResult();
        Require(liveKf.Length >= 1, $"Expected >=1 keyframe from live packet probe on {sample}");

        // 3. Fused Silero VAD + -45 dB RMS dead-air detection (preserves pure tones AND detects true dead air)
        string vadDir = Path.Combine(Path.GetTempPath(), $"lowbeam_vad_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(vadDir);
        try
        {
            string toneWithGap = Path.Combine(vadDir, "tone_gap.wav");
            RunFfmpegForTest(ff.FfmpegPath, "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=1.0",
                "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono:d=1.2",
                "-f", "lavfi", "-i", "sine=frequency=660:duration=1.0",
                "-filter_complex", "[0:a][1:a][2:a]concat=n=3:v=0:a=1[a]", "-map", "[a]", toneWithGap);
            (IReadOnlyList<SilenceSpan> spans, long durMs) =
                SilenceDetectionService.DetectSilencesAsync(toneWithGap, ff.FfmpegPath).GetAwaiter().GetResult();
            Require(durMs >= 3000, $"Expected >=3000ms duration, got {durMs}");
            Require(spans.Count == 1 && spans[0].StartMs >= 850 && spans[0].EndMs <= 2350,
                $"Fused Silero VAD + RMS must detect only the middle silent gap (got {spans.Count} spans)");
        }
        finally
        {
            try { if (Directory.Exists(vadDir)) Directory.Delete(vadDir, true); } catch { }
        }

        // 4. Color-coded audio waveform data (Speech / Music / Silence)
        WaveformData wave = WaveformService.ExtractWaveformDataAsync(sample, 120).GetAwaiter().GetResult();
        Require(wave.Peaks.Length == 120 && wave.Kinds.Length == 120,
            $"Expected 120 waveform peaks+kinds, got {wave.Peaks.Length}/{wave.Kinds.Length}");

        // 5. 6+2 sliding translation context & chunked full-length summary
        List<TimedTextCue> dummyCues = Enumerable.Range(0, 20)
            .Select(i => new TimedTextCue(i + 1, i * 1000L, (i + 1) * 1000L, $"Line {i + 1}"))
            .ToList();
        (IReadOnlyList<string> prior, IReadOnlyList<string> trail) = LocalLlmTranslationService.SliceSlidingContext(dummyCues, offset: 8, count: 5);
        Require(prior.Count == 6 && prior[0] == "Line 3" && prior[^1] == "Line 8",
            $"Expected 6 prior lines (Line 3..Line 8), got {prior.Count}");
        Require(trail.Count == 2 && trail[0] == "Line 14" && trail[1] == "Line 15",
            $"Expected 2 trailing lines (Line 14..Line 15), got {trail.Count}");

        string longTranscript = string.Join("\n", Enumerable.Range(0, 600).Select(i => $"[{i / 60:00}:{i % 60:00}] Spoken sentence number {i} covering topic details."));
        IReadOnlyList<string> chunks = LocalLlmTranslationService.ChunkTranscriptForSummary(longTranscript);
        Require(chunks.Count >= 3, $"Expected >=3 chunks for long transcript ({longTranscript.Length} chars), got {chunks.Count}");

        // 6. Gemini cost guard, Auto-Recommend pill, Live Voice Rescue cache separation & Tool Harmony
        string est = MainWindow.FormatGeminiEstimatedCost(120);
        Require(est.Contains("$0.01", StringComparison.Ordinal) && est.Contains("2 min", StringComparison.Ordinal),
            $"Unexpected Gemini cost estimate: {est}");
        Require(MainWindow.BuildAutoRecommendMessage(360)?.Contains("360p", StringComparison.Ordinal) == true,
            "Auto-recommend pill missing 360p guidance");
        string rawCache = EnhanceCopyService.VoiceRescueCachePath(sample, fromVocalStem: false);
        string stemCache = EnhanceCopyService.VoiceRescueCachePath(sample, fromVocalStem: true);
        Require(!string.Equals(rawCache, stemCache, StringComparison.OrdinalIgnoreCase),
            "Live Voice Rescue cache must separate raw audio vs Music-Off vocal stem");

        string mpvSrc = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MpvEngine.cs"));
        int stemMixIdx = mpvSrc.IndexOf("public void SetStemMix(", StringComparison.Ordinal);
        string stemMixBody = mpvSrc.Substring(stemMixIdx, 400);
        Require(!stemMixBody.Contains("SetCompareSplitWipe(false)", StringComparison.Ordinal),
            "SetStemMix must not kill active Split Wipe compare view");

        // 7. Phase 5 Blue-vs-Gold & Live Voice Rescue XAML contract
        string xaml = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string needle in new[]
        {
            "x:Name=\"WatchLiveVoiceRescueToggle\"",
            "x:Name=\"SoundLiveVoiceRescueToggle\"",
            "x:Name=\"ClipKeyframeCanvas\"",
            "x:Name=\"ClipExportPresetCombo\"",
            "x:Name=\"EnhAutoRecommendBanner\"",
            "LIVE WHILE PLAYING · VOICE",
            "SAVES A CLEANED COPY",
            "Advanced engine options"
        })
        {
            Require(xaml.Contains(needle, StringComparison.Ordinal), $"MainWindow.xaml missing Phase 4/5 contract: {needle}");
        }
    }

    private static void SingingRemovalUnisonThreeHourCapAndWrappedTooltipsChecks()
    {
        // 1. Live Remove music & singing supports up to 3 hours (180 min) instead of 40 min
        Require(EnhanceCopyService.SubtitleVoiceMaxSeconds >= 180 * 60,
            $"SubtitleVoiceMaxSeconds must allow >= 180 min (3 hours), got {EnhanceCopyService.SubtitleVoiceMaxSeconds / 60:0} min");

        // 2. Explicit engine snapshot isolates cache folders cleanly (including bandit_v2 and bandit_roformer_unison)
        string dummyMedia = Path.Combine(LowbeamPaths.RepoRoot, "artifacts", "foundation-8s.mp4");
        string cBanditV2 = EnhanceCopyService.MusicOffCacheFolder(dummyMedia, "bandit_v2");
        string cBandit = EnhanceCopyService.MusicOffCacheFolder(dummyMedia, "bandit_dnr");
        string cUnison = EnhanceCopyService.MusicOffCacheFolder(dummyMedia, "bandit_roformer_unison");
        string cBs = EnhanceCopyService.MusicOffCacheFolder(dummyMedia, "bs_roformer");
        Require(cBanditV2 != cBandit && cBanditV2 != cUnison && cBanditV2 != cBs && cBandit != cUnison && cBandit != cBs && cUnison != cBs,
            "MusicOffCacheFolder must isolate bandit_v2, bandit_dnr, bandit_roformer_unison, and bs_roformer");

        // 3. Global App.xaml ToolTip style wraps strings cleanly (no horizontal clipping) + App.xaml.cs sets 30s ShowDuration
        string appXaml = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "App.xaml"));
        Require(appXaml.Contains("TargetType=\"ToolTip\"", StringComparison.Ordinal)
            && appXaml.Contains("DataType=\"{x:Type sys:String}\"", StringComparison.Ordinal)
            && appXaml.Contains("TextWrapping=\"Wrap\"", StringComparison.Ordinal),
            "App.xaml must define a global wrapping ToolTip style for sys:String");

        string appCs = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "App.xaml.cs"));
        Require(appCs.Contains("ToolTipService.ShowDurationProperty.OverrideMetadata", StringComparison.Ordinal),
            "App.xaml.cs must override ToolTipService.ShowDurationProperty globally");

        // 4. MainWindow.xaml has no local clipped ToolTip override, includes Bandit v2 & Unison stem options, and cleared stale/jargon copy
        string xaml = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.xaml"));
        Require(!xaml.Contains("<Style TargetType=\"ToolTip\">", StringComparison.Ordinal),
            "MainWindow.xaml must not override App.xaml's global wrapping ToolTip style");
        Require(xaml.Contains("Tag=\"bandit_v2\"", StringComparison.Ordinal)
            && xaml.Contains("Tag=\"bandit_roformer_unison\"", StringComparison.Ordinal),
            "MainWindow.xaml missing bandit_v2 or bandit_roformer_unison ComboBoxItem");
        Require(!xaml.Contains("Videos over 40 minutes keep the normal sound", StringComparison.Ordinal),
            "MainWindow.xaml still has stale 40-minute tooltip text");
        Require(!xaml.Contains("on your RTX 4070 SUPER", StringComparison.Ordinal),
            "MainWindow.xaml still hardcodes RTX 4070 SUPER in tooltip");

        // 5. Python audio_separate.py supports bandit_v2 (48 kHz DnR v3) and bandit_roformer_unison cleanly
        string py = File.ReadAllText(LowbeamPaths.AudioSeparateScript);
        Require(py.Contains("\"bandit_v2\"", StringComparison.Ordinal)
            && py.Contains("\"bandit_roformer_unison\"", StringComparison.Ordinal)
            && py.Contains("def _run_chunked_model_to_disk(", StringComparison.Ordinal),
            "audio_separate.py missing bandit_v2 or bandit_roformer_unison streaming support");
    }

    private static void SeedVr2ProgressRepeatFrameAndTrimStudioChecks()
    {
        // 1. SeedVR2 multi-chunk progress & ETA parser
        string seedPy = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "python", "seedvr2_rescue.py"));
        Require(seedPy.Contains("Chunk\\s+(\\d+)/(\\d+)", StringComparison.Ordinal)
            && seedPy.Contains("def _probe_frame_count(", StringComparison.Ordinal)
            && seedPy.Contains("def _format_eta(", StringComparison.Ordinal),
            "seedvr2_rescue.py missing multi-chunk progress & ETA tracking");

        // 2. Cross-window GPU lock holder status (another live PID reported; dead/stale PID ignored)
        string tmpHolder = Path.Combine(Path.GetTempPath(), $"lb_holder_{Guid.NewGuid():N}.json");
        try
        {
            int otherLivePid = Process.GetProcessesByName("explorer").FirstOrDefault()?.Id
                ?? Process.GetProcesses().First(p => p.Id > 4 && p.Id != Environment.ProcessId).Id;
            File.WriteAllText(tmpHolder, $"{{\"pid\":{otherLivePid},\"job\":\"SeedVR2 3B\",\"media\":\"Lj2.mp4\"}}");
            string liveStatus = GpuJobCoordinator.FormatWaitingHolderStatus(tmpHolder);
            Require(liveStatus.Contains("SeedVR2 3B", StringComparison.Ordinal) && liveStatus.Contains("Lj2.mp4", StringComparison.Ordinal),
                $"Unexpected live cross-window waiting status: {liveStatus}");

            File.WriteAllText(tmpHolder, "{\"pid\":999999,\"job\":\"GhostJob\",\"media\":\"dead.mp4\"}");
            string deadStatus = GpuJobCoordinator.FormatWaitingHolderStatus(tmpHolder);
            Require(!deadStatus.Contains("GhostJob", StringComparison.Ordinal),
                $"Stale/dead PID lock file must be ignored, got: {deadStatus}");
        }
        finally
        {
            if (File.Exists(tmpHolder)) File.Delete(tmpHolder);
        }

        // 3. RepeatButton frame-step & Trim Studio draggable handles XAML contract
        string xaml = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.xaml"));
        Require(xaml.Contains("<RepeatButton x:Name=\"FrameBackButton\"", StringComparison.Ordinal)
            && xaml.Contains("<RepeatButton x:Name=\"FrameForwardButton\"", StringComparison.Ordinal),
            "FrameBackButton and FrameForwardButton must be RepeatButton for press-and-hold stepping");
        Require(xaml.Contains("<Button x:Name=\"ClipButton\" Style=\"{StaticResource FlatIconKey}\"", StringComparison.Ordinal),
            "ClipButton (scissors) must be visible on the main transport bar");
        Require(xaml.Contains("MouseLeftButtonDown=\"ClipInFlag_MouseDown\"", StringComparison.Ordinal)
            && xaml.Contains("MouseLeftButtonDown=\"ClipOutFlag_MouseDown\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"ClipDurationText\"", StringComparison.Ordinal)
            && xaml.Contains("x:Name=\"ClipDimLeft\"", StringComparison.Ordinal),
            "Trim Studio missing draggable In/Out handles, duration pill, or dim overlay");

        // 4. Lossless copy trim bypasses GPU mutex & uses non-blocking ShowToast
        string clipCs = File.ReadAllText(Path.Combine(LowbeamPaths.RepoRoot, "src", "Lowbeam.App", "MainWindow.Clip.cs"));
        Require(clipCs.Contains("RunDirectCopyTrimAsync", StringComparison.Ordinal)
            && clipCs.Contains("ShowToast(doneText, output)", StringComparison.Ordinal)
            && !clipCs.Contains("MessageBox.Show(", StringComparison.Ordinal),
            "MainWindow.Clip.cs must bypass GPU mutex for lossless copy trim and use non-blocking ShowToast");
    }

    private static void Wave1AdversarialAuditHardeningChecks()
    {
        string repo = LowbeamPaths.RepoRoot;

        string sepPy = File.ReadAllText(Path.Combine(repo, "python", "audio_separate.py"));
        Require(sepPy.Contains("def _run_chunked_model_to_disk(", StringComparison.Ordinal)
            && sepPy.Contains("native_sr = 48000", StringComparison.Ordinal)
            && sepPy.Contains("def _stream_add_wavs(", StringComparison.Ordinal),
            "audio_separate.py must use streaming disk WAV processing and native 48 kHz extraction");

        string lavaPy = File.ReadAllText(Path.Combine(repo, "python", "lavasr_rescue.py"));
        Require(lavaPy.Contains("h264_nvenc", StringComparison.Ordinal) && lavaPy.Contains("libx264", StringComparison.Ordinal),
            "lavasr_rescue.py must include non-MP4 video codec fallback");

        string spandrelPy = File.ReadAllText(Path.Combine(repo, "python", "spandrel_upscale.py"));
        Require(spandrelPy.Contains("torch.linspace", StringComparison.Ordinal),
            "spandrel_upscale.py must feather interior tile overlap weights");

        string coordCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "GpuJobCoordinator.cs"));
        Require(coordCs.Contains("\" left\"", StringComparison.Ordinal) && coordCs.Contains("IsProcessAlive(", StringComparison.Ordinal),
            "GpuJobCoordinator.cs must suppress duplicate ETAs and verify lock holder PIDs are alive");

        string mpvCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MpvEngine.cs"));
        Require(mpvCs.Contains("demuxer-max-back-bytes", StringComparison.Ordinal)
            && mpvCs.Contains("512MiB", StringComparison.Ordinal)
            && mpvCs.Contains("CommandAsync(forward ? \"frame-step\" : \"frame-back-step\")", StringComparison.Ordinal),
            "MpvEngine.cs must set 512MiB back-buffer and use non-blocking CommandAsync for StepFrame");

        string clipCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.Clip.cs"));
        Require(clipCs.Contains("_engine.SeekFast(ms)", StringComparison.Ordinal)
            && clipCs.Contains("_clipDragGrabOffsetX", StringComparison.Ordinal)
            && clipCs.Contains("_seekRestartGenAtCommit", StringComparison.Ordinal),
            "MainWindow.Clip.cs must use SeekFast during handle drag, grab offset, and seek restart latch");

        string musicCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.MusicOff.cs"));
        Require(musicCs.Contains("_liveVoiceRescueOn = false", StringComparison.Ordinal)
            && musicCs.Contains("_originalAudioTrackId", StringComparison.Ordinal),
            "MainWindow.MusicOff.cs must clear Voice Rescue state and restore original audio track ID");

        string modeCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.ModeShell.cs"));
        Require(modeCs.Contains("_geminiConfirmedKey", StringComparison.Ordinal)
            && modeCs.Contains("Live hiss filter ON (instant, 0% GPU).", StringComparison.Ordinal)
            && modeCs.Contains("GetActiveCleanedAudioPathForSubtitles", StringComparison.Ordinal),
            "MainWindow.ModeShell.cs must key Gemini confirmation, keep hiss filter CPU-only, and feed cleaned live tracks to subtitles");

        string mainCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml.cs"));
        Require(mainCs.Contains("LowbeamPaths.Qwen3AsrScript", StringComparison.Ordinal)
            && mainCs.Contains("LowbeamPaths.WhisperBilingualScript", StringComparison.Ordinal),
            "MainWindow.xaml.cs must enable GenerateTranscriptButton for local Python ASR engines");

        string xaml = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml"));
        Require(!xaml.Contains("ToolTipService.ShowDuration=\"15000\"", StringComparison.Ordinal),
            "InfoButton must inherit the global 30s tooltip duration from App.xaml");
    }

    private static void Wave2And3EliteFeaturesChecks()
    {
        string repo = LowbeamPaths.RepoRoot;

        // 1. J/K/L shuttle & R repeat keys
        string keysCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.PlaybackKeys.cs"));
        Require(keysCs.Contains("0x4A", StringComparison.Ordinal)
            && keysCs.Contains("0x4B", StringComparison.Ordinal)
            && keysCs.Contains("0x4C", StringComparison.Ordinal)
            && keysCs.Contains("0x52", StringComparison.Ordinal),
            "MainWindow.PlaybackKeys.cs must wire J/K/L shuttle and R repeat keys");

        // 2. Smart Cut keyframe helper + live Smart Cut on real MP4
        Require(MainWindow.FindNextKeyframeAfterMs([0, 2000, 4000, 6000], 1500) == 2000,
            "FindNextKeyframeAfterMs must find the next keyframe strictly after startMs");
        Require(MainWindow.FindNextKeyframeAfterMs([0, 2000], 2000) is null,
            "FindNextKeyframeAfterMs must return null when no later keyframe exists");

        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        Require(ff.Ready, "FFmpeg runtime must be ready for Wave 2 Smart Cut and vidstab checks");
        string sample = Path.Combine(repo, "artifacts", "foundation-8s.mp4");
        string scOut = Path.Combine(Path.GetTempPath(), $"lb_smartcut_test_{Guid.NewGuid():N}.mp4");
        try
        {
            long[] kfs = MainWindow.ProbeKeyframesAsync(ff.FfprobePath, sample, CancellationToken.None).GetAwaiter().GetResult();
            int rc = MainWindow.RunSmartCutAsync(ff, sample, 1200, 4500, kfs, scOut).GetAwaiter().GetResult();
            Require(rc == 0 && File.Exists(scOut) && new FileInfo(scOut).Length > 2048,
                $"Live Smart Cut failed (rc={rc})");
        }
        finally
        {
            if (File.Exists(scOut)) File.Delete(scOut);
        }

        // 3. FFmpeg vidstab 1-click Stabilize tool wired in EnhanceCopyService + CanonicalPipelineOrder
        EnhanceTool? stabTool = EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == "stabilize");
        Require(stabTool is not null && EnhanceCopyService.WhyNot(stabTool) is null,
            "Stabilize shaky video (vidstab) tool must be registered and ready");
        List<string> pipeOrder = EnhanceCopyService.OrderPipelineTools(["sharper", "denoise", "stabilize"]);
        Require(pipeOrder.SequenceEqual(["stabilize", "denoise", "sharper"]),
            $"Expected stabilize -> denoise -> sharper order, got {string.Join(" -> ", pipeOrder)}");

        // 4. Crisp Live GLSL shader exists and is wired in MpvEngine + XAML
        string crispGlsl = Path.Combine(repo, "src", "Lowbeam.App", "Shaders", "lb_crisp_live.glsl");
        Require(File.Exists(crispGlsl) && File.ReadAllText(crispGlsl).Contains("//!HOOK MAIN", StringComparison.Ordinal),
            "lb_crisp_live.glsl shader missing or malformed");

        // 5. XAML contracts for Wave 2/3: A-B Loop, Smart Cut, GIF/WebP, Mini-Player PiP, Stabilize, Split Wipe Slider, Crisp Live
        string xaml = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string needle in new[]
        {
            "x:Name=\"ClipLoopToggle\"",
            "Tag=\"smart_cut\"",
            "Tag=\"gif\"",
            "Tag=\"webp\"",
            "x:Name=\"MiniPlayerButton\"",
            "x:Name=\"EnhStabilizeCheck\"",
            "x:Name=\"WatchCompareSplitSlider\"",
            "Tag=\"crisp\""
        })
        {
            Require(xaml.Contains(needle, StringComparison.Ordinal), $"MainWindow.xaml missing Wave 2 feature contract: {needle}");
        }

        // 6. Wave 3 SAM 2.1 Tiny moving-object tracking wired into ProPainter & VideoMaskWindow
        Require(File.Exists(LowbeamPaths.Sam2TrackScript), "python/sam2_track.py must exist");
        string ppPy = File.ReadAllText(LowbeamPaths.ProPainterScript);
        Require(ppPy.Contains("--track-moving", StringComparison.Ordinal) && ppPy.Contains("sam2_track.py", StringComparison.Ordinal),
            "propainter_erase.py must support --track-moving via sam2_track.py");
        string maskXaml = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "VideoMaskWindow.xaml"));
        Require(maskXaml.Contains("x:Name=\"TrackMovingObjectCheck\"", StringComparison.Ordinal),
            "VideoMaskWindow.xaml missing TrackMovingObjectCheck checkbox");
    }

    private static void SamAudioSeedVr2Fp8AndAuditHardeningChecks()
    {
        string repo = LowbeamPaths.RepoRoot;

        // 1. HuggingFaceTokenStore DPAPI round-trip
        string tmpTok = Path.Combine(Path.GetTempPath(), $"lb_hf_tok_{Guid.NewGuid():N}.dpapi");
        try
        {
            HuggingFaceTokenStore.Save("hf_test_roundtrip_123456", tmpTok);
            Require(HuggingFaceTokenStore.Load(tmpTok) == "hf_test_roundtrip_123456", "HuggingFaceTokenStore DPAPI round-trip failed");
            Require(HuggingFaceTokenStore.GetMaskedStatus(tmpTok).Contains("hf_t", StringComparison.Ordinal), "HuggingFaceTokenStore masked status missing");
            HuggingFaceTokenStore.Clear(tmpTok);
            Require(!File.Exists(tmpTok), "HuggingFaceTokenStore Clear did not delete file");
        }
        finally
        {
            if (File.Exists(tmpTok)) File.Delete(tmpTok);
        }

        // 2. Meta SAM-Audio Lite-Mode self-test passes in .venv-audio
        Require(File.Exists(LowbeamPaths.SamAudioEraseScript), "python/sam_audio_erase.py must exist");
        string selfOut = RunProcessChecked(LowbeamPaths.AudioPython, LowbeamPaths.PythonScriptsDir, LowbeamPaths.SamAudioEraseScript, "--self-test");
        Require(selfOut.Contains("SAM_AUDIO_SELF_TEST_OK", StringComparison.Ordinal), $"Unexpected SAM-Audio self-test output: {selfOut}");

        // 3. SeedVR2 3B FP8 face-quality upgrade: prefers FP8, uses wavelet color correction, skips FastDVDnet pre-blur
        string seedPy = File.ReadAllText(Path.Combine(repo, "python", "seedvr2_rescue.py"));
        Require(seedPy.Contains("seedvr2_ema_3b_fp8_e4m3fn.safetensors", StringComparison.Ordinal)
            && seedPy.Contains("\"--color_correction\", \"wavelet\"", StringComparison.Ordinal)
            && seedPy.Contains("target_res = 540", StringComparison.Ordinal),
            "seedvr2_rescue.py missing FP8 preference, wavelet color correction, or 540p micro-res guard");
        List<string> seedOrder = EnhanceCopyService.OrderPipelineTools(["denoise", "seedvr2", "voices"]);
        Require(!seedOrder.Contains("denoise") && seedOrder.SequenceEqual(["seedvr2", "voices"]),
            $"SeedVR2 pipeline must drop FastDVDnet pre-blur, got {string.Join(" -> ", seedOrder)}");

        // 4. Split Wipe uses live glsl-shader-opts //!PARAM SPLIT_X (zero disk rewrites)
        string splitGlsl = MpvEngine.BuildSplitWipeGlsl(0.5);
        Require(splitGlsl.Contains("//!PARAM SPLIT_X", StringComparison.Ordinal),
            "BuildSplitWipeGlsl must declare //!PARAM SPLIT_X for 60fps glsl-shader-opts updates");

        // 5. Meta SAM-Audio UI cards in Watch, Sound, and Settings
        string xaml = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string needle in new[]
        {
            "x:Name=\"WatchSamAudioPromptBox\"",
            "x:Name=\"SoundSamAudioPromptBox\"",
            "x:Name=\"SettingsHfTokenBox\"",
            "x:Name=\"LiveUpscaleCrispBtn\""
        })
        {
            Require(xaml.Contains(needle, StringComparison.Ordinal), $"MainWindow.xaml missing SAM-Audio or LiveUpscaler control: {needle}");
        }
    }

    private static void StudioSuperpowersAndUiOverhaulChecks()
    {
        string repo = LowbeamPaths.RepoRoot;

        // 1. All 7 new Python worker files exist on disk
        foreach (string script in new[]
        {
            LowbeamPaths.CodeFormerVideoScript,
            Path.Combine(LowbeamPaths.PythonScriptsDir, "_codeformer_arch.py"),
            LowbeamPaths.Sam2FxScript,
            LowbeamPaths.MatAnyoneCutoutScript,
            LowbeamPaths.DepthBokehScript,
            LowbeamPaths.VoiceDubSwapScript,
            LowbeamPaths.PhotoPromptEditScript
        })
        {
            Require(File.Exists(script), $"Missing Studio Python worker: {script}");
        }

        // 2. CodeFormer & Depth Bokeh registered, ready, and ordered properly in CanonicalPipelineOrder
        EnhanceTool? cf = EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == "codeformer");
        EnhanceTool? db = EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == "depth_bokeh");
        Require(cf is not null && EnhanceCopyService.WhyNot(cf) is null, "CodeFormer video face refiner must be registered and ready");
        Require(db is not null && EnhanceCopyService.WhyNot(db) is null, "Depth-Anything-V2 portrait blur must be registered and ready");
        List<string> ordered = EnhanceCopyService.OrderPipelineTools(["smoother", "codeformer", "seedvr2", "depth_bokeh"]);
        Require(ordered.SequenceEqual(["seedvr2", "codeformer", "depth_bokeh", "smoother"]),
            $"Expected seedvr2 -> codeformer -> depth_bokeh -> smoother, got {string.Join(" -> ", ordered)}");

        // 3. Model directories verified on disk
        Require(EnhanceCopyService.FindCodeFormerModel() is not null, "CodeFormer weights missing");
        Require(EnhanceCopyService.FindDepthV2ModelDir() is not null, "Depth-Anything-V2-Small model dir missing");
        Require(EnhanceCopyService.FindMatAnyone2Dir() is not null, "MatAnyone 2 model/repo dir missing");
        Require(EnhanceCopyService.FindQwenTtsModelDir() is not null, "Qwen3-TTS 0.6B-Base model dir missing");
        Require(EnhanceCopyService.FindOmniGenModelDir() is not null, "OmniGen-v1 model dir missing");

        // 4. Live self-tests: Qwen3-TTS + Qwen3-ASR coexistence in .venv-qwen, and OmniGen in .venv-vision
        string ttsSelf = RunProcessChecked(LowbeamPaths.QwenPython, LowbeamPaths.PythonScriptsDir, LowbeamPaths.VoiceDubSwapScript, "--self-test");
        Require(ttsSelf.Contains("QWEN3_TTS_SELF_TEST_OK", StringComparison.Ordinal), $"Unexpected Qwen3-TTS self-test: {ttsSelf}");
        string qwenCoexist = RunProcessChecked(LowbeamPaths.QwenPython, LowbeamPaths.PythonScriptsDir, "-c", "import qwen_tts, qwen_asr; print('QWEN_COEXIST_OK')");
        Require(qwenCoexist.Contains("QWEN_COEXIST_OK", StringComparison.Ordinal), $"Qwen3-ASR / Qwen3-TTS coexistence check failed: {qwenCoexist}");
        string omniSelf = RunProcessChecked(LowbeamPaths.VisionPython, LowbeamPaths.PythonScriptsDir, LowbeamPaths.PhotoPromptEditScript, "--self-test");
        Require(omniSelf.Contains("OMNIGEN_SELF_TEST_OK", StringComparison.Ordinal), $"Unexpected OmniGen self-test: {omniSelf}");

        // 5. Live FFmpeg 9.1 HDR -> SDR tone-mapping export test
        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        Require(ff.Ready, "FFmpeg runtime must be ready for HDR -> SDR check");
        string sample = Path.Combine(repo, "artifacts", "foundation-8s.mp4");
        string hdrOut = Path.Combine(Path.GetTempPath(), $"lb_hdr_test_{Guid.NewGuid():N}.mp4");
        try
        {
            RunFfmpegForTest(ff.FfmpegPath, "-hide_banner", "-loglevel", "error", "-y", "-t", "1", "-i", sample,
                "-vf", EnhanceCopyService.HdrToSdrFilter + ",scale=trunc(iw/2)*2:trunc(ih/2)*2",
                "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p", "-an", hdrOut);
            Require(File.Exists(hdrOut) && new FileInfo(hdrOut).Length > 2048, "Live HDR -> SDR zscale+hable export failed");
        }
        finally
        {
            if (File.Exists(hdrOut)) File.Delete(hdrOut);
        }

        // 6. Studio UI/UX overhaul XAML contracts
        string xaml = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string needle in new[]
        {
            "x:Name=\"AudioSubTabLive\"",
            "x:Name=\"AudioSubTabDub\"",
            "x:Name=\"WatchAutoDubBtn\"",
            "x:Name=\"WatchVoiceSwapBtn\"",
            "x:Name=\"SoundAutoDubBtn\"",
            "x:Name=\"SoundVoiceSwapBtn\"",
            "x:Name=\"EnhTabFx\"",
            "x:Name=\"EnhCodeFormerCheck\"",
            "x:Name=\"EnhSam2BlurBtn\"",
            "x:Name=\"EnhMatAnyoneBtn\"",
            "x:Name=\"EnhDepthBokehBtn\"",
            "x:Name=\"EnhSam2ReframeBtn\"",
            "x:Name=\"WatchHdrToSdrBtn\"",
            "x:Name=\"PicturePromptEditBox\"",
            "x:Name=\"PicturePromptEditRunBtn\""
        })
        {
            Require(xaml.Contains(needle, StringComparison.Ordinal), $"MainWindow.xaml missing Studio UI control: {needle}");
        }
    }

    private static void FinalLockPassAuditHardeningChecks()
    {
        string repo = LowbeamPaths.RepoRoot;

        // 1. ToolHealthService covers .venv-qwen and all 6 new Studio models
        ToolHealthReport health = ToolHealthService.Inspect();
        Require(health.AudioPython.Ready && health.AudioPython.Detail.Contains("Qwen=OK", StringComparison.Ordinal),
            $"ToolHealthService Audio/Qwen check failed: {health.AudioPython.Detail}");
        foreach (string token in new[] { "CodeFormer=True", "SAM2FX=True", "MatAnyone2=True", "DepthV2=True", "Qwen3TTS=True", "OmniGen=True" })
        {
            Require(health.EnhanceBinaries.Detail.Contains(token, StringComparison.Ordinal),
                $"ToolHealthService missing ready Studio model token {token}: {health.EnhanceBinaries.Detail}");
        }
        Require(EnhanceCopyService.FindCodeFormerModel() is not null && EnhanceCopyService.FindSam2ModelDir() is not null,
            "CodeFormer (3 weights) and SAM 2.1 model checks must pass");

        // 2. Rotated smartphone video probe swaps width & height cleanly
        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        Require(ff.Ready, "FFmpeg must be ready");
        string sample = Path.Combine(repo, "artifacts", "foundation-8s.mp4");
        string rotVid = Path.Combine(Path.GetTempPath(), $"lb_rot90_{Guid.NewGuid():N}.mp4");
        try
        {
            RunFfmpegForTest(ff.FfmpegPath, "-hide_banner", "-loglevel", "error", "-y", "-display_rotation", "90", "-i", sample, "-t", "1", "-c", "copy", rotVid);
            string probeOut = RunProcessChecked(LowbeamPaths.VisionPython, LowbeamPaths.PythonScriptsDir, "-c",
                $"import _video_pipe as vp; w,h,*_ = vp.probe_video(r'{rotVid}'); print(f'{{w}}x{{h}}')");
            Require(probeOut.Trim() == "360x640", $"Expected rotated probe 360x640, got '{probeOut.Trim()}'");
        }
        finally
        {
            if (File.Exists(rotVid)) File.Delete(rotVid);
        }

        // 3. Gemini cost guard, locked subtitle reuse, workflow lock, and window-close cancellation contracts
        string voiceCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.StudioVoice.cs"));
        Require(voiceCs.Contains("ConfirmGeminiCloudCallIfNeeded", StringComparison.Ordinal)
            && voiceCs.Contains("GeminiApiKeyStore.HasKey", StringComparison.Ordinal)
            && voiceCs.Contains("LockedTranscriptStore.TryGetState", StringComparison.Ordinal)
            && voiceCs.Contains("TryBeginGpuWorkflow", StringComparison.Ordinal),
            "MainWindow.StudioVoice.cs missing Gemini cost guard, LockedTranscriptStore reuse, or unified GPU workflow lock");

        string mainCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml.cs"));
        Require(mainCs.Contains("_voiceDubCts?.Cancel()", StringComparison.Ordinal)
            && mainCs.Contains("_studioFxCts?.Cancel()", StringComparison.Ordinal)
            && mainCs.Contains("_pictureAiCts?.Cancel()", StringComparison.Ordinal)
            && mainCs.Contains("EnhanceCopyService.KillAll()", StringComparison.Ordinal),
            "MainWindow_Closed must cancel all Studio CTSes and call EnhanceCopyService.KillAll()");

        // 4. Shared AudioScope visible outside AudioDubPanel, SoundSamAudioStatusText exists, EnhProgress pinned above EnhClipPanel, stale Cut & AI gone
        string xaml = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml"));
        int scopeIdx = xaml.IndexOf("x:Name=\"AudioScopeWholeBtn\"", StringComparison.Ordinal);
        int livePanelIdx = xaml.IndexOf("x:Name=\"AudioLivePanel\"", StringComparison.Ordinal);
        Require(scopeIdx > 0 && livePanelIdx > scopeIdx, "AudioScopeWholeBtn must sit above AudioLivePanel so SAM-Audio Save Copy and Dub & Voice AI both see it");
        Require(xaml.Contains("x:Name=\"SoundSamAudioStatusText\"", StringComparison.Ordinal), "Sound Mode SAM-Audio card missing SoundSamAudioStatusText");
        int enhProgIdx = xaml.IndexOf("x:Name=\"EnhProgress\"", StringComparison.Ordinal);
        int enhClipIdx = xaml.IndexOf("x:Name=\"EnhClipPanel\"", StringComparison.Ordinal);
        Require(enhProgIdx > 0 && enhClipIdx > enhProgIdx, "EnhProgress must be pinned above EnhClipPanel so progress stays visible without scrolling");

        string cmdCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.CommandPalette.cs"));
        string drawersCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.Drawers.cs"));
        Require(!cmdCs.Contains("Cut & AI", StringComparison.Ordinal) && !drawersCs.Contains("Cut & AI", StringComparison.Ordinal),
            "Stale 'Cut & AI' labels must be updated to 'Studio'");
    }

    private static void Tracks1And2HardeningLogsHarmonyAndUiChecks()
    {
        string repo = LowbeamPaths.RepoRoot;

        // 1. Rotating LowbeamLog writes structured entries under %LOCALAPPDATA%\Lowbeam\Logs
        string probeTag = $"AcceptanceProbe_{Guid.NewGuid():N}";
        LowbeamLog.Job("Test", probeTag);
        Require(File.Exists(LowbeamLog.TodayJobsLogPath), $"Missing today's jobs log: {LowbeamLog.TodayJobsLogPath}");
        Require(File.ReadAllText(LowbeamLog.TodayJobsLogPath).Contains(probeTag, StringComparison.Ordinal),
            "LowbeamLog.Job did not persist test entry to rotating jobs log");

        // 2. Stall Watchdog state & icon contract on JobRow / GpuJobItem
        JobRow row = new("Test Job", "clip.mp4", null);
        Require(row.Icon == "…", $"Expected working icon, got {row.Icon}");
        row.StalledWarning = true;
        Require(row.Icon == "⚠", $"Expected stall warning icon ⚠, got {row.Icon}");

        // 3. Cross-tool harmony: LocalTranscriptionOptions carries PreCleanedAudioPath & MusicOff excludes SAM-Audio tracks
        LocalTranscriptionOptions opts = new(PreCleanedAudioPath: @"C:\temp\cleaned.wav");
        Require(opts.PreCleanedAudioPath == @"C:\temp\cleaned.wav", "LocalTranscriptionOptions.PreCleanedAudioPath mismatch");
        string musicCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.MusicOff.cs"));
        Require(musicCs.Contains("SAM-Audio (", StringComparison.Ordinal) && musicCs.Contains("_stemsCts", StringComparison.Ordinal),
            "MainWindow.MusicOff.cs must exclude SAM-Audio from native tracks and store cancellable _stemsCts");

        // 4. Whole-App UI De-Clunk & Look carry-over XAML contracts
        string xaml = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml"));
        foreach (string needle in new[]
        {
            "x:Name=\"StudioRangeBar\"",
            "x:Name=\"AudioRangeBar\"",
            "x:Name=\"ClipIncludeLookCheck\"",
            "x:Name=\"EnhIncludeLookCheck\"",
            "x:Name=\"SettingsOpenLogsButton\"",
            "Click=\"OpenLogsFolder_Click\"",
            "SelectionChanged=\"SettingsSamAudioSizeCombo_SelectionChanged\"",
            "x:Name=\"ScreenshotTransportButton\""
        })
        {
            Require(xaml.Contains(needle, StringComparison.Ordinal), $"MainWindow.xaml missing hardened UI contract: {needle}");
        }
        Require(!xaml.Contains("Text=\"RUNNING NOW\"", StringComparison.Ordinal), "Empty Home still shows stale RUNNING NOW label");

        // 5. Python worker hardening contracts (SAM-Audio chunk progress, DarkIR rotation, Whisper CPU fallback warning, Resemble stdout/stderr merge)
        Require(File.ReadAllText(Path.Combine(repo, "python", "darkir_fast.py")).Contains("stream_side_data=rotation", StringComparison.Ordinal),
            "darkir_fast.py must probe rotation metadata");
        Require(File.ReadAllText(Path.Combine(repo, "python", "whisper_bilingual.py")).Contains("WARNING_CPU_FALLBACK|", StringComparison.Ordinal),
            "whisper_bilingual.py must emit WARNING_CPU_FALLBACK when falling back to CPU");
        Require(File.ReadAllText(Path.Combine(repo, "python", "resemble_voice.py")).Contains("stderr=subprocess.STDOUT", StringComparison.Ordinal),
            "resemble_voice.py must merge MossFormer stderr into stdout to avoid pipe deadlock");
        Require(File.ReadAllText(Path.Combine(repo, "python", "sam_audio_erase.py")).Contains("(chunk {idx + 1}/{n_chunks})", StringComparison.Ordinal),
            "sam_audio_erase.py must stream per-chunk progress");
    }

    private static void Master360Phase1HardeningChecks()
    {
        string repo = LowbeamPaths.RepoRoot;

        // 1. P0-1: HDR-safe Look shaders (no hard 1.0 clamp in lb_whitebalance/lb_clarity, clamped midtone weight)
        string wb = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "Shaders", "lb_whitebalance.glsl"));
        Require(!wb.Contains("clamp(balanced, 0.0, 1.0)", StringComparison.Ordinal) && wb.Contains("maxCap", StringComparison.Ordinal),
            "lb_whitebalance.glsl must preserve scene-linear HDR > 1.0 highlights");
        string clarity = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "Shaders", "lb_clarity.glsl"));
        Require(!clarity.Contains("clamp(outc, 0.0, 1.0)", StringComparison.Ordinal) && clarity.Contains("clamp(1.0 - abs(luma - 0.5) * 2.0, 0.0, 1.0)", StringComparison.Ordinal),
            "lb_clarity.glsl must clamp midtone weight and avoid hard 1.0 HDR clipping");

        // 2. P1-1: Elapsed time log format uses :0.0 not :0.1
        string coordCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "GpuJobCoordinator.cs"));
        Require(!coordCs.Contains("ElapsedSeconds:0.1", StringComparison.Ordinal) && coordCs.Contains("IsCurrentFlowHoldingGate", StringComparison.Ordinal),
            "GpuJobCoordinator.cs must fix :0.1 elapsed bug and expose re-entrant gate check");

        // 3. P1-4: Global LRU cache manager evicts oldest caches while strictly exempting Transcription\Locked
        string tmpRoot = Path.Combine(Path.GetTempPath(), "lowbeam_lru_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            string musicOld = Path.Combine(tmpRoot, "cache", "music_off", "old_film");
            string musicNew = Path.Combine(tmpRoot, "cache", "music_off", "new_film");
            string lockedDir = Path.Combine(tmpRoot, "Transcription", "Locked");
            Directory.CreateDirectory(musicOld);
            Directory.CreateDirectory(musicNew);
            Directory.CreateDirectory(lockedDir);

            string oldFile = Path.Combine(musicOld, "voice.wav");
            string newFile = Path.Combine(musicNew, "voice.wav");
            string lockedFile = Path.Combine(lockedDir, "saved_sub.srt");
            File.WriteAllBytes(oldFile, new byte[4096]);
            File.WriteAllBytes(newFile, new byte[4096]);
            File.WriteAllText(lockedFile, "1\n00:00:01,000 --> 00:00:02,000\nKeep me\n");
            File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-5));
            Directory.SetLastWriteTimeUtc(musicOld, DateTime.UtcNow.AddDays(-5));
            File.SetLastWriteTimeUtc(newFile, DateTime.UtcNow);
            Directory.SetLastWriteTimeUtc(musicNew, DateTime.UtcNow);

            Require(LowbeamCacheManager.IsProtectedPath(lockedFile, tmpRoot), "Transcription\\Locked must be protected");
            CachePruneReport report = LowbeamCacheManager.PruneToBudget(maxBytesOverride: 5000, appDataRoot: tmpRoot);
            Require(!Directory.Exists(musicOld), "Oldest cache folder should be evicted to fit budget");
            Require(Directory.Exists(musicNew), "Newest cache folder should remain under budget");
            Require(File.Exists(lockedFile), "Transcription\\Locked file must NEVER be evicted by cache pruning");
            Require(report.EntriesRemoved >= 1 && report.BytesFreed >= 4096, "CachePruneReport must report freed bytes");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true); } catch { }
        }

        // 4. P1-7: LocalLlmTranslationService strips <think> and preserves multi-line subtitle cues
        string llmSample = "<think>reasoning</think>\n[1] First line\nSecond line\n[2] Another cue";
        Require(LocalLlmTranslationService.TryParseNumberedTranslations(llmSample, 2, out List<string> parsed)
            && parsed.Count == 2
            && parsed[0] == "First line\nSecond line"
            && parsed[1] == "Another cue",
            "LocalLlmTranslationService must strip <think> and preserve multi-line subtitle cues");

        // 5. P0-2 / P0-3 / P0-4 / P0-5 / P2-1 source contracts
        string taggerCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "SoundEventTagger.cs"));
        Require(taggerCs.Contains("StandardError.ReadToEndAsync", StringComparison.Ordinal) && taggerCs.Contains("EnqueueAsync", StringComparison.Ordinal),
            "SoundEventTagger.cs must drain stderr asynchronously and coordinate GPU access");
        string mpvCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MpvEngine.cs"));
        Require(mpvCs.Contains("mpv_observe_property", StringComparison.Ordinal)
            && mpvCs.Contains("lb_split_wipe_{Environment.ProcessId}", StringComparison.Ordinal)
            && mpvCs.Contains("Set(\"glsl-shader-opts\", string.Empty)", StringComparison.Ordinal),
            "MpvEngine.cs must observe hot properties lock-free, use unique split-wipe shader path, and clear glsl-shader-opts");
        string hostCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "VideoSurfaceHost.cs"));
        Require(hostCs.Contains("WmRButtonDown", StringComparison.Ordinal) && hostCs.Contains("VideoRightClicked", StringComparison.Ordinal),
            "VideoSurfaceHost.cs must handle cross-thread WM_PARENTNOTIFY right-click for video context menu");
    }

    private static void Master360Phases2To6Checks()
    {
        string repo = LowbeamPaths.RepoRoot;
        string tmp = Path.Combine(Path.GetTempPath(), "lowbeam_360_p26_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            // --- Phase 2: PerFileStateStore, PresetStore, Multi-Segment Keep/Remove-Middle, UI Controls ---
            PerFileStateStore pfStore = new(Path.Combine(tmp, "per-file-state.json"));
            string fakeVid = Path.Combine(tmp, "demo_clip.mp4");
            pfStore.Upsert(new PerFileMediaState(fakeVid, 42_000, 120_000, 1.25, PictureLook.Neutral with { Shadows = 18 }, 0.15, -0.25, 1.1, null, 100.0, DateTimeOffset.UtcNow));
            Require(pfStore.TryGetResumePositionMs(fakeVid) == 42_000, "PerFileStateStore must resume mid-video position");
            pfStore.Upsert(new PerFileMediaState(fakeVid, 118_500, 120_000, 1.0, null, 0, 0, 1.0, null, 100.0, DateTimeOffset.UtcNow));
            Require(pfStore.TryGetResumePositionMs(fakeVid) is null, "PerFileStateStore must reset near-EOF playback to start");

            PresetStore presetStore = new(Path.Combine(tmp, "presets.json"));
            presetStore.SaveLookPreset(new SavedLookPreset("Night Test", PictureLook.Neutral with { Shadows = 30, Temp = -10 }));
            presetStore.SaveAudioPreset(new SavedAudioPreset("Clean Speech", true, 85, true, false, true, "bandit_v2"));
            PresetStore reloadedPresets = new(Path.Combine(tmp, "presets.json"));
            Require(reloadedPresets.GetLookPresets().Any(p => p.Name == "Night Test" && p.Look.Shadows == 30), "SavedLookPreset failed round-trip");
            Require(reloadedPresets.GetAudioPresets().Any(p => p.Name == "Clean Speech" && p.NightMode), "SavedAudioPreset failed round-trip");
            Require(!reloadedPresets.DeleteLookPreset("Neutral (Reset)"), "Built-in look presets must not be deletable");

            var segs = new List<(long StartMs, long EndMs)> { (10_000, 20_000), (40_000, 50_000) };
            var keepSegs = MainWindow.ComputeEffectiveSegments(segs, removeMiddle: false, durationMs: 60_000);
            var rmSegs = MainWindow.ComputeEffectiveSegments(segs, removeMiddle: true, durationMs: 60_000);
            Require(keepSegs.Count == 2 && keepSegs[0].StartMs == 10_000 && keepSegs[1].EndMs == 50_000, "Keep segments mismatch");
            Require(rmSegs.Count == 3 && rmSegs[0] == (0, 10_000) && rmSegs[1] == (20_000, 40_000) && rmSegs[2] == (50_000, 60_000),
                $"Remove-middle inverse segments mismatch (got {rmSegs.Count})");

            // --- Phase 3: 3D .cube LUT Blending, Bundled Shaders, DV Guard, Composable AF, FFmpeg Filters ---
            string cubePath = Path.Combine(tmp, "test2x2x2.cube");
            File.WriteAllText(cubePath, string.Join('\n', [
                "TITLE \"UnitTest\"",
                "LUT_3D_SIZE 2",
                "0.0 0.0 0.0",
                "1.0 0.0 0.0",
                "0.0 1.0 0.0",
                "1.0 1.0 0.0",
                "0.0 0.0 1.0",
                "1.0 0.0 1.0",
                "0.0 1.0 1.0",
                "0.5 0.5 0.5"
            ]));
            string blendedCube = LutCubeBlender.PrepareBlendedCube(cubePath, 50.0);
            Require(File.Exists(blendedCube), "LutCubeBlender did not create blended cube");
            string lastLine = File.ReadAllLines(blendedCube).Last(l => !string.IsNullOrWhiteSpace(l));
            Require(lastLine.Contains("0.75", StringComparison.Ordinal), $"Expected 50% blend of (1,1,1) & (0.5,0.5,0.5) = 0.75, got: {lastLine}");

            Require(File.Exists(Path.Combine(repo, "src", "Lowbeam.App", "Shaders", "KrigBilateral.glsl")), "Missing KrigBilateral.glsl");
            Require(File.Exists(Path.Combine(repo, "src", "Lowbeam.App", "Shaders", "SSimSuperRes.glsl")), "Missing SSimSuperRes.glsl");
            Require(File.Exists(Path.Combine(repo, "python", "vmaf_shrink.py")), "Missing vmaf_shrink.py");

            string afCombo = MpvEngine.BuildAfString(1.0, false, voiceBoost: true, voiceAmount: 80, voiceSurround: false, nightMode: true, noiseReduction: true, autoLevelVolume: true, deClip: true);
            Require(afCombo.Contains("adeclip", StringComparison.Ordinal)
                && afCombo.Contains("dynaudnorm", StringComparison.Ordinal)
                && afCombo.Contains("highpass", StringComparison.Ordinal)
                && afCombo.Contains("speechnorm", StringComparison.Ordinal)
                && afCombo.Contains("afftdn", StringComparison.Ordinal),
                $"MpvEngine.BuildAfString must compose all 5 live audio stages without dropping any: {afCombo}");

            string ffLook = ColorCastAnalyzer.BuildFfmpegFilter(PictureLook.Neutral, cubePath, 50.0, deflicker: true, deinterlace: true, ivtc: false);
            Require(ffLook.Contains("bwdif", StringComparison.Ordinal) && ffLook.Contains("deflicker", StringComparison.Ordinal) && ffLook.Contains("lut3d=", StringComparison.Ordinal),
                $"BuildFfmpegFilter missing bwdif/deflicker/lut3d: {ffLook}");

            // --- Phase 4: AudioPipelineService, 2-Pass Loudnorm, alass Auto-Sync, Stem-Fission, Harmony Guard ---
            FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
            Require(ff.Ready, "FFmpeg runtime must be ready");
            string sampleWav = Path.Combine(tmp, "speech.wav");
            RunFfmpegForTest(ff.FfmpegPath, "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=1.5", "-ar", "48000", "-ac", "1", sampleWav);

            AudioStageChain chainA = new(BaseMode: "stem", StemEngine: "stem_fission_large", DeClip: true, DeReverb: "stem_fission_dereverb", BandwidthRescue: true);
            AudioStageChain chainB = new(BaseMode: "original");
            string hashA = AudioPipelineService.ComputePipelineHash(sampleWav, chainA);
            string hashB = AudioPipelineService.ComputePipelineHash(sampleWav, chainB);
            Require(hashA != hashB && hashA.Length == 16, "AudioPipelineService.ComputePipelineHash must distinguish chains");
            Require(chainA.ShortSummary().Contains("Meta Stem-Fission Studio", StringComparison.Ordinal) && chainA.ShortSummary().Contains("De-Clip", StringComparison.Ordinal),
                $"Unexpected AudioStageChain.ShortSummary: {chainA.ShortSummary()}");

            string loudnorm2Pass = AudioPipelineService.BuildTwoPassLoudnormFilterAsync(ff.FfmpegPath, sampleWav, includeDeClip: true, includeHighpass: true).GetAwaiter().GetResult();
            Require(loudnorm2Pass.Contains("adeclip", StringComparison.Ordinal) && loudnorm2Pass.Contains("linear=true", StringComparison.Ordinal),
                $"Expected 2-pass linear loudnorm + adeclip, got: {loudnorm2Pass}");

            LocalTranscriptionOptions optA = new(AudioPipelineHash: hashA);
            LocalTranscriptionOptions optB = new(AudioPipelineHash: hashB);
            Require(optA.AudioPipelineHash != optB.AudioPipelineHash, "LocalTranscriptionOptions must carry AudioPipelineHash");

            Require(SubtitleSyncService.FindAlassExe() is { } alassExe && File.Exists(alassExe), "alass-cli.exe must be present");
            Require(MainWindow.NormalizeStemEngine("stem_fission_small") == "stem_fission_small"
                && MainWindow.NormalizeStemEngine("stem_fission_large") == "stem_fission_large",
                "NormalizeStemEngine must support stem_fission_small and stem_fission_large");
            Require(!File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml.cs")).Contains("CleanAudio: _liveNoiseReduction", StringComparison.Ordinal),
                "MainWindow.xaml.cs must not pass _liveNoiseReduction into CleanAudio (accidental GPU MossFormer2 trigger)");
            Require(!File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.StudioVoice.cs")).Contains("CleanAudio: _liveNoiseReduction", StringComparison.Ordinal),
                "MainWindow.StudioVoice.cs must not pass _liveNoiseReduction into CleanAudio");

            // --- Phase 5: Pictures 1:1 Pan/Zoom, Crop Math, Atomic EXIF Save, Geometry/Dedupe Workers ---
            var crop169 = MainWindow.ComputeNormalizedCropRect(1000, 1000, 16.0 / 9.0, 0.0);
            Require(Math.Abs(crop169.W - 1.0) < 0.001 && Math.Abs(crop169.H - (9.0 / 16.0)) < 0.01, "16:9 crop math on 1:1 image mismatch");

            string img1 = Path.Combine(tmp, "p1.png");
            string img2 = Path.Combine(tmp, "p2.png");
            RunFfmpegForTest(ff.FfmpegPath, "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=128x96:duration=0.1", "-frames:v", "1", img1);
            File.Copy(img1, img2, overwrite: true);

            string croppedOut = Path.Combine(tmp, "p1_crop.png");
            RunProcessChecked(LowbeamPaths.VisionPython, LowbeamPaths.PythonScriptsDir,
                LowbeamPaths.PhotoGeometryScript, "crop", "--input", img1, "--output", croppedOut, "--x", "0.1", "--y", "0.1", "--w", "0.8", "--h", "0.8");
            Require(File.Exists(croppedOut) && new FileInfo(croppedOut).Length > 200, "photo_geometry.py crop failed");

            string dedupeJson = Path.Combine(tmp, "dedupe.json");
            RunProcessChecked(LowbeamPaths.VisionPython, LowbeamPaths.PythonScriptsDir,
                LowbeamPaths.PhotoDedupeScript, "--folder", tmp, "--output", dedupeJson, "--max-distance", "6");
            Require(File.Exists(dedupeJson) && File.ReadAllText(dedupeJson).Contains("p1.png", StringComparison.Ordinal), "photo_dedupe.py did not cluster identical PNGs");

            // --- Phase 6: Cloud GPU 9-Tool Manifest, SHA-256 Verification, Non-Blocking Parallel EnqueueCloudAsync, Hardened Notebook ---
            Require(CloudGpuService.FindRcloneExe() is not null, "rclone.exe must be discoverable");
            foreach (string toolId in new[] { "darkir", "propainter", "sharper", "smoother", "seedvr2_7b", "star", "flashvsr", "kandinsky", "faithdiff" })
            {
                string m = CloudGpuService.BuildJobManifestJson("j-test", toolId, "clip.mp4", false, 12.0);
                Require(m.Contains($"\"{toolId}\"", StringComparison.Ordinal) && !m.Contains("HF_TOKEN", StringComparison.OrdinalIgnoreCase),
                    $"Cloud manifest invalid for {toolId}");
            }
            string batched = CloudGpuService.BuildBatchedJobManifestJson("j-batch", [new CloudToolSpec("darkir"), new CloudToolSpec("sharper")], "clip.mp4", false, 10.0);
            Require(batched.Contains("\"darkir\"", StringComparison.Ordinal) && batched.Contains("\"sharper\"", StringComparison.Ordinal),
                "BuildBatchedJobManifestJson must include all chained tools");

            string payloadFile = Path.Combine(tmp, "out_verify.bin");
            byte[] payloadBytes = new byte[2048];
            Random.Shared.NextBytes(payloadBytes);
            File.WriteAllBytes(payloadFile, payloadBytes);
            string goodSha = Convert.ToHexString(SHA256.HashData(payloadBytes));
            CloudGpuService.VerifyDownloadedOutput(payloadFile, 1024, payloadBytes.Length, goodSha);
            bool caughtBadSha = false;
            try { CloudGpuService.VerifyDownloadedOutput(payloadFile, 1024, payloadBytes.Length, "0000000000000000"); }
            catch (InvalidDataException) { caughtBadSha = true; }
            Require(caughtBadSha, "VerifyDownloadedOutput must reject SHA-256 mismatch");

            // Prove EnqueueCloudAsync NEVER blocks behind a held local RTX EnqueueAsync lock!
            using ManualResetEventSlim localGateEntered = new(false);
            using ManualResetEventSlim releaseLocalGate = new(false);
            Task localTask = Task.Run(() => GpuJobCoordinator.Shared.EnqueueAsync(
                "Local RTX Hold Test", "test.mp4",
                (ctx, ct) =>
                {
                    localGateEntered.Set();
                    releaseLocalGate.Wait(TimeSpan.FromSeconds(5), ct);
                    return Task.FromResult(1);
                },
                CancellationToken.None));
            Require(localGateEntered.Wait(TimeSpan.FromSeconds(5)), "Local GPU lock did not enter");
            try
            {
                int cloudResult = GpuJobCoordinator.Shared.EnqueueCloudAsync(
                    "Parallel Cloud Test", "test.mp4",
                    (ctx, ct) => Task.FromResult(42),
                    CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                Require(cloudResult == 42, "EnqueueCloudAsync must execute concurrently while local GPU gate is held");
            }
            finally
            {
                releaseLocalGate.Set();
                localTask.Wait(TimeSpan.FromSeconds(5));
            }

            string nb = File.ReadAllText(Path.Combine(repo, "colab", "lowbeam_cloud_worker.ipynb"));
            using (JsonDocument nbDoc = JsonDocument.Parse(nb))
            {
                Require(nbDoc.RootElement.GetProperty("nbformat").GetInt32() == 4, "Colab notebook must be valid nbformat 4 JSON");
            }
            foreach (string req in new[] { "userdata.get", "cancel.flag", "output_sha256", "runtime.unassign()", "kandinsky", "faithdiff", "seedvr2_7b", "star", "flashvsr", "DarkIR_384.pt", "threading.Thread", "load_quantized_pipeline", "fd_out" })
            {
                Require(nb.Contains(req, StringComparison.Ordinal), $"Colab notebook missing hardened requirement: {req}");
            }
            Require(!nb.Contains("Placeholder hook for DarkIR", StringComparison.Ordinal), "Colab notebook must not contain DarkIR placeholder no-op");

            string qolCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.Phase2QoL.cs"));
            Require(qolCs.Contains("\"--output\"", StringComparison.Ordinal) && qolCs.Contains("\"shots_ms\"", StringComparison.Ordinal),
                "TransNetV2 handler must pass --output and parse shots_ms JSON");
            string silCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "SilenceDetectionService.cs"));
            Require(!silCs.Contains("\"-45.0\"", StringComparison.Ordinal), "SilenceDetectionService must forward noiseDb instead of hardcoded -45.0");
            string vmafPy = File.ReadAllText(Path.Combine(repo, "python", "vmaf_shrink.py"));
            Require(vmafPy.Contains("_drain_stderr", StringComparison.Ordinal), "vmaf_shrink.py must drain stderr asynchronously");

            // 1-click Cloud GPU regression checks: Colab URL lsjson parser, scope=drive, smart worker auto-launch
            Require(CloudGpuService.ParseColabNotebookUrlFromLsJson("[{\"Name\":\"lowbeam_cloud_worker.ipynb\",\"ID\":\"1TestDriveFileId99\"}]")
                == "https://colab.research.google.com/drive/1TestDriveFileId99",
                "ParseColabNotebookUrlFromLsJson failed to build Colab URL");
            Require(CloudGpuService.ParseColabNotebookUrlFromLsJson("[]") is null,
                "ParseColabNotebookUrlFromLsJson must return null for empty array");
            Require(qolCs.Contains("scope=drive", StringComparison.Ordinal) && !qolCs.Contains("scope=drive.file", StringComparison.Ordinal),
                "SettingsSetupRclone_Click must use scope=drive (not drive.file)");
            string cloudCs = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "CloudGpuService.cs"));
            Require(cloudCs.Contains("autoOpenedWorker", StringComparison.Ordinal),
                "CloudGpuService must auto-open the Colab worker notebook if no worker picks up the job");

            // UI controls contract for Phases 2-6
            string xaml = File.ReadAllText(Path.Combine(repo, "src", "Lowbeam.App", "MainWindow.xaml"));
            foreach (string xName in new[]
            {
                "TopBarInfoBtn", "ShortcutSheetOverlay", "SettingsTabGeneral", "SettingsTabEngines", "SettingsTabCloud",
                "SettingsClearCacheBtn", "ClipRemoveMiddleToggle", "ChaptersScenesButton", "DetectChaptersAiBtn",
                "VmafShrinkRunBtn", "EnhCloudHeavyModelCombo", "EnhCloudHeavyRunBtn",
                "PictureCloudGpuToggle", "PictureFaithDiffCloudBtn", "PictureBatchRunBtn", "PicturesFilmstrip",
                "VirtualizingStackPanel", "SelectionMode=\"Extended\"", "SettingsCloudGpuNotebookUrlBox_LostFocus"
            })
            {
                Require(xaml.Contains(xName, StringComparison.Ordinal), $"MainWindow.xaml missing Phase 2-6 contract: {xName}");
            }
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static string RunProcessChecked(string exe, string? workingDir, params string[] args)
    {
        System.Diagnostics.ProcessStartInfo psi = new()
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            psi.WorkingDirectory = workingDir;
        }
        foreach (string a in args) psi.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        Task<string> errTask = p.StandardError.ReadToEndAsync();
        string stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        string err = errTask.GetAwaiter().GetResult();
        Require(p.ExitCode == 0, $"{Path.GetFileName(exe)} exited {p.ExitCode}: {err.Trim()}");
        return stdout;
    }

    private static void RunFfmpegForTest(string ffmpegPath, params string[] args)
    {
        System.Diagnostics.ProcessStartInfo psi = new() { FileName = ffmpegPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string a in args) { psi.ArgumentList.Add(a); }
        using System.Diagnostics.Process? p = System.Diagnostics.Process.Start(psi);
        p?.StandardError.ReadToEnd();
        p?.WaitForExit();
    }
}
