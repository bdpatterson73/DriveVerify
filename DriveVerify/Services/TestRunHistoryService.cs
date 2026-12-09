using System.IO;
using System.Text.Json;
using DriveVerify.Models;

namespace DriveVerify.Services;

public static class TestRunHistoryService
{
    private const int MaximumHistoryEntries = 50;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string HistoryFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DriveVerify", "history.json");

    public static async Task<List<TestResult>> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(HistoryFilePath))
            return [];

        await using var stream = File.OpenRead(HistoryFilePath);
        return await JsonSerializer.DeserializeAsync<List<TestResult>>(stream, JsonOptions, cancellationToken) ?? [];
    }

    public static void Clear()
    {
        File.Delete(HistoryFilePath + ".tmp");
        File.Delete(HistoryFilePath);
    }

    public static async Task SaveAsync(IEnumerable<TestResult> results, CancellationToken cancellationToken = default)
    {
        string directory = Path.GetDirectoryName(HistoryFilePath)!;
        Directory.CreateDirectory(directory);
        string temporaryPath = HistoryFilePath + ".tmp";
        var recentResults = results.OrderByDescending(result => result.DateUtc)
            .Take(MaximumHistoryEntries).ToList();

        await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write,
                         FileShare.None, 4096, FileOptions.Asynchronous))
        {
            await JsonSerializer.SerializeAsync(stream, recentResults, JsonOptions, cancellationToken);
        }

        File.Move(temporaryPath, HistoryFilePath, overwrite: true);
    }
}
