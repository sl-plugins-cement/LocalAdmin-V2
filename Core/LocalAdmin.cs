using LocalAdmin.V2.Commands;
using LocalAdmin.V2.Commands.Meta;
using LocalAdmin.V2.IO;
using LocalAdmin.V2.IO.ExitHandlers;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LocalAdmin.V2.Commands.PluginManager;
using LocalAdmin.V2.Core.CommandChannel;
using LocalAdmin.V2.Core.Activation;
using LocalAdmin.V2.Core.Policy;
using LocalAdmin.V2.IO.Logging;
using LocalAdmin.V2.PluginsManager;

namespace LocalAdmin.V2.Core;
/*
    * Console colors:
    * Gray - LocalAdmin log
    * Red - critical error
    * DarkGray - insignificant info
    * Cyan - Header or important tip
    * Yellow - warning
    * DarkGreen - success
    * Blue - normal SCPSL log
*/

public sealed class LocalAdmin : IDisposable, Policy.IRestartHost, IActivationHost, IChildReadinessHost
{
    public const string VersionString = "2.5.18";
    private const ushort DefaultPort = 7777;

    private static readonly ConcurrentQueue<string> InputQueue = new();
    private static readonly Stopwatch RestartsStopwatch = new();
    private static string? _previousPat;
    private static bool _firstRun = true;
    private static string _gameArguments = string.Empty;
    private static bool _exit, _processRefreshFail;
    private static bool _noTrueColor;
    private static bool _stdPrint;
    private static bool _ignoreNextRestart;
    private static bool _noTerminalTitle;
    private static int _restarts = -1, _restartsLimit = 4, _restartsTimeWindow = 480; //480 seconds = 8 minutes

    internal readonly CommandService CommandService = new();
    private readonly string _scpslExecutable;
    private volatile bool _processClosing;
    private bool _idleMode;
    private uint _heartbeatSpanMaxThreshold;
    private uint _heartbeatRestartInSeconds;
    private Process? _gameProcess;
    private Task? _readerTask, _heartbeatMonitoringTask;
    private static int? _processId;

    // Enhanced fork: headless command channel + restart-when-empty watchdog.
    private static CommandChannelServer? _commandChannel;
    private static ConsoleInputPump? _keyboardInputPump;
    private readonly PlayerCountTracker _playerTracker = new();
    internal PlayerCountTracker PlayerTracker => _playerTracker;

    // Per-session belief about the game's native "restart next round" toggle, fed by the game's
    // exit-action control bytes and the rnr reply text. A new game process starts unarmed.
    private readonly NativeRestartNextRoundTracker _nativeRnr = new();
    internal NativeRestartNextRoundTracker NativeRestartNextRound => _nativeRnr;
    private readonly PlayerProbeCoordinator _playerProbe;
    private CancellationTokenSource? _policyCts;
    private CancellationTokenSource? _readinessWatchdogCts;
    private ChildReadinessWatchdog? _readinessWatchdog;
    private LoaderPrelaunchReport? _lastPrelaunchReport;
    private static int _consecutiveReadinessRestarts;
    private ActivationCoordinator? _activation;
    private string? _activationInitializationError;

    // The single pending one-shot restart intent. Static so it survives an in-process session
    // restart (Program.cs creates a fresh LocalAdmin per session); the manager is re-armed each
    // session by RearmPendingRestartIntent(). Cleared when the intent fires or is explicitly
    // cancelled - NOT on an unrelated restart.
    internal static readonly RestartIntentManager RestartIntents = new();

    // Per-session: the game emits a RoundRestart byte for the initial round too; skip that one so
    // a round-edge restart intent fires on a real round transition, not on server boot.
    private bool _sawInitialRoundRestart;

    internal static readonly Stopwatch HeartbeatStopwatch = new();
    internal static LocalAdmin? Singleton;
    internal static ushort GamePort;
    internal static string? ConfigPath, CurrentConfigPath, LaLogsPath, GameLogsPath;
    internal static ulong LogLengthLimit = 25000000000, LogEntriesLimit = 10000000000;
    internal static Config? Configuration;
    internal static DataJson? DataJson;
    private string BaseWindowTitle =>
        (_idleMode ? "[IDLE] " : string.Empty) +
        $"LocalAdmin v. {VersionString}" +
        (GamePort != 0 ? $" | Port: {GamePort}" : string.Empty) +
        (_processId.HasValue ? $" | PID: {_processId}" : string.Empty);
    internal static bool NoSetCursor, PrintControlMessages, AutoFlush = true, EnableLogging = true, NoPadding, DismissPluginsSecurityWarning;

    // volatile: these two form a cross-thread exit-decision protocol mutated from the reader,
    // heartbeat monitor, TCP receive loop, OS exit handlers and the restart-when-empty
    // watchdog. Volatile reads/writes give the watchdog reliable visibility of an exit claim
    // (DisableExitActionSignals) set by another thread without a shared lock.
    internal volatile ShutdownAction ExitAction = ShutdownAction.Crash;
    internal volatile bool DisableExitActionSignals;
    internal HeartbeatStatus CurrentHeartbeatStatus = HeartbeatStatus.Disabled;
    internal uint HeartbeatWarningStage;

    internal TcpServer? Server { get; private set; }
    internal bool EnableGameHeartbeat { get; private set; }

    internal enum ShutdownAction : byte
    {
        Crash,
        Shutdown,
        SilentShutdown,
        Restart
    }

    private enum CaptureArgs : byte
    {
        None,
        ArgsPassthrough,
        ConfigPath,
        LaLogsPath,
        GameLogsPath,
        RestartsLimit,
        RestartsTimeWindow,
        LogLengthLimit,
        LogEntriesLimit
    }

    internal enum HeartbeatStatus : byte
    {
        Disabled,
        AwaitingFirstHeartbeat,
        Active
    }

    internal LocalAdmin()
    {
        _playerProbe = new PlayerProbeCoordinator(_playerTracker, SendPlayersProbe);

        if (OperatingSystem.IsWindows())
            _scpslExecutable = "SCPSL.exe";
        else if (OperatingSystem.IsLinux())
            _scpslExecutable = "SCPSL.x86_64";
        else
        {
            ConsoleUtil.WriteLine("Failed - Unsupported platform! Please switch to the Windows, or Linux platform to continue.", ConsoleColor.Red);
            // shut up dotnet
            _scpslExecutable = string.Empty;
            Exit(1);
        }
    }

