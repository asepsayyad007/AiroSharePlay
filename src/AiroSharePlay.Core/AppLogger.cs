using System.IO;

namespace AiroSharePlay.Core;

public static class AppLogger
{
    static readonly object Gate = new();
    public static event Action<string>? Logged;

    public static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AiroSharePlay");

    public static string LogFilePath => Path.Combine(DataDir, "airoshareplay.log");

    public static void Write(string source, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{source}] {message}";
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(DataDir);
                if (File.Exists(LogFilePath) && new FileInfo(LogFilePath).Length > 1024 * 1024)
                    File.Move(LogFilePath, LogFilePath + ".old", overwrite: true);
                File.AppendAllText(LogFilePath, line + Environment.NewLine);
            }
        }
        catch (Exception) { }
        Logged?.Invoke(line);
    }
}
