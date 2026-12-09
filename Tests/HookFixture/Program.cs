using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

// Child-health modes: "fixture <mode> [path]".
if (args.Length >= 2 && args[0] == "fixture")
{
    var path = args.Length > 2 ? args[2] : string.Empty;
    switch (args[1])
    {
        case "sleep":
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return 0;
        case "stdin-to-file":
            await File.WriteAllTextAsync(path, await Console.In.ReadToEndAsync());
            return 0;
        case "fail":
            Console.WriteLine("fixture stdout line");
            Console.Error.WriteLine("fixture refused: permission denied");
            return 3;
        case "touch":
            Console.WriteLine("fixed ownership under " + path);
            await File.WriteAllTextAsync(path, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return 0;
        case "env":
            await File.WriteAllLinesAsync(path, new[]
            {
                "skip=" + (Environment.GetEnvironmentVariable("SL_LOADERGUARD_SKIP") ?? "<unset>"),
                "safe=" + (Environment.GetEnvironmentVariable("SL_LOADERGUARD_SAFE_MODE") ?? "<unset>"),
                "marker=" + (args.Length > 3 && File.Exists(args[3]) ? "present" : "absent")
            });
            return 0;
    }
    return 2;
}

var pidFile = Environment.GetEnvironmentVariable("LOCALADMIN_HOOK_FIXTURE_PID_FILE");
if (!string.IsNullOrWhiteSpace(pidFile))
    await File.WriteAllTextAsync(pidFile, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

var phase = args.Length > 2 ? args[2] : string.Empty;
if (phase == "preflight")
{
    var activationId = args[Array.IndexOf(args, "--activation-id") + 1];
    Console.WriteLine("{\"protocol_version\":1,\"ok\":false,\"activation_id\":\"" + activationId +
        "\",\"phase\":\"preflight\",\"checkpoint\":null,\"checks\":[],\"error\":\"service account cannot read host.json\"}");
    return 1;
}
else if (phase == "apply-target")
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
}
else if (phase == "apply-rollback")
{
    while (true)
    {
        Console.Write(new string('x', 4096));
        await Console.Out.FlushAsync();
    }
}

return 0;
