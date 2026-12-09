namespace DriveVerify.Models;

public class TestPlan
{
    public Guid SessionId { get; set; } = Guid.NewGuid();
    public DriveItem TargetDrive { get; set; } = null!;
    public TestMode Mode { get; set; } = TestMode.FullCapacity;
    public long TestSizeBytes { get; set; }
    public int BlockSizeBytes { get; set; } = 4 * 1024 * 1024;
    public int VerifyThreadCount { get; set; } = Math.Min(Environment.ProcessorCount, 8);
    public string TestFolderPath { get; set; } = string.Empty;

    public int ComputeTotalBlocks() => ComputeTotalBlocks(TestSizeBytes, BlockSizeBytes);

    public static int ComputeTotalBlocks(long testSizeBytes, int blockSizeBytes)
    {
        if (testSizeBytes <= TestBlockHeader.SerializedSize || blockSizeBytes <= TestBlockHeader.SerializedSize)
            return 0;

        long fullBlocks = testSizeBytes / blockSizeBytes;
        long remainingBytes = testSizeBytes % blockSizeBytes;
        if (remainingBytes > TestBlockHeader.SerializedSize)
            fullBlocks++;

        return (int)Math.Min(fullBlocks, int.MaxValue);
    }

    public int ComputeBlocksToWrite()
    {
        int totalBlocks = ComputeTotalBlocks();
        if (totalBlocks <= 0 || Mode != TestMode.QuickSampling)
            return totalBlocks;
        return Math.Max(10, Math.Min(totalBlocks, (int)Math.Sqrt(totalBlocks) * 4));
    }
}