    internal async Task Start(string[] args)
    {
        Singleton = this;

        if (args.Length == 0)
            SetTerminalTitle();

        HeartbeatStopwatch.Reset();

        if (!PathManager.CorrectPathFound && !args.Contains("--skipHomeCheck", StringComparer.Ordinal))
        {
            ConsoleUtil.WriteLine($"Welcome to LocalAdmin version {VersionString}!", ConsoleColor.Red);
            ConsoleUtil.WriteLine("Can't obtain a valid user home directory path!", ConsoleColor.Red);
            if (OperatingSystem.IsWindows())
            {
                ConsoleUtil.WriteLine("Such error should never occur on Windows.", ConsoleColor.Red);
                ConsoleUtil.WriteLine("Open issue on the LocalAdmin GitHub repository (https://github.com/northwood-studios/LocalAdmin-V2/issues) or contact our technical support!", ConsoleColor.Red);
            }
            else if (OperatingSystem.IsLinux())
            {
                ConsoleUtil.WriteLine("Make sure to export a valid path, for example using command: export HOME=/home/username-here", ConsoleColor.Red);
                ConsoleUtil.WriteLine("You may want to add that command to the top of ~/.bashrc file and restart the terminal session to avoid having to enter that command every time.", ConsoleColor.Red);
            }
            else
            {
                ConsoleUtil.WriteLine("You are running LocalAdmin on an unsupported platform, please switch to Windows or Linux!", ConsoleColor.Red);
                throw new PlatformNotSupportedException();
            }
            ConsoleUtil.WriteLine("To skip this check, use --skipHomeCheck argument.", ConsoleColor.Red);
            Terminate();
            return;
        }

        if (_restartsLimit > -1)
        {
            if (_restartsTimeWindow > 0)
            {
                if (!RestartsStopwatch.IsRunning)
                    RestartsStopwatch.Start();
                else if (RestartsStopwatch.Elapsed.TotalSeconds > _restartsTimeWindow)
                {
                    RestartsStopwatch.Restart();
                    _restarts = 0;
                }
            }

            if (!_ignoreNextRestart)
                _restarts++;
            else _ignoreNextRestart = false;

            if (_restarts > _restartsLimit)
            {
                ConsoleUtil.WriteLine("Restarts limit exceeded.", ConsoleColor.Red);
                Terminate();
            }
        }

        try
        {
            await LoadJsonOrTerminate();

            var autoEula = false;

            if (DataJson!.EulaAccepted == null)
            {
                if (args.Contains("--acceptEULA", StringComparer.Ordinal) ||
                    Environment.GetEnvironmentVariable("ACCEPT_SCPSL_EULA")?.ToUpperInvariant() is "1" or "TRUE")
                {
                    DataJson!.EulaAccepted = DateTime.UtcNow;
                    autoEula = true;

                    await SaveJsonOrTerminate();
                }
                else
                {
                    ConsoleUtil.WriteLine($"Welcome to LocalAdmin version {VersionString}!", ConsoleColor.Cyan);
                    ConsoleUtil.WriteLine("Before starting please read and accept the SCP:SL EULA.", ConsoleColor.Cyan);
                    ConsoleUtil.WriteLine("You can find it on the following website: https://link.scpslgame.com/eula", ConsoleColor.Cyan);
                    ConsoleUtil.WriteLine("", ConsoleColor.Cyan);
                    ConsoleUtil.WriteLine("Do you accept the EULA? [yes/no]", ConsoleColor.Cyan);

                    ReadInput((input) =>
                        {
                            if (input == null)
                                return false;

                            switch (input.ToLowerInvariant())
                            {
                                case "y":
                                case "yes":
                                case "1":
                                    DataJson.EulaAccepted = DateTime.UtcNow;
                                    return true;

                                case "n":
                                case "no":
                                case "nope":
                                case "0":
                                    ConsoleUtil.WriteLine(
                                        "You have to accept the EULA to use LocalAdmin and SCP: Secret Laboratory Dedicated Server.",
                                        ConsoleColor.Red);
                                    Terminate();
                                    return true;

                                default:
                                    return false;
                            }

                        }, () => { },
                        () => { ConsoleUtil.WriteLine("Do you accept the EULA? [yes/no]", ConsoleColor.Red); });

                    if (!_exit)
                        await SaveJsonOrTerminate();
                }
            }

            var reconfigure = false;
            var useDefault = false;

            if (_firstRun)
            {
                if (args.Length == 0 || !ushort.TryParse(args[0], out GamePort))
                {
                    ConsoleUtil.WriteLine("You can pass port number as first startup argument.",
                        ConsoleColor.Green);
                    Console.WriteLine(string.Empty);
                    ConsoleUtil.Write($"Port number (default: {DefaultPort}): ", ConsoleColor.Green);

                    ReadInput((input) =>
                        {
                            if (!string.IsNullOrEmpty(input))
                                return ushort.TryParse(input, out GamePort);
                            GamePort = DefaultPort;
                            return true;

                        }, () => { },
                        () =>
                        {
                            ConsoleUtil.WriteLine("Port number must be a unsigned short integer.",
                                ConsoleColor.Red);
                        });
                }

                var capture = CaptureArgs.None;

                foreach (var arg in args)
                {
                    switch (capture)
                    {
                        case CaptureArgs.None:
                            if (arg.StartsWith("-", StringComparison.Ordinal) &&
                                !arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 1)
                            {
                                for (var i = 1; i < arg.Length; i++)
                                {
                                    switch (arg[i])
                                    {
                                        case 'c':
                                            NoSetCursor = true;
                                            break;

                                        case 'p':
                                            PrintControlMessages = true;
                                            break;

                                        case 'n':
                                            AutoFlush = false;
                                            break;

                                        case 'l':
                                            EnableLogging = false;
                                            break;

                                        case 'r':
                                            reconfigure = true;
                                            break;

                                        case 's':
                                            _stdPrint = true;
                                            break;

                                        case 'd':
                                            useDefault = true;
                                            break;

                                        case 'a':
                                            NoPadding = true;
                                            break;
                                        case 't':
                                            _noTerminalTitle = true;
                                            break;
                                    }
                                }
                            }
                            else
                                switch (arg)
                                {
                                    case "--noSetCursor":
                                        NoSetCursor = true;
                                        break;

                                    case "--printControl":
                                        PrintControlMessages = true;
                                        break;

                                    case "--noAutoFlush":
                                        AutoFlush = false;
                                        break;

                                    case "--noLogs":
                                        EnableLogging = false;
                                        break;

                                    case "--reconfigure":
                                        reconfigure = true;
                                        break;

                                    case "--printStd":
                                        _stdPrint = true;
                                        break;

                                    case "--useDefault":
                                        useDefault = true;
                                        break;

                                    case "--noAlign":
                                        NoPadding = true;
                                        break;

                                    case "--disableTrueColor":
                                        _noTrueColor = true;
                                        break;

                                    case "--dismissPluginManagerSecurityWarning":
                                        ConsoleUtil.WriteLine("Plugin manager has been enabled. USE AT YOUR OWN RISK!", ConsoleColor.Yellow);
                                        DismissPluginsSecurityWarning = true;
                                        break;

                                    case "--config":
                                        capture = CaptureArgs.ConfigPath;
                                        break;

                                    case "--logs":
                                        capture = CaptureArgs.LaLogsPath;
                                        break;

                                    case "--gameLogs":
                                        capture = CaptureArgs.GameLogsPath;
                                        break;

                                    case "--restartsLimit":
                                        capture = CaptureArgs.RestartsLimit;
                                        break;

                                    case "--restartsTimeWindow":
                                        capture = CaptureArgs.RestartsTimeWindow;
                                        break;

                                    case "--logLengthLimit":
                                        capture = CaptureArgs.LogLengthLimit;
                                        break;

                                    case "--logEntriesLimit":
                                        capture = CaptureArgs.LogEntriesLimit;
                                        break;

                                    case "--noTerminalTitle":
                                        _noTerminalTitle = true;
                                        break;

                                    case "--":
                                        capture = CaptureArgs.ArgsPassthrough;
                                        break;
                                }
                            break;

                        case CaptureArgs.ArgsPassthrough:
                            _gameArguments += $"\"{arg}\" ";
                            break;

                        case CaptureArgs.ConfigPath:
                            ConfigPath = arg;
                            capture = CaptureArgs.None;
                            break;

                        case CaptureArgs.LaLogsPath:
                            LaLogsPath = arg + Path.DirectorySeparatorChar;
                            capture = CaptureArgs.None;
                            break;

                        case CaptureArgs.GameLogsPath:
                            GameLogsPath = arg + Path.DirectorySeparatorChar;
                            capture = CaptureArgs.None;
                            break;

                        case CaptureArgs.RestartsLimit:
                            if (!int.TryParse(arg, out _restartsLimit) || _restartsLimit < -1)
                            {
                                _restartsLimit = 4;
                                ConsoleUtil.WriteLine("restartsLimit argument value must be an integer greater or equal to -1.", ConsoleColor.Red);
                            }
                            capture = CaptureArgs.None;
                            break;

                        case CaptureArgs.RestartsTimeWindow:
                            if (!int.TryParse(arg, out _restartsTimeWindow) || _restartsTimeWindow < 0)
                            {
                                _restartsTimeWindow = 480;
                                ConsoleUtil.WriteLine("restartsTimeWindow argument value must be an integer greater or equal to 0.", ConsoleColor.Red);
                            }
                            capture = CaptureArgs.None;
                            break;

                        case CaptureArgs.LogLengthLimit:
                        {
                            string a = arg.Replace("k", "000", StringComparison.Ordinal)
                                .Replace("M", "000000", StringComparison.Ordinal)
                                .Replace("G", "000000000", StringComparison.Ordinal)
                                .Replace("T", "000000000000", StringComparison.Ordinal);
                            if (!ulong.TryParse(a, out LogLengthLimit))
                            {
                                ConsoleUtil.WriteLine(
                                    "logLengthLimit argument value must be an integer greater or equal to 0.",
                                    ConsoleColor.Red);
                                LogLengthLimit = 25000000000;
                            }

                            capture = CaptureArgs.None;
                        }
                            break;

                        case CaptureArgs.LogEntriesLimit:
                        {
                            string a = arg.Replace("k", "000", StringComparison.Ordinal)
                                .Replace("M", "000000", StringComparison.Ordinal)
                                .Replace("G", "000000000", StringComparison.Ordinal)
                                .Replace("T", "000000000000", StringComparison.Ordinal);
                            if (!ulong.TryParse(a, out LogEntriesLimit))
                            {
                                ConsoleUtil.WriteLine(
                                    "logEntriesLimit argument value must be an integer greater or equal to 0.",
                                    ConsoleColor.Red);
                                LogEntriesLimit = 10000000000;
                            }

                            capture = CaptureArgs.None;
                        }
                            break;

                        default:
                            throw new ArgumentOutOfRangeException();
                    }
                }
            }

            if (ConfigPath != null)
            {
                CurrentConfigPath = ConfigPath;

                if (File.Exists(ConfigPath))
                    Configuration = Config.DeserializeConfig(await File.ReadAllLinesAsync(ConfigPath, Encoding.UTF8));
                else reconfigure = true;
            }
            else
            {
                CurrentConfigPath = Path.Combine(PathManager.GameUserDataRoot, "config", GamePort.ToString(), "config_localadmin.txt");
                if (File.Exists(CurrentConfigPath))
                    Configuration = Config.DeserializeConfig(await File.ReadAllLinesAsync(CurrentConfigPath, Encoding.UTF8));
                else
                {
                    CurrentConfigPath = Path.Combine(PathManager.GameUserDataRoot, "config", "config_localadmin_global.txt");
                    if (File.Exists(CurrentConfigPath))
                        Configuration = Config.DeserializeConfig(await File.ReadAllLinesAsync(CurrentConfigPath, Encoding.UTF8));
                    else
                        reconfigure = true;
                }
            }

            SetTerminalTitle();

            if (reconfigure)
                ConfigWizard.RunConfigWizard(useDefault);

            NoSetCursor |= Configuration!.LaNoSetCursor;
            DisableCursorManagementIfConsoleUnavailable();
            AutoFlush &= Configuration.LaLogAutoFlush;
            EnableLogging &= Configuration.EnableLaLogs;

            if (Configuration.EnableHeartbeat)
            {
                EnableGameHeartbeat = true;
                _heartbeatSpanMaxThreshold = Configuration.HeartbeatSpanMaxThreshold;
                _heartbeatRestartInSeconds = Configuration.HeartbeatRestartInSeconds;
                CurrentHeartbeatStatus = HeartbeatStatus.AwaitingFirstHeartbeat;
                HeartbeatStopwatch.Start();
                StartHeartbeatMonitoring();
            }

            InputQueue.Clear();

            if (_firstRun)
            {
                try
                {
                    SetupExitHandlers();
                }
                catch (Exception ex)
                {
                    ConsoleUtil.WriteLine(
                        $"Starting exit handlers threw {ex}. SCPSL Server will NOT be terminated when LocalAdmin closes!",
                        ConsoleColor.Yellow);
                }
            }

            if (_firstRun || _exit)
            {
                _exit = false;
                _firstRun = false;
                SetupKeyboardInput();
                StartCommandChannel();
            }

            ConfigureManagedActivation();
            RegisterCommands();
            SetupReader();

            // Fresh per-session player-count state, then arm the restart-when-empty watchdog.
            _playerProbe.ResetSession();
            _playerTracker.Reset();
            // Managed activation is best-effort around the session: an unreadable store, a failed
            // write or a hook error is reported and the game still starts. An exception escaping
            // Start would dispose this session and kill the child it just launched.
            ActivationResumeResult? activationResume = null;
            if (_activation != null)
            {
                try
                {
                    activationResume = await _activation.ResumeBeforeChildAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    activationResume = new ActivationResumeResult(true, "Managed activation resume failed: " + ex.Message, null);
                }
            }
            else if (_activationInitializationError != null)
            {
                activationResume = new ActivationResumeResult(true, _activationInitializationError, null);
            }

            StartRestartWhenEmptyPolicy();

            // Re-arm any one-shot restart intents carried over from a previous session.
            RearmPendingRestartIntent();

            _readerTask!.Start();

            // Managed activation reports problems but never keeps the game from starting.
            if (activationResume is { NeedsRepair: true } repair)
                ConsoleUtil.WriteLine($"Managed activation needs repair; starting the game anyway: {repair.Message}", ConsoleColor.Red);

            StartSession();
            if (_activation != null)
            {
                try
                {
                    await _activation.OnChildStartedAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ConsoleUtil.WriteLine($"Managed activation could not attach to this session; the game keeps running: {ex.Message}", ConsoleColor.Red);
                }
            }

            StartChildReadinessWatchdog();

            if (autoEula)
                ConsoleUtil.WriteLine("SCP: Secret Laboratory EULA (https://link.scpslgame.com/eula) was accepted by providing a startup argument or setting an environment variable.", ConsoleColor.Yellow);

            if (!EnableLogging)
                ConsoleUtil.WriteLine("Logging has been disabled.", ConsoleColor.Red);
            else if (!AutoFlush)
                ConsoleUtil.WriteLine("Logs Auto-Flush has been disabled.", ConsoleColor.Yellow);

            if (PrintControlMessages)
                ConsoleUtil.WriteLine("Printing control messages been enabled using startup argument.", ConsoleColor.Gray);

            if (NoSetCursor)
                ConsoleUtil.WriteLine("Cursor management has been disabled.", ConsoleColor.Gray);

            if (Configuration.LaDeleteOldLogs || Configuration.DeleteOldRoundLogs || Configuration.CompressOldRoundLogs)
                LogCleaner.Initialize();

            while (!_exit)
                Thread.Sleep(250);

            // If the game was terminated intentionally, then wait, otherwise no
            Exit(0, true); // After the readerTask is completed this will happen
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync($"LocalAdmin Crash {DateTime.UtcNow:yyyy-MM-ddTHH-mm-ssZ}.txt", ex.ToString());

            Logger.Log("|===| Exception |===|");
            Logger.Log(ex);
            Logger.Log("|===================|");
            Logger.Log("");
        }
    }

