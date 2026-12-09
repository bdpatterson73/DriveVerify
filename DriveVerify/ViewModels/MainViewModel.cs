using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DriveVerify.Helpers;
using DriveVerify.Models;
using DriveVerify.Services;

namespace DriveVerify.ViewModels;

public class MainViewModel : INotifyPropertyChanged
{
    private readonly DispatcherTimer _elapsedTimer;
    private readonly DispatcherTimer _heatmapTimer;
    private readonly Task _historyLoadTask;
    private DateTime _testStartTime;
    private string? _lastReportPath;
    private string? _lastTestFolderPath;
    private RegionStatus[]? _liveRegionMap;

    public MainViewModel()
    {
        RefreshDrivesCommand = new RelayCommand(RefreshDrives);
        StartTestCommand = new AsyncRelayCommand(RunTestAsync, () => SelectedDrive is not null && !IsRunning);
        CancelCommand = new RelayCommand(CancelTest, () => IsRunning);
        OpenReportCommand = new RelayCommand(OpenReport, () => _lastReportPath is not null);
        CleanUpCommand = new RelayCommand(CleanUpTestFiles, () => _lastTestFolderPath is not null && !IsRunning);
        ExportIssuesCommand = new RelayCommand(ExportIssues, () => LastResult?.Issues.Count > 0);
        CopyFailureOffsetsCommand = new RelayCommand(CopyFailureOffsets, () => LastResult?.Issues.Count > 0);
        ResumeVerificationCommand = new AsyncRelayCommand(ResumeVerificationAsync,
            () => !IsRunning && SelectedDrive is not null && _pendingManifest?.Stage == "Verifying");
        ClearHistoryCommand = new AsyncRelayCommand(ClearHistoryAsync,
            () => !StartTestCommand.IsRunning && !ResumeVerificationCommand.IsRunning);

        StartTestCommand.IsRunningChanged += (_, _) =>
        {
            IsRunning = StartTestCommand.IsRunning;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsNotRunning));
            OnPropertyChanged(nameof(WindowTitle));
            ResumeVerificationCommand.RaiseCanExecuteChanged();
            CleanUpCommand.RaiseCanExecuteChanged();
        };

        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _elapsedTimer.Tick += (_, _) =>
        {
            if (IsRunning)
            {
                ElapsedText = TimeFormatter.Format(DateTime.UtcNow - _testStartTime);
                OnPropertyChanged(nameof(WindowTitle));
            }
        };

        _heatmapTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(66) };
        _heatmapTimer.Tick += (_, _) =>
        {
            if (_liveRegionMap is { } map)
                RegionStatuses = (RegionStatus[])map.Clone();
        };

        SelectedTestMode = TestMode.FullCapacity;
        BlockSizeMB = 4;
        VerifyThreadCount = Math.Min(Environment.ProcessorCount, 8);
        StatusMessage = "Ready";

        RefreshDrives();
        _historyLoadTask = LoadHistoryAsync();
    }

    // ── Drive Selection ──
    public ObservableCollection<DriveItem> Drives { get; } = [];

    private DriveItem? _selectedDrive;
    public DriveItem? SelectedDrive
    {
        get => _selectedDrive;
        set
        {
            if (_selectedDrive != value)
            {
                _selectedDrive = value;
                RefreshSelectedDriveInfo();
                OnPropertyChanged();
                OnPropertyChanged(nameof(DriveInfoText));
                OnPropertyChanged(nameof(DriveWarning));
                UpdatePreflight();
                RefreshRecoveryManifest();
                StartTestCommand.RaiseCanExecuteChanged();
                ResumeVerificationCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private void RefreshSelectedDriveInfo()
    {
        if (_selectedDrive is not { } d || d.TotalSize > 0)
            return;

        // The drive reported 0 bytes when enumerated (not ready yet) — re-read now.
        try
        {
            var info = new DriveInfo(d.DriveLetter);
            d.VolumeLabel = info.VolumeLabel;
            d.FileSystem = info.DriveFormat;
            d.TotalSize = info.TotalSize;
            d.FreeSpace = info.AvailableFreeSpace;
            d.IsReady = true;
        }
        catch
        {
            // Still not ready; leave values as-is.
        }
    }

    public string DriveInfoText => SelectedDrive is { } d
        ? $"{d.FileSystem}  |  Total: {SizeFormatter.Format(d.TotalSize)}  |  Free: {SizeFormatter.Format(d.FreeSpace)}"
        : "No drive selected";

    public string DriveWarning => SelectedDrive is { IsRemovable: false }
        ? "⚠ This is a fixed (non-removable) drive. Use with caution."
        : string.Empty;

    public string PreflightText
    {
        get
        {
            if (SelectedDrive is not { } drive)
                return "Select a drive to see the target folder and estimated test time.";

            const double bytesPerGigabyte = 1024d * 1024 * 1024;
            long size = CustomTestSizeGB is double customSize && customSize > 0 &&
                        double.IsFinite(customSize) && customSize <= long.MaxValue / bytesPerGigabyte
                ? (long)(customSize * bytesPerGigabyte)
                : drive.FreeSpace;
            int blocks = TestPlan.ComputeTotalBlocks(size, BlockSizeMB * 1024 * 1024);
            int checkedBlocks = SelectedTestMode == TestMode.QuickSampling && blocks > 0
                ? Math.Max(10, Math.Min(blocks, (int)Math.Sqrt(blocks) * 4))
                : blocks;
            string coverage = SelectedTestMode == TestMode.QuickSampling && blocks > 0
                ? $"Quick sample checks {checkedBlocks:N0} of {blocks:N0} blocks ({(double)checkedBlocks / blocks:P1}); it does not prove the untested space."
                : $"Full test checks approximately {blocks:N0} blocks.";

            var previous = HistoryEntries.FirstOrDefault(item =>
                string.Equals(item.DriveLetter, drive.DriveLetter, StringComparison.OrdinalIgnoreCase) &&
                item.WriteSpeedBytesPerSec > 0 && item.ReadSpeedBytesPerSec > 0);
            long estimatedBytes = SelectedTestMode == TestMode.QuickSampling
                ? Math.Min(size, (long)checkedBlocks * BlockSizeMB * 1024 * 1024)
                : size;
            string estimate = previous is null || estimatedBytes <= 0
                ? "Duration estimate available after the first completed run on this drive."
                : $"Estimated time from the previous run: {TimeFormatter.Format(TimeSpan.FromSeconds(Math.Min(TimeSpan.MaxValue.TotalSeconds, estimatedBytes / previous.WriteSpeedBytesPerSec + estimatedBytes / previous.ReadSpeedBytesPerSec)))}.";

            string folder = Path.Combine(drive.DriveLetter + "\\", "FlashDriveTester_Test");
            return $"Target: {folder} | Up to {SizeFormatter.Format(size)} free space. {coverage} {estimate}";
        }
    }

    // ── Test Settings ──
    private TestMode _selectedTestMode;
    public TestMode SelectedTestMode
    {
        get => _selectedTestMode;
        set { _selectedTestMode = value; OnPropertyChanged(); UpdatePreflight(); }
    }

    public TestMode[] TestModes { get; } = [TestMode.FullCapacity, TestMode.QuickSampling];

    private int _blockSizeMB;
    public int BlockSizeMB
    {
        get => _blockSizeMB;
        set { _blockSizeMB = value; OnPropertyChanged(); UpdatePreflight(); }
    }

    private double? _customTestSizeGB;
    public double? CustomTestSizeGB
    {
        get => _customTestSizeGB;
        set { _customTestSizeGB = value; OnPropertyChanged(); UpdatePreflight(); }
    }

    private int _verifyThreadCount;
    public int VerifyThreadCount
    {
        get => _verifyThreadCount;
        set { _verifyThreadCount = value; OnPropertyChanged(); UpdatePreflight(); }
    }

    // ── Progress ──
    private double _progressPercent;
    public double ProgressPercent
    {
        get => _progressPercent;
        set { _progressPercent = value; OnPropertyChanged(); }
    }

    private string _phaseText = string.Empty;
    public string PhaseText
    {
        get => _phaseText;
        set
        {
            _phaseText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WindowTitle));
            OnPropertyChanged(nameof(PhaseColor));
            OnPropertyChanged(nameof(PhaseBrush));
        }
    }

    public Color PhaseColor => _phaseText switch
    {
        "Writing" => Color.FromRgb(0x00, 0xB0, 0xFF),
        "Verifying" => Color.FromRgb(0xFF, 0xB3, 0x00),
        _ => Color.FromRgb(0x39, 0xFF, 0x6A)
    };

    public Brush PhaseBrush => new SolidColorBrush(PhaseColor);

    private readonly List<double> _speedHistory = [];
    private DateTime _lastSpeedSampleUtc;
    private const int MaxSpeedSamples = 180;

    private double[] _speedSamples = [];
    public double[] SpeedSamples
    {
        get => _speedSamples;
        private set { _speedSamples = value; OnPropertyChanged(); }
    }

    private void AddSpeedSample(double bytesPerSec)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastSpeedSampleUtc).TotalMilliseconds < 250)
            return;
        _lastSpeedSampleUtc = now;

        _speedHistory.Add(bytesPerSec);
        if (_speedHistory.Count > MaxSpeedSamples)
            _speedHistory.RemoveAt(0);
        SpeedSamples = [.. _speedHistory];
    }

    private string _speedText = string.Empty;
    public string SpeedText
    {
        get => _speedText;
        set { _speedText = value; OnPropertyChanged(); }
    }

    private string _elapsedText = string.Empty;
    public string ElapsedText
    {
        get => _elapsedText;
        set { _elapsedText = value; OnPropertyChanged(); }
    }

    private string _etaText = string.Empty;
    public string EtaText
    {
        get => _etaText;
        set { _etaText = value; OnPropertyChanged(); }
    }

    private string _blockProgressText = string.Empty;
    public string BlockProgressText
    {
        get => _blockProgressText;
        set { _blockProgressText = value; OnPropertyChanged(); }
    }

    // ── State ──
    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set { _isRunning = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsNotRunning)); }
    }

    public bool IsNotRunning => !IsRunning;

    private string _statusMessage = string.Empty;
    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    // ── Verdict ──
    private string _verdictText = string.Empty;
    public string VerdictText
    {
        get => _verdictText;
        set { _verdictText = value; OnPropertyChanged(); }
    }

    private Brush _verdictBrush = Brushes.Transparent;
    public Brush VerdictBrush
    {
        get => _verdictBrush;
        set { _verdictBrush = value; OnPropertyChanged(); }
    }

    private Brush _verdictForeground = Brushes.White;
    public Brush VerdictForeground
    {
        get => _verdictForeground;
        set { _verdictForeground = value; OnPropertyChanged(); }
    }

    private Visibility _verdictVisibility = Visibility.Collapsed;
    public Visibility VerdictVisibility
    {
        get => _verdictVisibility;
        set { _verdictVisibility = value; OnPropertyChanged(); }
    }

    // ── Log and history ──
    public ObservableCollection<string> LogEntries { get; } = [];
    public ObservableCollection<TestResult> HistoryEntries { get; } = [];

    private TestResult? _selectedHistoryEntry;
    public TestResult? SelectedHistoryEntry
    {
        get => _selectedHistoryEntry;
        set
        {
            _selectedHistoryEntry = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HistoryComparisonText));
        }
    }

    public string HistoryComparisonText
    {
        get
        {
            if (HistoryEntries.Count < 2)
                return "Complete another test to compare read/write speeds and coverage across runs.";

            var latest = HistoryEntries.First();
            var selected = SelectedHistoryEntry;
            if (selected is null || selected.SessionId == latest.SessionId)
                selected = HistoryEntries.Skip(1).FirstOrDefault();
            if (selected is null)
                return string.Empty;

            double readChange = selected.ReadSpeedBytesPerSec > 0
                ? (latest.ReadSpeedBytesPerSec / selected.ReadSpeedBytesPerSec - 1) * 100 : 0;
            double writeChange = selected.WriteSpeedBytesPerSec > 0
                ? (latest.WriteSpeedBytesPerSec / selected.WriteSpeedBytesPerSec - 1) * 100 : 0;
            string goodBytesLabel = latest.Mode == TestMode.QuickSampling || selected.Mode == TestMode.QuickSampling
                ? "good verified/sampled data"
                : "verified-good data";
            return $"Latest {latest.DriveLetter} vs {selected.DriveLetter} ({selected.DateUtc.ToLocalTime():g}): read {readChange:+0.0;-0.0;0}% / write {writeChange:+0.0;-0.0;0}%; {goodBytesLabel} {SizeFormatter.Format(latest.VerifiedGoodBytes)} vs {SizeFormatter.Format(selected.VerifiedGoodBytes)}; issues {latest.Issues.Count} vs {selected.Issues.Count}; coverage {latest.VerifiedBlocks:N0}/{latest.TotalBlocks:N0} vs {selected.VerifiedBlocks:N0}/{selected.TotalBlocks:N0} blocks.";
        }
    }

    private InterruptedTestManifest? _pendingManifest;
    public string RecoveryStatusText { get; private set; } = "";

    // ── Heatmap ──
    private RegionStatus[]? _regionStatuses;
    public RegionStatus[]? RegionStatuses
    {
        get => _regionStatuses;
        set { _regionStatuses = value; OnPropertyChanged(); }
    }

    // ── Last Result ──
    private TestResult? _lastResult;
    public TestResult? LastResult
    {
        get => _lastResult;
        set
        {
            _lastResult = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HistoryComparisonText));
            ExportIssuesCommand?.RaiseCanExecuteChanged();
            CopyFailureOffsetsCommand?.RaiseCanExecuteChanged();
        }
    }

    public string WindowTitle
    {
        get
        {
            if (IsRunning && !string.IsNullOrEmpty(PhaseText))
                return $"FlashDriveTester — {PhaseText} {ProgressPercent:F0}%";
            return "FlashDriveTester";
        }
    }

    public bool CanCleanUp => _lastTestFolderPath is not null && !IsRunning;

    // ── Commands ──
    public RelayCommand RefreshDrivesCommand { get; }
    public AsyncRelayCommand StartTestCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand OpenReportCommand { get; }
    public RelayCommand CleanUpCommand { get; }
    public RelayCommand ExportIssuesCommand { get; }
    public RelayCommand CopyFailureOffsetsCommand { get; }
    public AsyncRelayCommand ResumeVerificationCommand { get; }
    public AsyncRelayCommand ClearHistoryCommand { get; }

    // ── Command Implementations ──

    private void RefreshDrives()
    {
        Drives.Clear();
        foreach (var drive in DriveDetectionService.GetDrives(includeFixed: true))
            Drives.Add(drive);

        StatusMessage = $"Found {Drives.Count} drive(s)";
        Log("Drives refreshed");
        UpdatePreflight();
    }

    private void UpdatePreflight() => OnPropertyChanged(nameof(PreflightText));

    private async Task LoadHistoryAsync()
    {
        try
        {
            var savedResults = await TestRunHistoryService.LoadAsync();
            foreach (var savedResult in savedResults.OrderByDescending(item => item.DateUtc))
                HistoryEntries.Add(savedResult);
            SelectedHistoryEntry = HistoryEntries.FirstOrDefault();
            OnPropertyChanged(nameof(HistoryComparisonText));
            UpdatePreflight();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"Could not load local test history: {ex.Message}");
            StatusMessage = "Test history could not be loaded";
        }
    }

    private async Task ClearHistoryAsync(CancellationToken ct)
    {
        await _historyLoadTask;
        ct.ThrowIfCancellationRequested();
        if (StartTestCommand.IsRunning || ResumeVerificationCommand.IsRunning)
            return;

        var confirmation = MessageBox.Show(
            "Permanently clear all saved test history?\n\n" +
            "Saved reports, logs, test data, and recovery information will not be deleted. " +
            "Future tests will start a new history.",
            "Clear Test History", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirmation != MessageBoxResult.Yes)
            return;

        try
        {
            TestRunHistoryService.Clear();
            HistoryEntries.Clear();
            SelectedHistoryEntry = null;
            OnPropertyChanged(nameof(HistoryComparisonText));
            UpdatePreflight();
            StatusMessage = "Test history cleared";
            Log(StatusMessage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not clear test history: {ex.Message}");
            MessageBox.Show($"Could not clear test history:\n{ex.Message}",
                "Clear Test History", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task SaveHistoryEntryAsync(TestResult result)
    {
        for (int i = HistoryEntries.Count - 1; i >= 0; i--)
        {
            if (HistoryEntries[i].SessionId == result.SessionId)
                HistoryEntries.RemoveAt(i);
        }
        HistoryEntries.Insert(0, result);
        while (HistoryEntries.Count > 50)
            HistoryEntries.RemoveAt(HistoryEntries.Count - 1);
        SelectedHistoryEntry = result;
        OnPropertyChanged(nameof(HistoryComparisonText));
        UpdatePreflight();

        try
        {
            await TestRunHistoryService.SaveAsync(HistoryEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not save local test history: {ex.Message}");
            StatusMessage = "Test completed, but history could not be saved";
        }
    }

    private void RefreshRecoveryManifest()
    {
        _pendingManifest = null;
        _lastTestFolderPath = null;
        RecoveryStatusText = string.Empty;
        if (SelectedDrive is not { } drive)
        {
            OnPropertyChanged(nameof(RecoveryStatusText));
            CleanUpCommand.RaiseCanExecuteChanged();
            ResumeVerificationCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CanCleanUp));
            return;
        }

        string folderPath = Path.Combine(drive.DriveLetter + "\\", "FlashDriveTester_Test");
        string manifestPath = InterruptedTestService.GetManifestPath(folderPath);
        if (!File.Exists(manifestPath))
        {
            try
            {
                if (Directory.Exists(folderPath) &&
                    (File.GetAttributes(folderPath) & FileAttributes.ReparsePoint) == 0 &&
                    Directory.GetFiles(folderPath, "testdata_*.dat").Length > 0)
                {
                    _lastTestFolderPath = folderPath;
                    RecoveryStatusText = "DriveVerify test files were found without recovery details; they can be cleaned up or replaced by a new run.";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecoveryStatusText = $"Could not inspect the test folder: {ex.Message}";
                Log(RecoveryStatusText);
            }

            OnPropertyChanged(nameof(RecoveryStatusText));
            CleanUpCommand.RaiseCanExecuteChanged();
            ResumeVerificationCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CanCleanUp));
            return;
        }

        _lastTestFolderPath = folderPath;
        try
        {
            var manifest = JsonSerializer.Deserialize<InterruptedTestManifest>(File.ReadAllText(manifestPath));
            if (manifest is null || !IsManifestForDrive(manifest, drive))
            {
                _lastTestFolderPath = folderPath;
                RecoveryStatusText = "The recovery manifest does not match this drive's expected test folder or settings; only DriveVerify test files can be cleaned up.";
            }
            else
            {
                _pendingManifest = manifest;
                _lastTestFolderPath = folderPath;
                RecoveryStatusText = manifest.Stage == "Verifying"
                ? $"Interrupted verification found ({manifest.Mode}, started {manifest.StartedUtc.ToLocalTime():g}). Resume to verify existing data without rewriting."
                : "An interrupted write was found. It cannot safely resume; rerun the test or clean up its partial files.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            RecoveryStatusText = $"Could not read interrupted test details: {ex.Message}";
            Log(RecoveryStatusText);
        }

        OnPropertyChanged(nameof(RecoveryStatusText));
        CleanUpCommand.RaiseCanExecuteChanged();
        ResumeVerificationCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanCleanUp));
    }

    private static bool IsManifestForDrive(InterruptedTestManifest manifest, DriveItem drive)
    {
        if (!string.Equals(manifest.DriveLetter, drive.DriveLetter, StringComparison.OrdinalIgnoreCase) ||
            manifest.SessionId == Guid.Empty || !Enum.IsDefined(manifest.Mode) ||
            manifest.TestSizeBytes <= TestBlockHeader.SerializedSize || manifest.TestSizeBytes > drive.TotalSize ||
            manifest.TotalBytesWritten < 0 || manifest.BlocksWritten < 0 ||
            !double.IsFinite(manifest.WriteSpeedBytesPerSec) ||
            manifest.WriteSpeedBytesPerSec < 0 || manifest.WriteSpeedBytesPerSec > long.MaxValue ||
            manifest.WriteElapsedTicks < 0 || manifest.WriteElapsedTicks > TimeSpan.FromDays(3650).Ticks ||
            manifest.BlockSizeBytes is < 1024 * 1024 or > 128 * 1024 * 1024 ||
            manifest.VerifyThreadCount is < 1 or > 16 ||
            manifest.Stage is not ("Writing" or "Verifying"))
            return false;

        try
        {
            string expectedFolder = Path.GetFullPath(Path.Combine(drive.DriveLetter + "\\", "FlashDriveTester_Test"));
            long blockCount = manifest.TestSizeBytes / manifest.BlockSizeBytes +
                                  (manifest.TestSizeBytes % manifest.BlockSizeBytes > TestBlockHeader.SerializedSize ? 1 : 0);
                int maximumWrittenBlocks = (int)Math.Min(blockCount, int.MaxValue);
                if (manifest.Mode == TestMode.QuickSampling)
                    maximumWrittenBlocks = Math.Max(10, Math.Min(maximumWrittenBlocks, (int)Math.Sqrt(maximumWrittenBlocks) * 4));
                if (blockCount is <= 0 or > int.MaxValue || manifest.BlocksWritten > maximumWrittenBlocks ||
                !string.Equals(expectedFolder, Path.GetFullPath(manifest.TestFolderPath), StringComparison.OrdinalIgnoreCase))
                return false;

            return !Directory.Exists(expectedFolder) ||
                   (File.GetAttributes(expectedFolder) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void DeleteOwnedTestFiles(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return;
        if ((File.GetAttributes(folderPath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The test folder became a junction or symbolic link; cleanup was stopped.");

        foreach (string filePath in Directory.GetFiles(folderPath, "testdata_*.dat"))
            File.Delete(filePath);

        string manifestPath = InterruptedTestService.GetManifestPath(folderPath);
        if (File.Exists(manifestPath))
            File.Delete(manifestPath);
        if (File.Exists(manifestPath + ".tmp"))
            File.Delete(manifestPath + ".tmp");

        if (!Directory.EnumerateFileSystemEntries(folderPath).Any())
            Directory.Delete(folderPath);
    }

    private void ExportIssues()
    {
        if (LastResult is not { Issues.Count: > 0 } testResult)
            return;

        var dialog = new SaveFileDialog
        {
            Title = "Export verification issues",
            FileName = $"DriveVerify_Issues_{testResult.DateUtc:yyyyMMdd_HHmmss}.csv",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            DefaultExt = ".csv",
            AddExtension = true
        };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var lines = new List<string> { "SessionId,Drive,Mode,Block,OffsetBytes,IssueKind,Detail" };
            lines.AddRange(testResult.Issues.Select(issue => string.Join(",",
                Csv(testResult.SessionId.ToString()), Csv(testResult.DriveLetter), Csv(testResult.Mode.ToString()),
                issue.BlockIndex.ToString(), issue.AbsoluteOffset.ToString(), Csv(issue.IssueKind.ToString()), Csv(issue.Detail))));
            File.WriteAllLines(dialog.FileName, lines);
            StatusMessage = $"Issues exported to {dialog.FileName}";
            Log(StatusMessage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Issue export failed: {ex.Message}";
            Log(StatusMessage);
        }
    }

    private void CopyFailureOffsets()
    {
        if (LastResult is not { Issues.Count: > 0 } testResult)
            return;

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, testResult.Issues.Select(issue =>
                issue.AbsoluteOffset >= 0
                    ? $"Block {issue.BlockIndex}: {issue.AbsoluteOffset} bytes ({SizeFormatter.Format(issue.AbsoluteOffset)})"
                    : $"{issue.IssueKind}: {issue.Detail}")));
            StatusMessage = "Failure offsets copied to clipboard";
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            StatusMessage = $"Could not copy failure offsets: {ex.Message}";
            Log(StatusMessage);
        }
    }

    public void ShowBadRegionDetails(int regionIndex)
    {
        if (LastResult is not { } result || regionIndex < 0 || regionIndex >= result.TotalBlocks)
            return;

        long offset = (long)regionIndex * result.BlockSizeBytes;
        var matchingIssues = result.Issues.Where(issue => issue.BlockIndex == regionIndex).ToArray();
        string details = matchingIssues.Length > 0
            ? string.Join(Environment.NewLine, matchingIssues.Select(issue => $"{issue.IssueKind}: {issue.Detail}"))
            : "The region failed verification; no detailed issue was recorded.";
        MessageBox.Show($"Block {regionIndex + 1} failed.\nOffset: {offset:N0} bytes ({SizeFormatter.Format(offset)})\n\n{details}",
            "Failed Region Details", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static string Csv(string value) => $"\"{value.Replace("\"", "\"\"")}\"";

    private async Task RunTestAsync(CancellationToken ct)
    {
        if (SelectedDrive is not { } selectedDrive) return;

        if (BlockSizeMB is < 1 or > 128 || VerifyThreadCount is < 1 or > 16 ||
            (CustomTestSizeGB.HasValue && (!double.IsFinite(CustomTestSizeGB.Value) || CustomTestSizeGB.Value <= 0 ||
                CustomTestSizeGB.Value > long.MaxValue / (1024d * 1024 * 1024))))
        {
            MessageBox.Show("Block size must be 1–128 MB, verify threads 1–16, and custom test size must be positive.",
                "Invalid Test Settings", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        long freshFreeSpace;
        try
        {
            freshFreeSpace = new DriveInfo(selectedDrive.DriveLetter).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"Cannot read free space for {selectedDrive.DriveLetter}:\n{ex.Message}",
                "Drive Unavailable", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        long testSizeBytes = CustomTestSizeGB.HasValue
            ? (long)(CustomTestSizeGB.Value * 1024 * 1024 * 1024)
            : freshFreeSpace;
        if (testSizeBytes <= TestBlockHeader.SerializedSize || testSizeBytes > freshFreeSpace)
        {
            MessageBox.Show($"Requested test size must be larger than one block header and no greater than available space.\nFree: {SizeFormatter.Format(freshFreeSpace)}\nRequested: {SizeFormatter.Format(testSizeBytes)}",
                "Insufficient Free Space", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string testFolderPath = Path.Combine(selectedDrive.DriveLetter + "\\", "FlashDriveTester_Test");
        try
        {
            if (Directory.Exists(testFolderPath) &&
                (File.GetAttributes(testFolderPath) & FileAttributes.ReparsePoint) != 0)
            {
                MessageBox.Show("The test folder is a junction or symbolic link. Choose a different drive or remove the link before testing.",
                    "Unsafe Test Folder", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"Cannot safely inspect the test folder:\n{ex.Message}",
                "Drive Unavailable", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        int estimatedBlocks = TestPlan.ComputeTotalBlocks(testSizeBytes, BlockSizeMB * 1024 * 1024);
        int estimatedTestedBlocks = SelectedTestMode == TestMode.QuickSampling && estimatedBlocks > 0
            ? Math.Max(10, Math.Min(estimatedBlocks, (int)Math.Sqrt(estimatedBlocks) * 4))
            : estimatedBlocks;
        string coverageWarning = SelectedTestMode == TestMode.QuickSampling
            ? $"\nQuick sampling checks {estimatedTestedBlocks:N0} of {estimatedBlocks:N0} blocks only. Untested areas are not verified."
            : "";
        var result = MessageBox.Show(
            $"This test will write up to {SizeFormatter.Format(testSizeBytes)} to:\n{testFolderPath}\n\n" +
            $"Mode: {SelectedTestMode}; block size: {BlockSizeMB} MB; available space: {SizeFormatter.Format(freshFreeSpace)}.\n" +
            "The test creates temporary files and may use most or all of the selected free space. Existing testdata_*.dat files will be overwritten; after the test, only DriveVerify test files and recovery metadata are removed. Other files in that folder are kept." +
            coverageWarning + "\n\nContinue?",
            "Confirm Drive Test", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        ResetTestState();

        var plan = new TestPlan
        {
            SessionId = Guid.NewGuid(),
            TargetDrive = selectedDrive,
            Mode = SelectedTestMode,
            TestSizeBytes = testSizeBytes,
            BlockSizeBytes = BlockSizeMB * 1024 * 1024,
            VerifyThreadCount = VerifyThreadCount,
            TestFolderPath = testFolderPath
        };
        var manifest = new InterruptedTestManifest
        {
            SessionId = plan.SessionId,
            DriveLetter = selectedDrive.DriveLetter,
            VolumeLabel = selectedDrive.VolumeLabel,
            FileSystem = selectedDrive.FileSystem,
            TotalSize = selectedDrive.TotalSize,
            IsRemovable = selectedDrive.IsRemovable,
            Mode = plan.Mode,
            TestSizeBytes = plan.TestSizeBytes,
            BlockSizeBytes = plan.BlockSizeBytes,
            VerifyThreadCount = plan.VerifyThreadCount,
            TestFolderPath = plan.TestFolderPath,
            Stage = "Writing",
            StartedUtc = DateTime.UtcNow
        };

        _lastTestFolderPath = testFolderPath;
        _pendingManifest = manifest;
        RecoveryStatusText = string.Empty;
        OnPropertyChanged(nameof(RecoveryStatusText));

        int totalBlocks = plan.ComputeTotalBlocks();
        _liveRegionMap = new RegionStatus[totalBlocks];
        Array.Fill(_liveRegionMap, RegionStatus.Untested);
        RegionStatuses = (RegionStatus[])_liveRegionMap.Clone();

        _testStartTime = DateTime.UtcNow;
        _elapsedTimer.Start();
        _heatmapTimer.Start();

        Log($"Test started: {SelectedDrive.DisplayName}");
        Log($"Mode: {plan.Mode}, Block size: {SizeFormatter.Format(plan.BlockSizeBytes)}, Test size: {SizeFormatter.Format(plan.TestSizeBytes)}");
        Log(plan.Mode == TestMode.QuickSampling
            ? $"Quick sampling: {plan.ComputeBlocksToWrite():N0} of {totalBlocks:N0} blocks will be checked; untested areas are not verified."
            : $"Full capacity: {totalBlocks:N0} blocks planned.");
        Log($"Session: {plan.SessionId}");

        WritePhaseResult? writeResult = null;
        VerifyPhaseResult? verifyResult = null;
        long partialBytesVerified = 0;
        bool verificationStarted = false;
        Verdict verdict = Verdict.Cancelled;

        try
        {
            await InterruptedTestService.SaveAsync(manifest, ct);

            // ── Write Phase ──
            PhaseText = "Writing";
            StatusMessage = "Writing test data...";
            Log("=== Write Phase Started ===");

            var writeProgress = new Progress<WriteProgress>(p =>
            {
                double pct = p.TotalBytes > 0 ? (double)p.BytesWritten / p.TotalBytes * 100 : 0;
                ProgressPercent = pct;
                SpeedText = $"{SizeFormatter.Format((long)p.SpeedBytesPerSec)}/s";
                ElapsedText = TimeFormatter.Format(p.Elapsed);
                EtaText = TimeFormatter.Format(p.EstimatedRemaining);
                BlockProgressText = $"Block {p.BlockIndex + 1}/{totalBlocks}";
                AddSpeedSample(p.SpeedBytesPerSec);
            });

            var writer = new FileTestWriterService();
            writeResult = await Task.Run(() => writer.WriteAsync(plan, writeProgress, ct, _liveRegionMap));

            Log($"=== Write Phase Complete: {SizeFormatter.Format(writeResult.TotalBytesWritten)} in {TimeFormatter.Format(writeResult.ElapsedTime)} ({SizeFormatter.Format((long)writeResult.AverageSpeedBytesPerSec)}/s) ===");
            if (plan.Mode == TestMode.FullCapacity && writeResult.BlockCount < plan.ComputeBlocksToWrite() && writeResult.Exceptions.Count == 0)
                Log($"Storage capacity reached after {writeResult.BlockCount:N0} blocks; the remaining space could not fit another complete test header and payload.");
            manifest.Stage = "Verifying";
            manifest.TotalBytesWritten = writeResult.TotalBytesWritten;
            manifest.BlocksWritten = writeResult.BlockCount;
            manifest.WriteSpeedBytesPerSec = writeResult.AverageSpeedBytesPerSec;
            manifest.WriteElapsedTicks = writeResult.ElapsedTime.Ticks;
            _pendingManifest = manifest;
            await InterruptedTestService.SaveAsync(manifest, ct);

            if (writeResult.Exceptions.Count > 0)
            {
                foreach (var ex in writeResult.Exceptions)
                    Log($"Write error: {ex.Message}");
            }

            ct.ThrowIfCancellationRequested();

            // ── Verify Phase ──
            PhaseText = "Verifying";
            StatusMessage = "Verifying test data...";
            ProgressPercent = 0;
            _speedHistory.Clear();
            SpeedSamples = [];
            Log("=== Verify Phase Started ===");

            var verifyProgress = new Progress<VerifyProgress>(p =>
            {
                partialBytesVerified = p.BytesVerified;
                double pct = p.TotalBytes > 0 ? (double)p.BytesVerified / p.TotalBytes * 100 : 0;
                ProgressPercent = pct;
                SpeedText = $"{SizeFormatter.Format((long)p.SpeedBytesPerSec)}/s";
                ElapsedText = TimeFormatter.Format(p.Elapsed);
                EtaText = TimeFormatter.Format(p.EstimatedRemaining);
                BlockProgressText = $"Block {p.BlockIndex + 1}/{totalBlocks} ({p.IssueCount} issues)";
                AddSpeedSample(p.SpeedBytesPerSec);

                if (p.RegionFailed)
                    Log($"Issue found in block {p.BlockIndex + 1}/{totalBlocks} — {p.IssueCount} issues total");
            });

            Array.Fill(_liveRegionMap, RegionStatus.Untested);
            RegionStatuses = (RegionStatus[])_liveRegionMap.Clone();
            verificationStarted = true;
            var verifier = new FileTestVerifierService();
            verifyResult = await Task.Run(() => verifier.VerifyAsync(plan, verifyProgress, ct, _liveRegionMap));

            Log($"=== Verify Phase Complete: {SizeFormatter.Format(verifyResult.TotalBytesVerified)} in {TimeFormatter.Format(verifyResult.ElapsedTime)} ({SizeFormatter.Format((long)verifyResult.AverageSpeedBytesPerSec)}/s) ===");

            _liveRegionMap = verifyResult.RegionMap;
            RegionStatuses = (RegionStatus[])verifyResult.RegionMap.Clone();

            // Full-capacity testing ends when the remaining space cannot hold another block.
            // Quick sampling must still complete every planned sample.
            int expectedBlocks = plan.Mode == TestMode.QuickSampling
                ? plan.ComputeBlocksToWrite()
                : writeResult.BlockCount;
            verdict = DetermineVerdict(verifyResult, expectedBlocks, writeResult.Exceptions);
        }
        catch (OperationCanceledException)
        {
            verdict = Verdict.Cancelled;
            Log("Test cancelled by user.");
        }
        catch (UnauthorizedAccessException ex)
        {
            verdict = Verdict.Cancelled;
            Log($"Access denied: {ex.Message}");
            MessageBox.Show(
                $"Access denied:\n{ex.Message}\n\nTry running as administrator or check write protection.",
                "FlashDriveTester",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch (IOException ex)
        {
            verdict = Verdict.Cancelled;
            Log($"IO Error: {ex.Message}");
            MessageBox.Show(
                $"An IO error occurred:\n{ex.Message}\n\nThe drive may have been removed.",
                "FlashDriveTester",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _elapsedTimer.Stop();
            _heatmapTimer.Stop();
            if (_liveRegionMap is { } finalMap)
                RegionStatuses = (RegionStatus[])finalMap.Clone();
        }

        // Build TestResult
        var testResult = BuildTestResult(plan, writeResult, verifyResult, verdict,
            verificationStarted ? _liveRegionMap : null, partialBytesVerified);
        LastResult = testResult;
        ExportIssuesCommand.RaiseCanExecuteChanged();
        CopyFailureOffsetsCommand.RaiseCanExecuteChanged();
        await SaveHistoryEntryAsync(testResult);

        // Show verdict
        SetVerdict(verdict);
        ProgressPercent = 100;
        PhaseText = verdict.ToString();
        StatusMessage = $"Test complete — {verdict}";

        Log($"Verdict: {verdict}");
        if (verifyResult?.Issues.Count > 0)
        {
            Log($"Total issues: {verifyResult.Issues.Count}");
            if (verifyResult.FirstFailureOffset.HasValue)
                Log($"First failure at offset: {SizeFormatter.Format(verifyResult.FirstFailureOffset.Value)}");
        }

        await SaveReportAsync(plan, testResult);

        // Keep interrupted test files and their manifest so verification can be resumed.
        try
        {
            if (verdict != Verdict.Cancelled && _lastTestFolderPath is not null && Directory.Exists(_lastTestFolderPath))
            {
                await Task.Run(() => DeleteOwnedTestFiles(_lastTestFolderPath));
                Log($"DriveVerify test files cleaned up: {_lastTestFolderPath}");
                _lastTestFolderPath = null;
                _pendingManifest = null;
                RecoveryStatusText = string.Empty;
                OnPropertyChanged(nameof(RecoveryStatusText));
            }
            else if (verdict == Verdict.Cancelled && _pendingManifest is { } interrupted)
            {
                RefreshRecoveryManifest();
                Log(interrupted.Stage == "Verifying"
                    ? "Interrupted verification data retained; use Resume Verification to continue."
                    : "Partial write data retained; this run cannot resume verification and should be rerun or cleaned up.");
            }
        }
        catch (Exception ex)
        {
            Log($"Auto cleanup failed: {ex.Message} — use the Clean Up button to retry.");
        }

        // Update cleanup button state
        CleanUpCommand.RaiseCanExecuteChanged();
        ResumeVerificationCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanCleanUp));
    }

    private async Task ResumeVerificationAsync(CancellationToken ct)
    {
        if (_pendingManifest is not { Stage: "Verifying" } manifest || SelectedDrive is not { } drive)
            return;
        if (!IsManifestForDrive(manifest, drive) || !Directory.Exists(manifest.TestFolderPath))
        {
            MessageBox.Show("The saved test files are unavailable on the selected drive.", "Resume Verification",
                MessageBoxButton.OK, MessageBoxImage.Error);
            RefreshRecoveryManifest();
            return;
        }

        ResetTestState();
        _lastTestFolderPath = manifest.TestFolderPath;
        var plan = new TestPlan
        {
            SessionId = manifest.SessionId,
            TargetDrive = drive,
            Mode = manifest.Mode,
            TestSizeBytes = manifest.TestSizeBytes,
            BlockSizeBytes = manifest.BlockSizeBytes,
            VerifyThreadCount = manifest.VerifyThreadCount,
            TestFolderPath = manifest.TestFolderPath
        };
        int totalBlocks = plan.ComputeTotalBlocks();
        _liveRegionMap = new RegionStatus[totalBlocks];
        Array.Fill(_liveRegionMap, RegionStatus.Untested);
        RegionStatuses = (RegionStatus[])_liveRegionMap.Clone();
        _testStartTime = DateTime.UtcNow;
        _elapsedTimer.Start();
        _heatmapTimer.Start();
        PhaseText = "Verifying";
        StatusMessage = "Resuming verification of retained test data...";
        Log($"Resuming verification for session {plan.SessionId}; no data will be written.");

        VerifyPhaseResult? verifyResult = null;
        long partialBytesVerified = 0;
        Verdict verdict = Verdict.Cancelled;
        try
        {
            var verifyProgress = new Progress<VerifyProgress>(p =>
            {
                partialBytesVerified = p.BytesVerified;
                ProgressPercent = p.TotalBytes > 0 ? (double)p.BytesVerified / p.TotalBytes * 100 : 0;
                SpeedText = $"{SizeFormatter.Format((long)p.SpeedBytesPerSec)}/s";
                ElapsedText = TimeFormatter.Format(p.Elapsed);
                EtaText = TimeFormatter.Format(p.EstimatedRemaining);
                BlockProgressText = $"Block {p.BlockIndex + 1}/{totalBlocks} ({p.IssueCount} issues)";
                AddSpeedSample(p.SpeedBytesPerSec);
            });
            verifyResult = await Task.Run(() => new FileTestVerifierService()
                .VerifyAsync(plan, verifyProgress, ct, _liveRegionMap));
            _liveRegionMap = verifyResult.RegionMap;
            RegionStatuses = (RegionStatus[])verifyResult.RegionMap.Clone();
            int expectedBlocks = plan.Mode == TestMode.QuickSampling
                ? plan.ComputeBlocksToWrite()
                : manifest.BlocksWritten;
            verdict = DetermineVerdict(verifyResult, expectedBlocks);
            Log($"Resumed verification complete: {verifyResult.Issues.Count} issue(s).");
        }
        catch (OperationCanceledException)
        {
            Log("Resumed verification cancelled; retained data can be resumed again.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Resumed verification failed: {ex.Message}");
            MessageBox.Show($"Could not resume verification:\n{ex.Message}", "Resume Verification",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _elapsedTimer.Stop();
            _heatmapTimer.Stop();
        }

        var resumedWriteResult = new WritePhaseResult
        {
            TotalBytesWritten = manifest.TotalBytesWritten,
            BlockCount = manifest.BlocksWritten,
            AverageSpeedBytesPerSec = manifest.WriteSpeedBytesPerSec,
            ElapsedTime = TimeSpan.FromTicks(manifest.WriteElapsedTicks)
        };
        var testResult = BuildTestResult(plan, resumedWriteResult, verifyResult, verdict, _liveRegionMap, partialBytesVerified);
        LastResult = testResult;
        SetVerdict(verdict);
        PhaseText = verdict.ToString();
        StatusMessage = $"Verification complete — {verdict}";
        ExportIssuesCommand.RaiseCanExecuteChanged();
        CopyFailureOffsetsCommand.RaiseCanExecuteChanged();
        await SaveHistoryEntryAsync(testResult);
        await SaveReportAsync(plan, testResult);

        if (verdict != Verdict.Cancelled)
        {
            try
            {
                DeleteOwnedTestFiles(manifest.TestFolderPath);
                _lastTestFolderPath = null;
                _pendingManifest = null;
                RecoveryStatusText = string.Empty;
                OnPropertyChanged(nameof(RecoveryStatusText));
                Log("Retained test files cleaned up after resumed verification.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"Could not clean up retained test files: {ex.Message}");
            }
        }
        else
        {
            RefreshRecoveryManifest();
        }

        CleanUpCommand.RaiseCanExecuteChanged();
        ResumeVerificationCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanCleanUp));
    }

    private void CancelTest()
    {
        StartTestCommand.Cancel();
        Log("Cancellation requested...");
    }

    private void OpenReport()
    {
        if (_lastReportPath is not null)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_lastReportPath)
                {
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }

    private void CleanUpTestFiles()
    {
        if (_lastTestFolderPath is null) return;

        var result = MessageBox.Show(
            $"This will delete DriveVerify test data and recovery metadata in:\n{_lastTestFolderPath}\n\n" +
            "Other files in that folder, saved reports, and local history are kept.\n\n" +
            "Continue?",
            "Clean Up Test Files",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return;

        try
        {
            if (Directory.Exists(_lastTestFolderPath))
            {
                DeleteOwnedTestFiles(_lastTestFolderPath);
                Log($"DriveVerify test files deleted: {_lastTestFolderPath}");
                StatusMessage = "DriveVerify test files cleaned up";
                MessageBox.Show(
                    "DriveVerify test files and recovery metadata have been deleted. Other folder contents were kept.",
                    "Clean Up Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);

                // Reset state
                _lastTestFolderPath = null;
                _pendingManifest = null;
                RecoveryStatusText = string.Empty;
                OnPropertyChanged(nameof(RecoveryStatusText));
                ResumeVerificationCommand.RaiseCanExecuteChanged();
                CleanUpCommand.RaiseCanExecuteChanged();
                OpenReportCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(CanCleanUp));
            }
            else
            {
                Log($"Test folder not found: {_lastTestFolderPath}");
                MessageBox.Show(
                    "Test folder not found. It may have already been deleted.",
                    "Clean Up",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                _lastTestFolderPath = null;
                _pendingManifest = null;
                RecoveryStatusText = string.Empty;
                OnPropertyChanged(nameof(RecoveryStatusText));
                ResumeVerificationCommand.RaiseCanExecuteChanged();
                CleanUpCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(CanCleanUp));
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            Log($"Access denied during cleanup: {ex.Message}");
            MessageBox.Show(
                $"Access denied:\n{ex.Message}\n\nTry running as administrator.",
                "Clean Up Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch (IOException ex)
        {
            Log($"IO error during cleanup: {ex.Message}");
            MessageBox.Show(
                $"An error occurred:\n{ex.Message}\n\nThe drive may be in use or disconnected.",
                "Clean Up Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            Log($"Unexpected error during cleanup: {ex.Message}");
            MessageBox.Show(
                $"An unexpected error occurred:\n{ex.Message}",
                "Clean Up Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    // ── Helpers ──

    private void ResetTestState()
    {
        // Clear log and verdict
        LogEntries.Clear();
        VerdictVisibility = Visibility.Collapsed;
        VerdictText = string.Empty;
        VerdictBrush = Brushes.Transparent;
        VerdictForeground = Brushes.White;

        // Reset progress and status
        ProgressPercent = 0;
        PhaseText = string.Empty;
        SpeedText = string.Empty;
        ElapsedText = string.Empty;
        EtaText = string.Empty;
        BlockProgressText = string.Empty;
        StatusMessage = "Ready";

        // Clear heatmap
        RegionStatuses = null;

        // Clear speed graph
        _speedHistory.Clear();
        SpeedSamples = [];

        // Clear last result
        LastResult = null;

        // Clear report and test folder references
        _lastReportPath = null;
        _lastTestFolderPath = null;

        // Update command states
        OpenReportCommand.RaiseCanExecuteChanged();
        CleanUpCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanCleanUp));
        OnPropertyChanged(nameof(WindowTitle));
    }

    private void Log(string message)
    {
        string entry = $"{DateTime.UtcNow:HH:mm:ss}  {message}";
        if (Application.Current?.Dispatcher.CheckAccess() == true)
            LogEntries.Add(entry);
        else
            Application.Current?.Dispatcher.BeginInvoke(() => LogEntries.Add(entry));
    }

    private static Verdict DetermineVerdict(
        VerifyPhaseResult verifyResult,
        int expectedBlocks,
        IReadOnlyCollection<Exception>? writeErrors = null)
    {
        if (expectedBlocks <= 0 || verifyResult.BlocksVerified < expectedBlocks)
        {
            string detail = expectedBlocks <= 0
                ? "The write phase did not complete any test blocks."
                : $"Only {verifyResult.BlocksVerified:N0} of {expectedBlocks:N0} blocks written by the test were found; test data may be incomplete.";
            verifyResult.Issues.Insert(0, new VerificationIssue
            {
                BlockIndex = -1,
                AbsoluteOffset = -1,
                IssueKind = IssueKind.ShortRead,
                Detail = detail
            });
        }

        if (writeErrors is { Count: > 0 })
        {
            verifyResult.Issues.Insert(0, new VerificationIssue
            {
                BlockIndex = -1,
                AbsoluteOffset = -1,
                IssueKind = IssueKind.Unreadable,
                Detail = $"Writing stopped with an error: {writeErrors.First().Message}"
            });
        }

        if (verifyResult.Issues.Count == 0)
            return Verdict.Verified;

        bool hasFakeIndicators = verifyResult.Issues.Any(i => i.IssueKind == IssueKind.DuplicateWrap);
        if (hasFakeIndicators)
            return Verdict.FakeCapacityDetected;

        bool hasCorruption = verifyResult.Issues.Any(i =>
            i.IssueKind == IssueKind.ChecksumMismatch || i.IssueKind == IssueKind.HeaderMismatch);
        if (hasCorruption)
        {
            double failureRate = (double)verifyResult.Issues.Count /
                (verifyResult.RegionMap.Length > 0 ? verifyResult.RegionMap.Length : 1);
            return failureRate > 0.1 ? Verdict.FakeCapacityDetected : Verdict.CorruptionDetected;
        }

        return Verdict.Suspect;
    }

    private void SetVerdict(Verdict verdict)
    {
        VerdictVisibility = Visibility.Visible;
        string coverageNote = LastResult is { Mode: TestMode.QuickSampling } result
            ? $" — {result.CoveragePercent:F1}% CHECKED"
            : string.Empty;
        switch (verdict)
        {
            case Verdict.Verified:
                VerdictText = LastResult is { Mode: TestMode.QuickSampling } sampleResult
                    ? $"✓ SAMPLE PASSED — {sampleResult.CoveragePercent:F1}% CHECKED"
                    : "✓ VERIFIED";
                VerdictBrush = new SolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50));
                VerdictForeground = Brushes.White;
                break;
            case Verdict.Suspect:
                VerdictText = $"⚠ SUSPECT{coverageNote}";
                VerdictBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x98, 0x00));
                VerdictForeground = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E));
                break;
            case Verdict.FakeCapacityDetected:
                VerdictText = $"✗ FAKE CAPACITY DETECTED{coverageNote}";
                VerdictBrush = new SolidColorBrush(Color.FromRgb(0xF4, 0x43, 0x36));
                VerdictForeground = Brushes.White;
                break;
            case Verdict.CorruptionDetected:
                VerdictText = $"✗ CORRUPTION DETECTED{coverageNote}";
                VerdictBrush = new SolidColorBrush(Color.FromRgb(0xF4, 0x43, 0x36));
                VerdictForeground = Brushes.White;
                break;
            case Verdict.Cancelled:
                VerdictText = $"— CANCELLED{coverageNote}";
                VerdictBrush = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));
                VerdictForeground = Brushes.White;
                break;
        }
    }

    private static TestResult BuildTestResult(
        TestPlan plan,
        WritePhaseResult? write,
        VerifyPhaseResult? verify,
        Verdict verdict,
        RegionStatus[]? inProgressRegionMap = null,
        long partialBytesVerified = 0)
    {
        RegionStatus[] regionMap = verify?.RegionMap ?? inProgressRegionMap ?? [];
        int verifiedBlocks = verify?.BlocksVerified ??
            regionMap.Count(region => region is RegionStatus.Good or RegionStatus.Bad);
        return new TestResult
        {
            SessionId = plan.SessionId,
            DateUtc = DateTime.UtcNow,
            DriveLetter = plan.TargetDrive.DriveLetter,
            VolumeLabel = plan.TargetDrive.VolumeLabel,
            FileSystem = plan.TargetDrive.FileSystem,
            TotalSize = plan.TargetDrive.TotalSize,
            FreeSpace = plan.TargetDrive.FreeSpace,
            IsRemovable = plan.TargetDrive.IsRemovable,
            Mode = plan.Mode,
            ConfiguredTestSize = plan.TestSizeBytes,
            BlockSizeBytes = plan.BlockSizeBytes,
            TotalBlocks = plan.Mode == TestMode.FullCapacity && write is not null
                ? write.BlockCount
                : plan.ComputeTotalBlocks(),
            VerifiedBlocks = verifiedBlocks,
            ActualBytesWritten = write?.TotalBytesWritten ?? 0,
            ActualBytesVerified = verify?.TotalBytesVerified ?? partialBytesVerified,
            WriteSpeedBytesPerSec = write?.AverageSpeedBytesPerSec ?? 0,
            ReadSpeedBytesPerSec = verify?.AverageSpeedBytesPerSec ?? 0,
            Duration = (write?.ElapsedTime ?? TimeSpan.Zero) + (verify?.ElapsedTime ?? TimeSpan.Zero),
            FirstFailureOffset = verify?.FirstFailureOffset,
            VerifiedGoodBytes = ComputeVerifiedGoodBytes(regionMap, plan.BlockSizeBytes, plan.TestSizeBytes),
            Issues = verify?.Issues ?? [],
            RegionMap = regionMap,
            Verdict = verdict
        };
    }

    private static long ComputeVerifiedGoodBytes(RegionStatus[] regionMap, int blockSizeBytes, long configuredTestSize)
    {
        int payloadCapacity = blockSizeBytes - TestBlockHeader.SerializedSize;
        long totalGoodBytes = 0;
        for (int blockIndex = 0; blockIndex < regionMap.Length; blockIndex++)
        {
            if (regionMap[blockIndex] != RegionStatus.Good)
                continue;

            long bytesRemaining = configuredTestSize - (long)blockIndex * blockSizeBytes;
            if (bytesRemaining <= TestBlockHeader.SerializedSize)
                continue;
            totalGoodBytes += Math.Min(payloadCapacity, bytesRemaining - TestBlockHeader.SerializedSize);
        }

        return totalGoodBytes;
    }

    private static HtmlReportModel BuildReportModel(TestPlan plan, TestResult testResult)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return new HtmlReportModel
        {
            AppVersion = version?.ToString() ?? "1.0.0",
            ReportDateUtc = DateTime.UtcNow,
            DriveDisplayName = plan.TargetDrive.DisplayName,
            SessionId = testResult.SessionId,
            DriveLetter = testResult.DriveLetter,
            VolumeLabel = testResult.VolumeLabel,
            FileSystem = testResult.FileSystem,
            TotalSize = testResult.TotalSize,
            FreeSpace = testResult.FreeSpace,
            IsRemovable = testResult.IsRemovable,
            Mode = testResult.Mode,
            ConfiguredTestSize = testResult.ConfiguredTestSize,
            TotalBlocks = testResult.TotalBlocks,
            VerifiedBlocks = testResult.VerifiedBlocks,
            BlockSizeBytes = plan.BlockSizeBytes,
            VerifyThreadCount = plan.VerifyThreadCount,
            ActualBytesWritten = testResult.ActualBytesWritten,
            ActualBytesVerified = testResult.ActualBytesVerified,
            WriteSpeedBytesPerSec = testResult.WriteSpeedBytesPerSec,
            ReadSpeedBytesPerSec = testResult.ReadSpeedBytesPerSec,
            Duration = testResult.Duration,
            Verdict = testResult.Verdict,
            FirstFailureOffset = testResult.FirstFailureOffset,
            VerifiedGoodBytes = testResult.VerifiedGoodBytes,
            Issues = testResult.Issues,
            HeatmapSvgFragment = HeatmapService.GenerateSvg(testResult.RegionMap)
        };
    }

    private async Task SaveReportAsync(TestPlan plan, TestResult testResult)
    {
        try
        {
            string documentsPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string reportFolder = Path.Combine(documentsPath, "FlashDriveTester Reports");
            Directory.CreateDirectory(reportFolder);
            string html = HtmlReportService.GenerateReport(BuildReportModel(plan, testResult));
            _lastReportPath = await HtmlReportService.SaveAndOpenAsync(html, reportFolder);
            OpenReportCommand.RaiseCanExecuteChanged();
            Log($"Report saved: {_lastReportPath}");
            await SaveLogFileAsync(reportFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Failed to generate report: {ex.Message}");
        }
    }

    private async Task SaveLogFileAsync(string folderPath)
    {
        string logPath = Path.Combine(folderPath, "FlashDriveTester_Log.txt");
        await File.WriteAllLinesAsync(logPath, LogEntries.ToArray());
    }

    // ── INotifyPropertyChanged ──

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
