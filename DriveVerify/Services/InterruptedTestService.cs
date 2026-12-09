using System.IO;
using System.Text.Json;
using DriveVerify.Models;

namespace DriveVerify.Services;

public static class InterruptedTestService
{
    private const string ManifestFileName = "driveverify-run.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string GetManifestPath(string testFolderPath) => Path.Combine(testFolderPath, ManifestFileName);

    public static async Task SaveAsync(InterruptedTestManifest manifest, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(manifest.TestFolderPath);
        string path = GetManifestPath(manifest.TestFolderPath);
        string temporaryPath = path + ".tmp";
        await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write,
                         FileShare.None, 4096, FileOptions.Asynchronous))
        {
            await JsonSerializer.SerializeAsync(stream, manifest, JsonOptions, cancellationToken);
        }

        File.Move(temporaryPath, path, overwrite: true);
    }

    public static async Task<InterruptedTestManifest?> LoadAsync(string testFolderPath, CancellationToken cancellationToken = default)
    {
        string path = GetManifestPath(testFolderPath);
        if (!File.Exists(path))
            return null;

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<InterruptedTestManifest>(stream, JsonOptions, cancellationToken);
    }
}
