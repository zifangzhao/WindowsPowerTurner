using System.Diagnostics;
using System.IO;

namespace AutoResearch.PowerTuner.Services;

public sealed class AppLogger
{
    private readonly object _sync = new();

    public AppLogger(string logPath)
    {
        LogPath = logPath;
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
    }

    public string LogPath { get; }

    public event Action<string>? MessageLogged;

    public void Info(string message)
    {
        var stamped = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";

        lock (_sync)
        {
            File.AppendAllText(LogPath, stamped + Environment.NewLine);
        }

        Debug.WriteLine(stamped);
        MessageLogged?.Invoke(stamped);
    }
}
