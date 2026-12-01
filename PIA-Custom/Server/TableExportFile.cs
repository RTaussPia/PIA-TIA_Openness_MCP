using System;
using System.Globalization;
using System.IO;

namespace Pia.Custom;

internal static class TableExportFile
{
    internal static string Save(string directory, string title, string timestamp, string extension, Action<Stream> write)
    {
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                write(stream);

            for (int sequence = 1; sequence <= 999; sequence++)
            {
                string suffix = sequence == 1 ? "" : "-" + sequence.ToString(CultureInfo.InvariantCulture);
                string path = Path.Combine(directory, $"{title}{suffix}_{timestamp}{extension}");
                try
                {
                    File.Move(temporary, path);
                    return path;
                }
                catch (IOException) when (File.Exists(path)) { }
            }
            throw new IOException("No available file name for this export.");
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
