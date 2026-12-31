using System.IO;
using System.Text;

namespace LfmhUi;

internal static class AppLog
{
    private static readonly object Lock = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lfmh", "lfmh-ui.log");
    private const long MaxBytes = 512 * 1024;

    public static string FilePath => LogPath;

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}";
            lock (Lock)
            {
                try
                {
                    if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxBytes)
                    {
                        try { File.Move(LogPath, LogPath + ".old", true); } catch { }
                    }
                }
                catch
                {
                    // rotation is best-effort; continue to append.
                }
                File.AppendAllText(LogPath, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }

    public static void LogException(string context, Exception ex)
    {
        Log($"{context}: {ex.GetType().Name}: {ex.Message}");
        if (ex.InnerException != null) Log($"  inner: {ex.InnerException.Message}");
    }

    public static string ReadTail(int maxLines)
    {
        try
        {
            if (!File.Exists(LogPath)) return "";
            var text = File.ReadAllText(LogPath);
            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length <= maxLines) return text.TrimEnd();
            return string.Join(Environment.NewLine, lines.Skip(lines.Length - maxLines));
        }
        catch
        {
            return "";
        }
    }
}