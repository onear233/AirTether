using System.IO;
using System.Text;

namespace AirTether.Services;

public static class AppLogger
{
    private const long MaxLogBytes = 512 * 1024;
    private static readonly object SyncRoot = new();

    public static string LogFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AirTether",
        "airtether.log");

    public static void Log(string category, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{category}] {message}{Environment.NewLine}";
        lock (SyncRoot)
        {
            try
            {
                string? dir = Path.GetDirectoryName(LogFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(LogFilePath))
                {
                    var fi = new FileInfo(LogFilePath);
                    if (fi.Length > MaxLogBytes)
                    {
                        string backupPath = LogFilePath + ".old";
                        if (File.Exists(backupPath)) File.Delete(backupPath);
                        File.Move(LogFilePath, backupPath);
                    }
                }

                File.AppendAllText(LogFilePath, line, Encoding.UTF8);
            }
            catch
            {
                // Never crash app due to logging I/O error
            }
        }
    }
}