    /// <summary>
    /// Starts a session,
    /// if the session has already begun,
    /// then terminates it.
    /// </summary>
    private void StartSession()
    {
        // Terminate the game, if the game process is exists
        if (_gameProcess is { HasExited: false })
            TerminateGame();

        Menu();
        SetTerminalTitle();
        Logger.Initialize();

        ConsoleUtil.WriteLine($"Started new session on port {GamePort}.", ConsoleColor.DarkGreen);
        ConsoleUtil.WriteLine("Trying to start server...", ConsoleColor.Gray);

        RunPrelaunchLoaderCheck();
        InitializeChildReadinessWatchdog();

        SetupServer();

        while (Server!.ConsolePort == 0)
            Thread.Sleep(200);

        RunScpsl();
    }

    private static void Menu()
    {
        ConsoleUtil.Clear();
        ConsoleUtil.WriteLine($"SCP: Secret Laboratory - LocalAdmin v. {VersionString}", ConsoleColor.Cyan);
        ConsoleUtil.WriteLine(string.Empty, ConsoleColor.Cyan);
        ConsoleUtil.WriteLine("Licensed under The MIT License (use command \"license\" to get license text).", ConsoleColor.Cyan);
        ConsoleUtil.WriteLine("Copyright by Łukasz \"zabszk\" Jurczyk and KernelError, 2019 - 2026", ConsoleColor.Cyan);
        ConsoleUtil.WriteLine(string.Empty, ConsoleColor.Cyan);
        ConsoleUtil.WriteLine("Type 'help' to get list of available commands.", ConsoleColor.Cyan);
        ConsoleUtil.WriteLine(string.Empty, ConsoleColor.Cyan);
    }

    private static void SetupExitHandlers()
    {
        ProcessHandler.Handler.Setup();
        AppDomainHandler.Handler.Setup();

        if (OperatingSystem.IsWindows())
            WindowsHandler.Handler.Setup();
        else if (OperatingSystem.IsLinux())
        {
#if LINUX_SIGNALS
            UnixHandler.Handler.Setup();
#else
            ConsoleUtil.WriteLine("Invalid Linux build! Please download LocalAdmin from GitHub here: https://github.com/northwood-studios/LocalAdmin-V2/releases", ConsoleColor.Red);
#endif
        }
    }

    private void SetupServer()
    {
        Server = new TcpServer();
        Server.Received += (_, line) =>
        {
            if (!byte.TryParse(line.AsSpan(0, 1), NumberStyles.HexNumber, null, out var colorValue))
                colorValue = (byte)ConsoleColor.Gray;

            var stripped = line[1..];

            // The reply to a quiet probe (the `playercount` command) stays off the console and
            // log, but the tracker still needs the header line to complete the probe.
            if (_playerProbe.TrySuppressQuietReply(stripped, DateTime.UtcNow, out var quietTrackerLine))
            {
                if (quietTrackerLine != null)
                    OnConsoleLine(quietTrackerLine);
                return;
            }

            ConsoleUtil.WriteLine(stripped, (ConsoleColor)colorValue);

            // Fan out: feed the restart-when-empty tracker and the command-channel read-back.
            OnConsoleLine(stripped);
        };
        Server.Start();
    }

