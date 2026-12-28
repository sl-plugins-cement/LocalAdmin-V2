using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace LocalAdmin.V2.Core;

public sealed partial class LocalAdmin
{
    // Never do disk/network work on the game console, exit or watchdog paths.
    private static readonly HealthFeed? Feed = HealthFeed.Create(Environment.GetEnvironmentVariable("LA_HEALTH_FILE"));
    private int _healthPid;
    private long _healthStarted;
    private long _lastBeat;
    private bool _deployment;
    private int _exitReported;
    // A service stop signals the game too, so it can exit before the queued exit command is read.
    private static volatile bool _stopRequested;

    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void ReportExit(string cause)
    {
        if (Feed != null && _healthPid > 0 && Interlocked.Exchange(ref _exitReported, 1) == 0)
            Feed.Record(new HealthExit(NowMs, _healthPid, _stopRequested && cause == "crash" ? "planned" : cause));
    }

    private string SampleHealth()
    {
        var beat = CurrentHeartbeatStatus == HeartbeatStatus.Active ? Interlocked.Read(ref _lastBeat) : 0;
        var phase = Volatile.Read(ref _exitReported) != 0 ? "exited" :
            _stopRequested || RestartInProgress ? "planned" :
            _vanilla ? "vanilla" : _deployment ? "deployment" : "normal";
        return FormattableString.Invariant($"v1 {GamePort} {_healthPid} {_healthStarted} {beat} {phase} {NowMs}");
    }

    internal readonly record struct HealthExit(long Time, int Pid, string Cause);

    internal sealed class HealthFeed
    {
        private readonly Channel<HealthExit> _pending = Channel.CreateBounded<HealthExit>(
            new BoundedChannelOptions(16) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        private readonly Queue<string> _recent = new();
        private readonly object _writing = new();
        private string? _path;
        private Func<string>? _sample;
        internal void Observe(Func<string> sample) => Volatile.Write(ref _sample, sample);
        internal void Record(HealthExit item) => _pending.Writer.TryWrite(item);

        internal static HealthFeed? Create(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
            var feed = new HealthFeed { _path = path };
            _ = Task.Run(() => feed.Run(path));
            return feed;
        }

        private async Task Run(string path)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
                Flush(path);
        }

        // The process is about to end, so the timer will not publish the final exit.
        internal void FlushBeforeExit(int timeoutMs = 500)
        {
            if (_path is not { } path) return;
            try { Task.Run(() => Flush(path)).Wait(timeoutMs); }
            catch (Exception) { /* Never keep LocalAdmin from exiting. */ }
        }

        internal void Flush(string path)
        {
            lock (_writing) Write(path);
        }

        private void Write(string path)
        {
            try
            {
                var sample = Volatile.Read(ref _sample);
                if (sample == null) return;
                while (_pending.Reader.TryRead(out var e))
                {
                    if (_recent.Count == 16) _recent.Dequeue();
                    _recent.Enqueue(FormattableString.Invariant($"{e.Time} {e.Pid} {e.Cause}"));
                }
                // A private runtime directory keeps temporary files away from shared paths.
                File.WriteAllText(path + ".tmp", sample() + "\n" + string.Join("\n", _recent));
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(path + ".tmp", UnixFileMode.UserRead | UnixFileMode.UserWrite |
                        UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception) { /* Optional observer. A stale file is detectable by the reader. */ }
        }
    }
}
