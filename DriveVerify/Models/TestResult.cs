using System.Text.Json.Serialization;

namespace DriveVerify.Models;

public enum Verdict
{
    Verified,
    Suspect,
    FakeCapacityDetected,
    CorruptionDetected,
    Cancelled
}

public class TestResult
{
    public Guid SessionId { get; set; }
    public DateTime DateUtc { get; set; }
    public string DriveLetter { get; set; } = string.Empty;
    public string VolumeLabel { get; set; } = string.Empty;
    public string FileSystem { get; set; } = string.Empty;
    public long TotalSize { get; set; }
    public long FreeSpace { get; set; }
    public bool IsRemovable { get; set; }
    public TestMode Mode { get; set; }
    public long ConfiguredTestSize { get; set; }
    public int BlockSizeBytes { get; set; }
    public int TotalBlocks { get; set; }
    public int VerifiedBlocks { get; set; }
    public double CoveragePercent => TotalBlocks > 0 ? (double)VerifiedBlocks / TotalBlocks * 100 : 0;
    [JsonIgnore]
    public string HistoryDisplay => $"{DateUtc.ToLocalTime():MMM d HH:mm} | {Mode} | {Verdict}";
    public long ActualBytesWritten { get; set; }
    public long ActualBytesVerified { get; set; }
    public double WriteSpeedBytesPerSec { get; set; }
    public double ReadSpeedBytesPerSec { get; set; }
    public TimeSpan Duration { get; set; }
    public long? FirstFailureOffset { get; set; }
    public long VerifiedGoodBytes { get; set; }
    public List<VerificationIssue> Issues { get; set; } = [];
    [JsonIgnore]
    public RegionStatus[] RegionMap { get; set; } = [];
    public Verdict Verdict { get; set; }
}
