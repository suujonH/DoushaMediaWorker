using System.Globalization;

namespace DoushaMediaWorker.Infrastructure;

/// <summary>Console log with time stamps; also appended to a file when one is set.</summary>
public static class Log
{
    static readonly Lock Gate = new();
    static string? file;

    public static void SetFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        file = path;
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message, Exception? error = null) =>
        Write("WARN", error is null ? message : $"{message}: {error.Message}");

    public static void Error(string message, Exception? error = null) =>
        Write("ERROR", error is null ? message : $"{message}: {error}");

    static void Write(string level, string message)
    {
        var line = $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} {level,-5} {message}";
        lock (Gate)
        {
            Console.WriteLine(line);
            if (file is null) return;
            try
            {
                // Keep the log small: start over past 10 MB.
                var info = new FileInfo(file);
                if (info.Exists && info.Length > 10 * 1024 * 1024) File.Move(file, file + ".1", true);
                File.AppendAllText(file, line + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }
    }
}
