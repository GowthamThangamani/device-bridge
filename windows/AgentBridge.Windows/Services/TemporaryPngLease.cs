using System.IO;

namespace AgentBridge.Windows.Services;

public sealed class TemporaryPngLease : IDisposable
{
    private const int MaxPngBytes = 25 * 1024 * 1024;
    private readonly FileStream _fileStream;

    private TemporaryPngLease(string path, FileStream fileStream)
    {
        Path = path;
        _fileStream = fileStream;
    }

    public string Path { get; }

    public static TemporaryPngLease Create(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (png.Length == 0 || png.Length > MaxPngBytes)
        {
            throw new InvalidDataException("The Copilot screenshot is empty or too large.");
        }

        var temporaryDirectory = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AgentBridge",
            "Temporary");
        Directory.CreateDirectory(temporaryDirectory);
        var path = System.IO.Path.Combine(temporaryDirectory, $"desktop-{Guid.NewGuid():N}.png");
        try
        {
            var fileStream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.DeleteOnClose);
            try
            {
                fileStream.Write(png);
                fileStream.Flush(flushToDisk: true);
                return new TemporaryPngLease(path, fileStream);
            }
            catch
            {
                fileStream.Dispose();
                throw;
            }
        }
        catch
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            throw;
        }
    }

    public void Dispose()
    {
        _fileStream.Dispose();
    }
}