    private static void SetupKeyboardInput()
    {
        // LocalAdmin creates a fresh session object after a child-game restart, while a blocked
        // Console.ReadLine from the previous session may still exist. Keep exactly one reader for
        // the entire process. EOF (normal with systemd StandardInput=null) ends the pump instead
        // of spinning and the named-pipe command channel remains available.
        _keyboardInputPump ??= new ConsoleInputPump(
            Console.In,
            line => InputQueue.Enqueue(line),
            () => ConsoleUtil.WriteLine(
                "Standard input reached EOF; interactive keyboard input is disabled. The command channel remains available.",
                ConsoleColor.Gray),
            ex => ConsoleUtil.WriteLine(
                $"Standard input reader stopped: {ex.Message}. The command channel remains available.",
                ConsoleColor.Yellow));
        _keyboardInputPump.Start();
    }

    private static void StartCommandChannel()
    {
        if (Configuration is not { CommandChannelEnabled: true })
        {
            StopCommandChannel();
            return;
        }

        if (_commandChannel != null)
        {
            var configuredPipeName = CommandChannelServer.BuildPipeName(Configuration.CommandChannelPipeName, GamePort);
            if (string.Equals(_commandChannel.PipeName, configuredPipeName, StringComparison.Ordinal))
            {
                ConsoleUtil.OutputSink = line => _commandChannel?.Broadcast(line);
                return;
            }

            StopCommandChannel();
        }

        try
        {
            _commandChannel = new CommandChannelServer(
                Configuration.CommandChannelPipeName,
                GamePort,
                line => InputQueue.Enqueue(line));
            _commandChannel.Start();

            // Mirror displayed console output to connected pipe clients for read-back.
            ConsoleUtil.OutputSink = line => _commandChannel?.Broadcast(line);
        }
        catch (Exception ex)
        {
            ConsoleUtil.WriteLine($"Failed to start command channel: {ex.Message}. Continuing without it.", ConsoleColor.Yellow);
            _commandChannel?.Stop();
            _commandChannel = null;
            ConsoleUtil.OutputSink = null;
        }
    }

    private static void StopCommandChannel()
    {
        ConsoleUtil.OutputSink = null;
        _commandChannel?.Stop();
        _commandChannel = null;
    }

    private void StartRestartWhenEmptyPolicy()
    {
        if (Configuration is not { AutoRestartEmptyEnabled: true })
            return;

        // Cancel any watchdog left over from a previous session and start a fresh one bound
        // to this session's token, so a stale watchdog can never act on the new session.
        try { _policyCts?.Cancel(); }
        catch { /* ignore */ }
        _policyCts?.Dispose();
        _policyCts = new CancellationTokenSource();

        try
        {
            var policy = new RestartWhenEmptyPolicy(this, _playerTracker, RestartWhenEmptyOptions.FromConfig(Configuration));
            policy.Start(_policyCts.Token);
        }
        catch (Exception ex)
        {
            ConsoleUtil.WriteLine($"Failed to start restart-when-empty watchdog: {ex.Message}.", ConsoleColor.Yellow);
        }
    }

    private void SetupReader()
    {
        async void ReaderTaskMethod()
        {
            // _exit is STATIC and the next session resets it to false within milliseconds of a
            // scheduled restart. A reader polling every 65ms can miss that pulse entirely and
            // survive its own session's teardown, after which TWO readers race on the static
            // InputQueue and commands run against the dead session's state (observed live: a
            // zombie reader executed "ops ... arm" and silently claimed the immediate restart on
            // its closed session, stranding a managed activation). The instance-scoped
            // _processClosing flag never resets, so it pins this reader to this session.
            while (!_exit && !_processClosing)
            {
                if (!InputQueue.TryDequeue(out var input))
                {
                    await Task.Delay(65);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(input))
                    continue;

                // The command-channel client anchors on this echo, so a machine-polled command
                // keeps it for the channel but not for the console window or the log.
                if (CommandService.GetCommandByName(input.Split(' ')[0]) is { EchoToChannelOnly: true })
                    ConsoleUtil.WriteChannelOnly($">>> {input}");
                else
                    EchoInput(input);

                if (!_processRefreshFail && _gameProcess != null)
                {
                    try
                    {
                        if (_gameProcess.HasExited)
                        {
                            ConsoleUtil.WriteLine("Failed to send command - the game process was terminated...", ConsoleColor.Red);
                            _exit = true;
                            continue;
                        }
                    }
                    catch
                    {
                        _processRefreshFail = true;
                    }
                }

                var split = input.Split(' ');

                if (split.Length == 0) continue;
                var name = split[0].ToUpperInvariant();

                var command = CommandService.GetCommandByName(name);

                if (command != null)
                {
                    command.Execute(split.Skip(1).ToArray());
                    if (!command.SendToGame) continue;
                }

                var exit = false;

                if (input.Equals("exit", StringComparison.OrdinalIgnoreCase) || input.StartsWith("exit ", StringComparison.OrdinalIgnoreCase) || input.Equals("quit", StringComparison.OrdinalIgnoreCase) || input.StartsWith("quit ", StringComparison.OrdinalIgnoreCase) || input.Equals("stop", StringComparison.OrdinalIgnoreCase) || input.StartsWith("stop ", StringComparison.OrdinalIgnoreCase))
                {
                    ClaimExitAction(ShutdownAction.SilentShutdown);
                    exit = true;
                }

                if (Server is { Connected: true } server)
                {
                    // Correlate a manually typed "players" command with its list reply so the
                    // tracker accepts it (unsolicited list-shaped lines are untrusted).
                    if (name == "PLAYERS")
                        RequestPlayerCountRefresh();
                    else
                        server.WriteLine(input);
                }
                else
                    ConsoleUtil.WriteLine("Failed to send command - connection to server process hasn't been established yet.", ConsoleColor.Yellow);

                if (!exit)
                    continue;

                await Task.Delay(100);
                _exit = true;
            }
        }

        _readerTask = new Task(ReaderTaskMethod);
    }

    private static void DisableCursorManagementIfConsoleUnavailable()
    {
        if (NoSetCursor)
            return;

        if (Console.IsOutputRedirected || !CanUseConsoleCursor())
            NoSetCursor = true;
    }

    private static bool CanUseConsoleCursor()
    {
        try
        {
            _ = Console.CursorTop;
            _ = Console.WindowWidth;
            return true;
        }
        catch (Exception ex) when (IsConsoleCursorUnavailable(ex))
        {
            return false;
        }
    }

    private static void EchoInput(string input)
    {
        if (TryEchoInputAtCurrentCursor(input))
            return;

        ConsoleUtil.WriteLine($">>> {input}", ConsoleColor.DarkMagenta, -1);
    }

    private static bool TryEchoInputAtCurrentCursor(string input)
    {
        if (NoSetCursor)
            return false;

        var wroteInput = false;

        try
        {
            var currentLineCursor = Console.CursorTop;
            if (currentLineCursor <= 0)
                return false;

            var windowWidth = Console.WindowWidth;
            Console.SetCursorPosition(0, currentLineCursor - 1);
            ConsoleUtil.WriteLine($"{string.Empty.PadLeft(windowWidth)}>>> {input}", ConsoleColor.DarkMagenta, -1);
            wroteInput = true;
            Console.SetCursorPosition(0, currentLineCursor);
            return true;
        }
        catch (Exception ex) when (IsConsoleCursorUnavailable(ex))
        {
            NoSetCursor = true;
            return wroteInput;
        }
    }

    private static bool IsConsoleCursorUnavailable(Exception ex)
    {
        return ex is IOException or PlatformNotSupportedException or InvalidOperationException or ArgumentOutOfRangeException;
    }

