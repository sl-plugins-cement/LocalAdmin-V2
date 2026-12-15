using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace LocalAdmin.V2.Tests;

/// <summary>
/// Runs <c>client/scpsl-ctl</c> with a stub in place of the LocalAdmin binary to check which
/// commands wait for the wrapper's lock. Linux only: the wrapper needs <c>sh</c> and <c>flock</c>.
/// </summary>
public sealed class ScpslCtlWrapperTests
{
    private const string RequestId = "3f2b8c1e-5d4a-4e7b-9a10-6c2d8e4f0a11";

    [Fact]
    public async Task Status_Read_Does_Not_Wait_For_The_Lock_And_Other_Commands_Do()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/flock"))
            return;

        var directory = Directory.CreateTempSubdirectory("scpsl-ctl-test-").FullName;
        try
        {
            var stub = Path.Combine(directory, "stub");
            var log = Path.Combine(directory, "stub.log");
            var config = Path.Combine(directory, "conf");
            var wrapper = Path.Combine(directory, "scpsl-ctl");

            File.WriteAllText(stub, "#!/bin/sh\necho \"$*\" >> \"$STUB_LOG\"\nsleep \"${STUB_SLEEP:-0}\"\n");
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(config,
                $"LOCALADMIN_BIN={stub}\nLOCALADMIN_USER={Environment.UserName}\nLOCALADMIN_PORT=7777\n" +
                $"LOCALADMIN_PIPE_BASE=LocalAdmin-Console\nLOCALADMIN_LOCK_FILE={Path.Combine(directory, "ctl.lock")}\n" +
                "LOCALADMIN_LOCK_TIMEOUT_SECONDS=20\n");

            var lines = new List<string>();
            foreach (var line in File.ReadAllLines(FindWrapper()))
                lines.Add(line.StartsWith("config_file=", StringComparison.Ordinal) ? "config_file=" + config : line);
            File.WriteAllText(wrapper, string.Join('\n', lines) + "\n");

            // A console command that keeps the exclusive lock for three seconds.
            var holder = Run(wrapper, log, sleepSeconds: 3, "console", "slow-command");
            await Task.Delay(400);

            var status = await Run(wrapper, log, sleepSeconds: 0,
                "--quiet-ms", "5000", "--timeout-ms", "15000", "localadmin", "ops", RequestId, "status");
            Assert.Equal(0, status.ExitCode);
            Assert.True(status.Elapsed < TimeSpan.FromSeconds(1.5), $"The status read waited {status.Elapsed.TotalSeconds:0.0} s for the lock");

            // The player probe makes the game print a player list that carries no request id.
            var probe = await Run(wrapper, log, sleepSeconds: 0,
                "--quiet-ms", "5000", "--timeout-ms", "15000", "localadmin", "ops", RequestId, "probe");
            Assert.Equal(0, probe.ExitCode);
            Assert.True(probe.Elapsed > TimeSpan.FromSeconds(1), $"The player probe ran after {probe.Elapsed.TotalSeconds:0.0} s without waiting for the lock");

            Assert.Equal(0, (await holder).ExitCode);
            Assert.Contains(
                $"ctl --port 7777 --base-name LocalAdmin-Console --quiet-ms 5000 --timeout-ms 15000 localadmin ops {RequestId} status",
                File.ReadAllText(log));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(int ExitCode, TimeSpan Elapsed)> Run(string wrapper, string log, int sleepSeconds, params string[] arguments)
    {
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(wrapper);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["STUB_LOG"] = log;
        start.Environment["STUB_SLEEP"] = sleepSeconds.ToString();

        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        return (process.ExitCode, watch.Elapsed);
    }

    private static string FindWrapper()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "client", "scpsl-ctl");
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException("client/scpsl-ctl was not found above the test directory.");
    }
}
