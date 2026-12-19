using System.Collections.Concurrent;
using System.Text;

namespace BmSDK.Framework;

/// <summary>
/// Background writer for BmSDK.Host.log.
///
/// The previous logger called File.AppendAllText for every line, which opened,
/// appended and closed the file synchronously on the Origins game thread (in a
/// OneDrive-synced folder, with a log that had grown past 50 MB). Bursts of
/// log lines during joins, retries and HUD rebuilds stalled frames. Lines are
/// now timestamped on the caller's thread, queued, and written by one
/// background thread through a single open stream that is flushed after each
/// drained batch, so a crash loses at most the lines of the last few
/// milliseconds.
/// </summary>
internal static class HostLogWriter
{
    // Rotate at startup once the log is this large, keeping one previous file.
    private const long RotateAtBytes = 20L * 1024 * 1024;

    private static readonly BlockingCollection<string> s_queue = new(new ConcurrentQueue<string>());
    private static Thread? s_thread;
    private static string? s_path;

    public static void Start(string path)
    {
        if (s_thread is not null)
        {
            return;
        }

        s_path = path;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > RotateAtBytes)
            {
                var previous = Path.ChangeExtension(path, ".prev.log");
                File.Copy(path, previous, overwrite: true);
                File.WriteAllText(path, string.Empty);
            }
        }
        catch
        {
            // Rotation is best-effort; keep appending to the existing file.
        }

        s_thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "BmSDK host log writer",
            Priority = ThreadPriority.BelowNormal,
        };
        s_thread.Start();
    }

    public static void Enqueue(string message)
    {
        if (s_path is null)
        {
            return;
        }

        s_queue.Add($"{DateTime.Now:O} {message}");
    }

    private static void Run()
    {
        FileStream? stream = null;
        StreamWriter? writer = null;
        try
        {
            stream = new FileStream(
                s_path!,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete
            );
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };

            foreach (var line in s_queue.GetConsumingEnumerable())
            {
                writer.WriteLine(line);
                while (s_queue.TryTake(out var next))
                {
                    writer.WriteLine(next);
                }

                writer.Flush();
            }
        }
        catch
        {
            // Fall back to the old synchronous path so diagnostics continue.
            writer?.Dispose();
            stream?.Dispose();
            foreach (var line in s_queue.GetConsumingEnumerable())
            {
                try
                {
                    File.AppendAllText(s_path!, line + Environment.NewLine);
                }
                catch
                {
                    // Diagnostics must never prevent the game from continuing.
                }
            }
        }
    }
}
