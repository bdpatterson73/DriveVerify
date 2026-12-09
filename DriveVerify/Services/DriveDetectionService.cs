using System.IO;
using DriveVerify.Models;

namespace DriveVerify.Services;

public static class DriveDetectionService
{
    public static IEnumerable<DriveItem> GetDrives(bool includeFixed = false)
    {
        var drives = new List<DriveItem>();

        foreach (var driveInfo in DriveInfo.GetDrives())
        {
            try
            {
                bool isRemovable = driveInfo.DriveType == DriveType.Removable;

                if (!isRemovable && !includeFixed)
                    continue;

                if (driveInfo.DriveType != DriveType.Removable && driveInfo.DriveType != DriveType.Fixed)
                    continue;

                var item = new DriveItem
                {
                    DriveLetter = driveInfo.Name.TrimEnd('\\'),
                    IsRemovable = isRemovable,
                    IsReady = driveInfo.IsReady
                };

                // Try to read volume info even if IsReady was momentarily false
                // (large USB drives can take a moment to spin up / mount).
                try
                {
                    item.VolumeLabel = driveInfo.VolumeLabel;
                    item.FileSystem = driveInfo.DriveFormat;
                    item.TotalSize = driveInfo.TotalSize;
                    item.FreeSpace = driveInfo.AvailableFreeSpace;
                    item.IsReady = true;
                }
                catch (IOException)
                {
                    // Volume info unavailable right now; sizes stay 0 and can be
                    // refreshed later when the drive is selected.
                }

                drives.Add(item);
            }
            catch (IOException)
            {
                // Drive not ready or inaccessible
            }
            catch (UnauthorizedAccessException)
            {
                // No permission to access drive info
            }
        }

        return drives;
    }
}
