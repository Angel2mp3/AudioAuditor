using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Media.Imaging;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

internal static class SpectrogramImageFile
{
    internal static void Save(BitmapSource bitmap, string destination, IEnumerable<string> sourcePaths, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ExportService.ValidateDestination(destination, sourcePaths);
        string fullPath = Path.GetFullPath(destination);
        string temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(stream);
                stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
