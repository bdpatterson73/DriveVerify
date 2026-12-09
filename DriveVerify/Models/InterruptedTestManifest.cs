namespace DriveVerify.Models;

public sealed class InterruptedTestManifest
{
    public Guid SessionId { get; set; }
    public string DriveLetter { get; set; } = string.Empty;
    public string VolumeLabel { get; set; } = string.Empty;
    public string FileSystem { get; set; } = string.Empty;
    public long TotalSize { get; set; }
    public bool IsRemovable { get; set; }
    public TestMode Mode { get; set; }
    public long TestSizeBytes { get; set; }
    public long TotalBytesWritten { get; set; }
    public int BlocksWritten { get; set; }
    public double WriteSpeedBytesPerSec { get; set; }
    public long WriteElapsedTicks { get; set; }
    public int BlockSizeBytes { get; set; }
    public int VerifyThreadCount { get; set; }
    public string TestFolderPath { get; set; } = string.Empty;
    public string Stage { get; set; } = "Writing";
    public DateTime StartedUtc { get; set; }
}