    private void RunScpsl()
    {
        if (ServerApplicationLocator.TryLocate(
                _scpslExecutable,
                Configuration!.ServerApplicationPath,
                CurrentConfigPath,
                out var serverApplication,
                out var attemptedPaths))
        {
            ConsoleUtil.WriteLine("Executing: " + serverApplication!.ExecutablePath, ConsoleColor.DarkGreen);
            ConsoleUtil.WriteLine("Server application source: " + serverApplication.Source, ConsoleColor.DarkGreen);
            ConsoleUtil.WriteLine("Server working directory: " + serverApplication.WorkingDirectory, ConsoleColor.DarkGreen);

            var printStd = Configuration.LaShowStdoutStderr || _stdPrint;
            var redirectStreams =
                Configuration.LaLogStdoutStderr || printStd;

            var extraArgs = string.Empty;

            if (_noTrueColor || !Configuration.EnableTrueColor)
                extraArgs = " -disableAnsiColors";

            if (EnableGameHeartbeat)
                extraArgs += " -heartbeat";

            var startInfo = new ProcessStartInfo
            {
                FileName = serverApplication.ExecutablePath,
                Arguments =
                    $"-batchmode -nographics -txbuffer {Configuration.SlToLaBufferSize} -rxbuffer {Configuration.LaToSlBufferSize} -port{GamePort} -console{Server!.ConsolePort} -id{Environment.ProcessId}{extraArgs} {_gameArguments}",
                WorkingDirectory = serverApplication.WorkingDirectory,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            _gameProcess = Process.Start(startInfo);

            _processId = _gameProcess!.Id;
            SetTerminalTitle();

            ConsoleUtil.WriteLine("Game process started with PID: " + _processId, ConsoleColor.DarkGreen);

            _gameProcess!.OutputDataReceived += (_, args) =>
            {
                if (!redirectStreams || string.IsNullOrWhiteSpace(args.Data))
                    return;

                ObserveLoaderFaultLine(args.Data);
                ConsoleUtil.WriteLine("[STDOUT] " + args.Data, ConsoleColor.Gray,
                    log: Configuration.LaLogStdoutStderr,
                    display: printStd);
            };

            _gameProcess!.ErrorDataReceived += (_, args) =>
            {
                if (!redirectStreams || string.IsNullOrWhiteSpace(args.Data))
                    return;

                ObserveLoaderFaultLine(args.Data);
                ConsoleUtil.WriteLine("[STDERR] " + args.Data, ConsoleColor.DarkMagenta,
                    log: Configuration.LaLogStdoutStderr,
                    display: printStd);
            };

            _gameProcess!.BeginOutputReadLine();
            _gameProcess!.BeginErrorReadLine();

            _gameProcess!.Exited += (_, _) =>
            {
                try
                {
                    if (_gameProcess is { HasExited: false })
                    {
                        ConsoleUtil.WriteLine("Game process exited and has been killed.", ConsoleColor.Gray);
                        _gameProcess.Kill();
                    }
                    else ConsoleUtil.WriteLine("Game process exited and has been killed, no need to kill it.", ConsoleColor.Gray);
                }
                catch (Exception e)
                {
                    ConsoleUtil.WriteLine($"Game process exited and has been killed, can't kill it: {e.Message}.", ConsoleColor.Gray);
                }

                if (_processClosing)
                    return;

                try
                {
                    // Only an unplanned exit is readiness evidence. A shutdown or restart chosen by an
                    // operator or by the game keeps its action; the activation resumes next session.
                    if (ExitAction == ShutdownAction.Crash &&
                        _activation?.OnChildExitedAsync().GetAwaiter().GetResult() is true)
                        ClaimExitAction(ShutdownAction.Restart);
                }
                catch (Exception ex)
                {
                    ConsoleUtil.WriteLine($"Failed to record managed activation child exit: {ex.Message}", ConsoleColor.Red);
                }

                // The game restarting itself (native rnr at round end, restart_after_rounds, or a
                // LocalAdmin-sent rnr+restart) is the edge a pending next-round/immediate
                // activation waits for: commit it so the relaunch applies the staged files.
                if (ExitAction == ShutdownAction.Restart && _activation != null)
                {
                    try
                    {
                        if (_activation.CommitPendingForRestartExitAsync().GetAwaiter().GetResult())
                            ConsoleUtil.WriteLine("Game restart observed; the pending managed activation applies on relaunch.", ConsoleColor.Cyan);
                    }
                    catch (Exception ex)
                    {
                        ConsoleUtil.WriteLine($"Failed to commit the pending managed activation for this restart: {ex.Message}", ConsoleColor.Red);
                    }
                }

                switch (ExitAction)
                {
                    case ShutdownAction.Crash:
                        ConsoleUtil.WriteLine("The game process has been terminated...", ConsoleColor.Red);
                        Exit(0, true);
                        break;

                    case ShutdownAction.Shutdown:
                        Exit(0, true);
                        break;

                    case ShutdownAction.SilentShutdown:
                        Exit(0);
                        break;

                    case ShutdownAction.Restart:
                        Exit(0, false, true);
                        break;

                    default:
                        throw new ArgumentOutOfRangeException();
                }
            };

            _gameProcess!.EnableRaisingEvents = true;
        }
        else
        {
            ConsoleUtil.WriteLine("Failed - Server application could not be located!", ConsoleColor.Red);
            ConsoleUtil.WriteLine("Attempted server application paths:", ConsoleColor.Red);

            foreach (var attemptedPath in attemptedPaths)
                ConsoleUtil.WriteLine("- " + attemptedPath, ConsoleColor.Red);

            ClaimExitAction(ShutdownAction.Shutdown);

            if (OperatingSystem.IsWindows())
                Exit((int)WindowsErrorCode.ERROR_FILE_NOT_FOUND, true);
            else if (OperatingSystem.IsLinux())
                Exit((int)UnixErrorCode.ERROR_FILE_NOT_FOUND, true);
            else
                Exit(1);
        }
    }

    private void RegisterCommands()
    {
        CommandService.RegisterCommand(new HeartbeatCancelCommand());
        CommandService.RegisterCommand(new HeartbeatControlCommand());
        CommandService.RegisterCommand(new RestartCommand());
        CommandService.RegisterCommand(new RestartWhenCommand());
        CommandService.RegisterCommand(new PlayerCountCommand());
        CommandService.RegisterCommand(new HealthCommand());
        CommandService.RegisterCommand(new ForceRestartCommand());
        CommandService.RegisterCommand(new HelpCommand());
        CommandService.RegisterCommand(new LicenseCommand());
        CommandService.RegisterCommand(new ResaveCommand());
        CommandService.RegisterCommand(new PluginManagerCommand());
        CommandService.RegisterCommand(new LaCfgCommand());
        CommandService.RegisterCommand(new ExitCommand());
        if (_activation != null)
            CommandService.RegisterCommand(new OpsCommand(_activation));
    }

    private static void ReadInput(Func<string?, bool> checkInput, Action validInputAction, Action invalidInputAction)
    {
        var input = Console.ReadLine();

        while (!checkInput(input))
        {
            invalidInputAction();

            input = Console.ReadLine();
        }

        validInputAction();
    }

    /// <summary>
    ///     Terminates the game.
    /// </summary>
    private void TerminateGame()
    {
        Server?.Stop();
        if (_gameProcess is { HasExited: false })
            _gameProcess.Kill();
    }

    /// <summary>
    ///     Terminates the game and console.
    /// </summary>
    public void Exit(int code = -1, bool waitForKey = false, bool restart = false)
    {
        lock (this)
        {
            if (_processClosing)
                return;

            _exit = true;
            _processClosing = true;

            // Stop this session's restart-when-empty watchdog so it cannot act on the next
            // session (which resets the static _exit flag back to false).
            try { _policyCts?.Cancel(); }
            catch { /* ignore */ }
            try { _readinessWatchdogCts?.Cancel(); }
            catch { /* ignore */ }
            if (_readinessWatchdog != null)
                Volatile.Write(ref _consecutiveReadinessRestarts, _readinessWatchdog.ConsecutiveRestarts);
            RestartIntents.StopForSessionEnd();
            _activation?.StopForSessionEnd();

            LogCleaner.Abort();
            Logger.EndLogging();
            TerminateGame(); // Forcefully terminating the process
            _gameProcess?.Dispose();

            try
            {
                if (_readerTask is { IsCompleted: true })
                    _readerTask?.Dispose();
            }
            catch
            {
                //Ignore
            }

            try
            {
                if (_heartbeatMonitoringTask is { IsCompleted: true })
                    _heartbeatMonitoringTask?.Dispose();
            }
            catch
            {
                //Ignore
            }

            if (restart || ExitAction == ShutdownAction.Restart)
            {
                _ignoreNextRestart = true;
                return;
            }

            if (ExitAction == ShutdownAction.Crash && Configuration is { RestartOnCrash: true })
                return;

            // Real process termination (not a restart): tear down the process-wide channel.
            StopCommandChannel();

            if (waitForKey && ExitAction != ShutdownAction.SilentShutdown)
            {
                ConsoleUtil.WriteLine("Press any key to close...", ConsoleColor.DarkGray);
                Console.ReadKey(true);
            }

            Environment.Exit(code);
        }
    }

    /// <summary>
    ///     Releases resources used by the program
    /// </summary>
    public void Dispose()
    {
        Exit(0);
        GC.SuppressFinalize(this);
    }

    internal async Task LoadJsonOrTerminate()
    {
        try
        {
            if (!Directory.Exists(PathManager.ConfigPath))
                Directory.CreateDirectory(PathManager.ConfigPath);

            if (!File.Exists(PathManager.InternalJsonDataPath))
            {
                DataJson = new DataJson();
                await SaveJsonOrTerminate();
            }
            else
            {
                DataJson = await JsonFile.Load<DataJson>(PathManager.InternalJsonDataPath);
                JsonFile.UnlockFile(PathManager.InternalJsonDataPath);

                if (DataJson == null)
                {
                    ConsoleUtil.WriteLine("Json file is corrupted! Terminating LocalAdmin. If the issue persists, please delete the file and restart LocalAdmin.", ConsoleColor.Red);
                    Terminate();
                }
            }

            if (_previousPat != DataJson!.GitHubPersonalAccessToken)
            {
                _previousPat = DataJson.GitHubPersonalAccessToken;
                PluginInstaller.RefreshPat();
            }
        }
        catch (Exception e)
        {
            ConsoleUtil.WriteLine($"Failed to read JSON config file: {e.Message}", ConsoleColor.Red);
            DataJson = null;
            Terminate();
            throw;
        }
    }

    internal async Task SaveJsonOrTerminate()
    {
        if (!(await DataJson!.TrySave(PathManager.InternalJsonDataPath)))
            Terminate();
    }

    private void Terminate()
    {
        ClaimExitAction(ShutdownAction.SilentShutdown);
        Exit(1);
    }

    internal static void HandleExitSignal()
    {
        Console.WriteLine("exit");
        InputQueue.Enqueue("exit");
    }

    /// <summary>
    /// Best-effort request for a fresh authoritative player count: sends the <c>players</c> command
    /// to the game console (its "List of players (N):" reply is parsed by PlayerCountTracker).
    /// No-op if the console connection is not up yet.
    /// </summary>
    public void RequestPlayerCountRefresh()
    {
        _ = _playerProbe.ProbeAsync(TimeSpan.FromSeconds(10)).ContinueWith(
            static _ => { },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal Task<PlayerProbeResult> ProbePlayersAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => _playerProbe.ProbeAsync(timeout, cancellationToken);

    /// <summary>
    /// As <see cref="ProbePlayersAsync"/>, but the game's reply to the poll is kept off the console
    /// and log. A poll another caller already has in flight is shared and keeps its printing.
    /// </summary>
    internal Task<PlayerProbeResult> ProbePlayersQuietAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => _playerProbe.ProbeQuietAsync(timeout, cancellationToken);

    Task<PlayerProbeResult> IActivationHost.ProbePlayersAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        ProbePlayersAsync(timeout, cancellationToken);

    private bool SendPlayersProbe() => Server is { Connected: true } server && server.WriteLine("players");

    // A graceful restart has already been committed (someone owns the ShutdownAction.Restart and its
    // retry/force fallback). Arming a new one-shot now must be refused so it cannot cancel the live
    // watchdog that owns that fallback - the intent would re-arm in the next session anyway.
    public bool RestartInProgress => DisableExitActionSignals && ExitAction == ShutdownAction.Restart;

    /// <summary>IRestartHost: quick (lock-free) shutdown check for pre-arm validation.</summary>
    public bool IsShuttingDown => _processClosing || _exit;

    /// <summary>IRestartHost: re-checks shutdown state under the lifecycle lock (arm/teardown race).</summary>
    public bool ConfirmNotShuttingDown()
    {
        lock (this)
            return !_processClosing && !_exit;
    }

    /// <summary>
    /// Claims a native game restart and, when committed, arms a background force-fallback so a stalled
    /// <c>rnr</c> then <c>restart</c> sequence is still forced after ~60s. The fallback is bound to
    /// THIS session via the
    /// instance <see cref="_processClosing"/> flag - a fresh session gets a fresh instance - so it
    /// can never act on a later session. Returns true iff a Restart was actually claimed.
    /// </summary>
    public bool TryScheduleGracefulRestart(string reason)
    {
        if (!RequestScheduledRestart(reason) || ExitAction != ShutdownAction.Restart)
            return false;

        ArmRestartFallback(reason);
        return true;
    }

    private void ArmRestartFallback(string reason)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);

                // If this session hasn't started tearing down, the native restart stalled - force it.
                if (!_processClosing)
                    ForceScheduledRestart($"{reason}; native restart stalled");
            }
            catch { /* fallback is best-effort; never surface */ }
        });
    }

    /// <summary>
    /// Atomically reserves this session's lifecycle for a managed activation and commits the
    /// durable pending -&gt; activating transition before asking the game to exit. Holding the
    /// lifecycle lock across the record commit prevents an unrelated crash/shutdown from winning
    /// between those two operations; if another exit already owns the session, the record remains
    /// pending and can be re-armed later.
    /// </summary>
    public bool TryScheduleManagedActivationRestart(string reason, Func<bool> commitActivation)
    {
        lock (this)
        {
            if (_processClosing || _exit || DisableExitActionSignals)
                return false;
            try
            {
                if (_gameProcess is not { HasExited: false })
                    return false;
            }
            catch
            {
                return false;
            }
            if (!commitActivation())
                return false;

            if (!RequestScheduledRestart(reason) || ExitAction != ShutdownAction.Restart)
                return false;
        }

        // Like any scheduled restart, a stalled native sequence is forced after the fallback delay
        // instead of leaving the session claimed with the activation half-committed.
        ArmRestartFallback(reason);
        return true;
    }

    /// <summary>Re-arms a one-shot restart intent carried over from a previous in-process session.</summary>
    private void RearmPendingRestartIntent() => RestartIntents.RearmForNewSession(this, _playerTracker);

    /// <summary>
    /// Called from the TCP loop on every RoundRestart control byte. Skips the session's initial
    /// round, then forwards real round transitions to the restart-intent manager.
    /// </summary>
    internal void NotifyRoundRestart()
    {
        // A round that restarted without the game exiting proves the native rnr flag was not
        // armed at that edge, whatever LocalAdmin believed.
        _nativeRnr.ObserveRoundRestart();
        if (!_sawInitialRoundRestart)
        {
            _sawInitialRoundRestart = true;
            return;
        }

        RestartIntents.NotifyRoundRestart(this, _playerTracker);
        _activation?.NotifyRoundRestart();
    }

    /// <summary>
    /// Performs or retries a native game restart (<c>rnr</c> followed by <c>restart</c>) for an automated trigger.
    /// The storm-guard bypass (<see cref="_ignoreNextRestart"/>) is NOT armed here: Exit()
    /// already sets it atomically under its lifecycle lock at the moment it commits to a
    /// ShutdownAction.Restart, so arming early would let an interleaving crash/shutdown
    /// consume the bypass for the wrong restart. The Program loop relaunches via Restart.
    /// </summary>
    internal bool RequestScheduledRestart(string reason)
    {
        // Coordinate with Exit() via the same lifecycle lock. If the process is already
        // closing (a real shutdown/crash won the race, or a stale watchdog from a previous
        // session fired late), the restart request is already terminal from the caller's
        // perspective - we must not resurrect or re-target a teardown.
        lock (this)
        {
            if (_processClosing || _exit)
                return true;

            // Defer to any authoritative exit decision already in flight. The heartbeat
            // crash path, the console exit/quit/stop handler, and Terminate() all set
            // DisableExitActionSignals=true the instant they claim the shutdown (heartbeat
            // does so just before setting _exit, leaving a tiny window where _exit is still
            // false). If that flag is already set, something else owns the exit - we must NOT
            // overwrite its ExitAction (which would, e.g., misclassify a crash as a graceful
            // restart and wrongly arm the storm-guard bypass).
            if (DisableExitActionSignals && ExitAction != ShutdownAction.Restart)
                return false;

            var firstRequest = !DisableExitActionSignals || ExitAction != ShutdownAction.Restart;

            DisableExitActionSignals = true;
            ExitAction = ShutdownAction.Restart;

            ConsoleUtil.WriteLine(
                firstRequest
                    ? $"Scheduled restart requested ({reason})."
                    : $"Scheduled restart retry requested ({reason}).",
                ConsoleColor.Cyan);

            var server = Server;
            if (server is { Connected: true })
            {
                // rnr is a toggle: the tracker sends it only when the flag is not already armed,
                // so an operator's pending native restart is never flipped off by accident.
                if (_nativeRnr.TrySendRestartSequence(server.WriteLine))
                    return true;

                ConsoleUtil.WriteLine(
                    "Scheduled restart could not send the native rnr/restart command sequence; falling back to LocalAdmin-controlled restart.",
                    ConsoleColor.Yellow);
            }

            // No live game connection, or the native command sequence could not be sent: unblock
            // the main loop; the ExitAction.Restart path will terminate the game and relaunch.
            _exit = true;
            return true;
        }
    }

    /// <summary>
    /// Forces a scheduled restart after the native game restart failed to
    /// complete. This keeps the same restart-storm guard bypass semantics as
    /// <see cref="RequestScheduledRestart"/>.
    /// </summary>
    internal bool ForceScheduledRestart(string reason)
    {
        lock (this)
        {
            if (_processClosing || _exit)
                return true;

            if (DisableExitActionSignals && ExitAction != ShutdownAction.Restart)
                return false;

            DisableExitActionSignals = true;
            ExitAction = ShutdownAction.Restart;

            ConsoleUtil.WriteLine($"Scheduled restart fallback forcing game process termination ({reason}).", ConsoleColor.Yellow);
        }

        CommitPendingActivationForRestart();
        Exit(0, restart: true);
        return true;
    }

    /// <summary>
    /// A forced restart is the edge a queued next-round/immediate activation waits for. Commit it
    /// now so the relaunch applies it, instead of re-arming it for a second restart later.
    /// Best-effort: the restart never depends on the record write.
    /// </summary>
    internal void CommitPendingActivationForRestart()
    {
        try
        {
            if (_activation?.CommitPendingForRestartExitAsync().GetAwaiter().GetResult() is true)
                ConsoleUtil.WriteLine("This restart applies the pending managed activation on relaunch.", ConsoleColor.Cyan);
        }
        catch (Exception ex)
        {
            ConsoleUtil.WriteLine($"Could not commit the pending managed activation for this restart: {ex.Message}", ConsoleColor.Yellow);
        }
    }

    private void ClaimHeartbeatRestart()
    {
        lock (this)
        {
            if (_processClosing || _exit)
                return;

            if (!DisableExitActionSignals)
            {
                DisableExitActionSignals = true;
                ExitAction = ShutdownAction.Crash;
            }

            _exit = true;
        }
    }

    internal bool TryApplyGameExitAction(ShutdownAction action)
    {
        // The control byte reports the game's StopNextRound flag even after LocalAdmin has
        // claimed the exit action; the tracker must keep following it.
        _nativeRnr.ObserveExitAction(action);
        lock (this)
        {
            if (DisableExitActionSignals)
                return false;

            ExitAction = action;
            return true;
        }
    }

    internal void ClaimExitAction(ShutdownAction action)
    {
        lock (this)
        {
            if (_processClosing)
                return;

            DisableExitActionSignals = true;
            ExitAction = action;
        }
    }

    internal void OnConsoleLine(string strippedLine)
    {
        // Feed the player-count tracker (restart-when-empty). The command-channel read-back
        // is driven separately via ConsoleUtil.OutputSink so it also captures LocalAdmin's
        // own console output (help, errors, the ">>> input" echo), not just game lines.
        try
        {
            _playerTracker.ProcessConsoleLine(strippedLine, DateTime.UtcNow, out var acceptedPlayersReply);
            if (acceptedPlayersReply.HasValue)
                _playerProbe.AcceptReply(acceptedPlayersReply.Value, DateTime.UtcNow);
            _nativeRnr.ObserveConsoleLine(strippedLine);
            ObserveLoaderFaultLine(strippedLine);
        }
        catch
        {
            // tracker must never break console output
        }
    }

    bool IActivationHost.EnsureNativeRestartNextRoundArmed()
    {
        var server = Server;
        return server is { Connected: true } && _nativeRnr.EnsureArmed(server.WriteLine);
    }

    bool IActivationHost.DisarmNativeRestartNextRoundIfOwned()
    {
        var server = Server;
        return server is { Connected: true } && _nativeRnr.DisarmIfOwned(server.WriteLine);
    }

    string IActivationHost.DescribeNativeRestartNextRound() => _nativeRnr.Describe();

    internal void NotifyIdleEnter()
    {
        _playerTracker.NotifyIdleEnter();
        // The game's own "no players" signal is the only empty-server trigger for restart intents;
        // LocalAdmin never polls the player list to find out.
        RestartIntents.NotifyIdleEnter(this, _playerTracker);
        _activation?.NotifyIdleEnter();
    }

    internal void NotifyIdleExit() => _playerTracker.NotifyIdleExit();

    bool IActivationHost.GameProcessRunning => _gameProcess is { HasExited: false };

    bool IActivationHost.GameConsoleConnected => Server is { Connected: true };

    // hbctrl can disable monitoring for the session; HandleHeartbeat then ignores every heartbeat.
    bool IActivationHost.HeartbeatMonitoringAvailable =>
        EnableGameHeartbeat && CurrentHeartbeatStatus != HeartbeatStatus.Disabled;

    bool IActivationHost.StartupHeartbeatReady =>
        EnableGameHeartbeat && CurrentHeartbeatStatus == HeartbeatStatus.Active;

    bool? IActivationHost.IsGameUdpPortBound(out string? unavailableReason) => IsGameUdpPortBound(out unavailableReason);

    void IActivationHost.ForceActivationSessionRestart(string reason) => ForceScheduledRestart(reason);

    bool IChildReadinessHost.GameProcessRunning => _gameProcess is { HasExited: false };

    int? IChildReadinessHost.GameProcessId => _gameProcess is { HasExited: false } p ? p.Id : _processId;

    bool IChildReadinessHost.GameConsoleConnected => Server is { Connected: true };

    bool IChildReadinessHost.HeartbeatMonitoringAvailable =>
        EnableGameHeartbeat && CurrentHeartbeatStatus != HeartbeatStatus.Disabled;

    bool IChildReadinessHost.StartupHeartbeatReady =>
        EnableGameHeartbeat && CurrentHeartbeatStatus == HeartbeatStatus.Active;

    bool IChildReadinessHost.IsActivationVerifying => _activation?.IsVerificationActive is true;

    bool? IChildReadinessHost.IsGameUdpPortBound(out string? unavailableReason) => IsGameUdpPortBound(out unavailableReason);

    Task<PlayerProbeResult> IChildReadinessHost.ProbePlayersQuietAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        ProbePlayersQuietAsync(timeout, cancellationToken);

    bool IChildReadinessHost.ForceWatchdogRestart(string reason)
    {
        if (_readinessWatchdog != null)
            Volatile.Write(ref _consecutiveReadinessRestarts, _readinessWatchdog.ConsecutiveRestarts);
        return ForceScheduledRestart(reason);
    }

    void IChildReadinessHost.LogInfo(string message) => ConsoleUtil.WriteLine(message, ConsoleColor.DarkGreen);

    void IChildReadinessHost.LogWarning(string message) => ConsoleUtil.WriteLine(message, ConsoleColor.Yellow);

    void IChildReadinessHost.LogError(string message) => ConsoleUtil.WriteLine(message, ConsoleColor.Red);

    internal ChildReadinessSnapshot GetChildHealthSnapshot()
    {
        var watchdog = _readinessWatchdog;
        if (watchdog != null)
            return watchdog.GetSnapshot();

        var udp = IsGameUdpPortBound(out _);
        return new ChildReadinessSnapshot
        {
            State = "starting",
            Ok = false,
            Detail = "child readiness watchdog has not initialized yet",
            ChildPid = _processId,
            ProcessRunning = _gameProcess is { HasExited: false },
            ConsoleConnected = Server is { Connected: true },
            HeartbeatReady = !EnableGameHeartbeat || CurrentHeartbeatStatus == HeartbeatStatus.Active,
            UdpBound = udp,
            LastPlayers = null,
            ConsecutiveWatchdogRestarts = Volatile.Read(ref _consecutiveReadinessRestarts),
            LastLoaderFault = null,
            InaccessiblePaths = _lastPrelaunchReport?.InaccessiblePaths ?? Array.Empty<string>(),
            NestedPluginDlls = _lastPrelaunchReport?.NestedPluginDlls ?? Array.Empty<string>(),
            PrelaunchHealed = _lastPrelaunchReport?.Healed ?? false,
            ObservedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };
    }

    private void RunPrelaunchLoaderCheck()
    {
        _lastPrelaunchReport = null;
        if (Configuration is not { PrelaunchLoaderCheckEnabled: true })
            return;

        try
        {
            var report = LoaderPrelaunchCheck.RunAsync(
                PathManager.GameUserDataRoot,
                GamePort,
                Configuration.PrelaunchPermissionHelper).GetAwaiter().GetResult();
            _lastPrelaunchReport = report;

            if (report.HelperAttempted)
            {
                if (report.Healed)
                {
                    ConsoleUtil.WriteLine(
                        "[PrelaunchCheck] Permission helper repaired inaccessible LabAPI paths before game launch.",
                        ConsoleColor.DarkGreen);
                }
                else
                {
                    ConsoleUtil.WriteLine(
                        $"[PrelaunchCheck] Permission helper ran (ok={report.HelperSucceeded}) but {report.InaccessiblePaths.Count} path(s) remain inaccessible: {report.HelperMessage ?? "no output"}",
                        ConsoleColor.Red);
                }
            }
            else if (!string.IsNullOrWhiteSpace(report.HelperMessage))
            {
                ConsoleUtil.WriteLine($"[PrelaunchCheck] {report.HelperMessage}", ConsoleColor.Yellow);
            }

            if (report.InaccessiblePaths.Count > 0)
            {
                ConsoleUtil.WriteLine(
                    $"[PrelaunchCheck] WARNING: {report.InaccessiblePaths.Count} LabAPI path(s) are inaccessible to this service account (first: '{report.InaccessiblePaths[0]}').",
                    ConsoleColor.Red);
            }

            if (report.NestedPluginDlls.Count > 0)
            {
                ConsoleUtil.WriteLine(
                    $"[PrelaunchCheck] WARNING: {report.NestedPluginDlls.Count} nested plugin DLL(s) found under plugin subdirectories (first: '{report.NestedPluginDlls[0]}'). Keep backups outside LabAPI/plugins.",
                    ConsoleColor.Yellow);
            }
        }
        catch (Exception ex)
        {
            ConsoleUtil.WriteLine($"[PrelaunchCheck] Loader-access scan failed: {ex.Message}", ConsoleColor.Yellow);
        }
    }

    private void InitializeChildReadinessWatchdog()
    {
        var cfg = Configuration ?? new Config();
        var options = new ChildReadinessWatchdogOptions
        {
            Enabled = cfg.ChildReadinessWatchdogEnabled,
            ReadinessTimeout = TimeSpan.FromSeconds(cfg.ChildReadinessTimeoutSeconds),
            MaxConsecutiveRestarts = cfg.ChildReadinessMaxRestarts,
            SteadyUdpGrace = TimeSpan.FromSeconds(cfg.ChildSteadyUdpGraceSeconds),
            Lane = cfg.OpsLane,
            Port = GamePort,
            AlertCommand = cfg.HealthAlertCommand
        };

        _readinessWatchdog = new ChildReadinessWatchdog(
            this,
            options,
            _lastPrelaunchReport,
            Volatile.Read(ref _consecutiveReadinessRestarts));
    }

    private void StartChildReadinessWatchdog()
    {
        var watchdog = _readinessWatchdog;
        if (watchdog == null || Configuration is not { ChildReadinessWatchdogEnabled: true })
            return;

        _readinessWatchdogCts?.Dispose();
        _readinessWatchdogCts = new CancellationTokenSource();
        var token = _readinessWatchdogCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await watchdog.RunAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                ConsoleUtil.WriteLine($"[HealthWatchdog] Unexpected watchdog error: {ex.Message}", ConsoleColor.Yellow);
            }
            finally
            {
                Volatile.Write(ref _consecutiveReadinessRestarts, watchdog.ConsecutiveRestarts);
            }
        }, token);
    }

    private void ObserveLoaderFaultLine(string line)
    {
        var watchdog = _readinessWatchdog;
        if (watchdog == null || string.IsNullOrWhiteSpace(line))
            return;

        if (line.Contains("[SCPSL-PATCH] Fatal PluginLoader.Initialize", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("UnauthorizedAccessException", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Skipping inaccessible directory", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("LabApi.Loader.PluginLoader.LoadAllPlugins", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("LabApi.Loader.PluginLoader.Initialize", StringComparison.OrdinalIgnoreCase))
        {
            watchdog.ObserveLoaderFault(line);
        }
    }

    // A failed read is reported as unobservable, never as "not bound": readiness must not treat a
    // broken observer as evidence against a healthy game.
    private static bool? IsGameUdpPortBound(out string? unavailableReason)
    {
        try
        {
            unavailableReason = null;
            return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveUdpListeners()
                .Any(endpoint => endpoint.Port == GamePort);
        }
        catch (Exception ex)
        {
            unavailableReason = DescribeUnavailableObservation(ex);
            return null;
        }
    }

    private static string DescribeUnavailableObservation(Exception ex)
    {
        const int maxLength = 120;
        var message = ex.Message.Split('\n', 2)[0].Trim();
        var reason = message.Length == 0 ? ex.GetType().Name : $"{ex.GetType().Name}: {message}";
        return reason.Length <= maxLength ? reason : reason[..(maxLength - 3)] + "...";
    }

    private void ConfigureManagedActivation()
    {
        _activation = null;
        _activationInitializationError = null;
        if (Configuration == null || !Configuration.UsesManagedActivation)
            return;

        try
        {
            var store = new ActivationRecordStore(Configuration.OpsStateRoot, Configuration.OpsLane);
            var hooks = new ActivationHookRunner(Configuration.OpsCliPath);
            _activation = new ActivationCoordinator(store, hooks, this, _playerTracker);
        }
        catch (Exception ex)
        {
            _activationInitializationError = "Managed activation configuration is invalid: " + ex.Message;
        }
    }

    internal bool ManagedActivationBlocksRestartIntent(out string state)
    {
        state = string.Empty;
        if (_activation == null)
            return false;

        try
        {
            var record = _activation.GetStatusAsync().GetAwaiter().GetResult();
            if (record == null || record.State == ActivationStates.Verified)
                return false;
            state = record.State;
            return true;
        }
        catch
        {
            state = "unreadable";
            return true;
        }
    }

    internal void HandleHeartbeat()
    {
        switch (CurrentHeartbeatStatus)
        {
            case HeartbeatStatus.Disabled when EnableGameHeartbeat:
                return;

            case HeartbeatStatus.Disabled:
                ConsoleUtil.WriteLine("Received a heartbeat signal, but the heartbeat is disabled.", ConsoleColor.Yellow);
                return;

            case HeartbeatStatus.AwaitingFirstHeartbeat:
                ConsoleUtil.WriteLine("Received first heartbeat. Silent crash detection is now active.", ConsoleColor.DarkGreen);
                HeartbeatStopwatch.Restart();
                CurrentHeartbeatStatus = HeartbeatStatus.Active;
                break;

            default:
                HeartbeatStopwatch.Restart();
                break;
        }
    }

    private void StartHeartbeatMonitoring()
    {
        async void HeartbeatMonitoringMethod()
        {
            {
                ushort i = 0;

                while (CurrentHeartbeatStatus == HeartbeatStatus.AwaitingFirstHeartbeat)
                {
                    if (_exit)
                        return;

                    switch (i)
                    {
                        case 320: //80 seconds
                            ConsoleUtil.WriteLine(
                                "No heartbeat was received so far. Silent crash detection is NOT active.",
                                ConsoleColor.Yellow);
                            i++;
                            await Task.Delay(1000);
                            break;

                        case < 320:
                            i++;
                            await Task.Delay(250);
                            break;

                        default:
                            await Task.Delay(1000);
                            break;
                    }
                }
            }

            while (!_exit)
            {
                switch (CurrentHeartbeatStatus)
                {
                    case HeartbeatStatus.AwaitingFirstHeartbeat:
                    case HeartbeatStatus.Disabled:
                        await Task.Delay(1000);
                        continue;

                    case HeartbeatStatus.Active:
                        if (HeartbeatStopwatch.ElapsedMilliseconds <= (_heartbeatSpanMaxThreshold * 1000))
                        {
                            if (HeartbeatWarningStage != 0)
                                ConsoleUtil.WriteLine("Heartbeat has been received. Restart procedure aborted.", ConsoleColor.DarkGreen);

                            HeartbeatWarningStage = 0;
                            await Task.Delay(1800);
                            continue;
                        }

                        HeartbeatWarningStage++;

                        if (HeartbeatWarningStage >= _heartbeatRestartInSeconds)
                        {
                            ConsoleUtil.WriteLine("Game server has probably crashed. Restarting the server...", ConsoleColor.Red);
                            HeartbeatStopwatch.Reset();

                            ClaimHeartbeatRestart();
                            return;
                        }

                        ConsoleUtil.WriteLine($"Game server has not sent a heartbeat in {HeartbeatStopwatch.ElapsedMilliseconds / 1000} seconds. Restarting the server in {_heartbeatRestartInSeconds - HeartbeatWarningStage} seconds! Type \"hbc\" command to abort!", ConsoleColor.Red);
                        await Task.Delay(1000);
                        break;
                }
            }
        }
        _heartbeatMonitoringTask = new Task(HeartbeatMonitoringMethod);
        _heartbeatMonitoringTask.Start();
    }

    ~LocalAdmin()
    {
        Exit(0);
    }

    /// <summary>
    /// Sets the terminal title if not disabled in the config or by command line arguments
    /// </summary>
    private void SetTerminalTitle()
    {
        if (_noTerminalTitle || Configuration?.SetTerminalTitle is false)
            return;

        Console.Title = BaseWindowTitle;
    }

    internal void SetIdleModeState(bool state)
    {
        _idleMode = state;
        SetTerminalTitle();
    }
}
