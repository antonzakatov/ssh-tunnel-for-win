using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using SSHTunnel4Win.Models;
using SSHTunnel4Win.Resources;

namespace SSHTunnel4Win.Services;

public class SSHProcessManager
{
    private readonly Dictionary<Guid, Process> _processes = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _connectTimers = new();
    private readonly Dictionary<Guid, string> _tempKeyFiles = new();
    private readonly TunnelStatus _status;

    // Auto-reconnect state
    private readonly HashSet<Guid> _manualDisconnects = new();
    private readonly HashSet<Guid> _pendingReconnect = new();
    private readonly Dictionary<Guid, SSHTunnelConfig> _reconnectConfigs = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _reconnectTimers = new();
    private readonly Dictionary<Guid, int> _retryCounts = new();
    private readonly Dictionary<Guid, SSHTunnelConfig> _pendingImmediateReconnect = new();
    private bool _isNetworkAvailable = true;
    private DateTime _lastAddressChangeAt = DateTime.MinValue;

    public Dictionary<Guid, string> Logs { get; } = new();
    public event Action<Guid>? LogChanged;

    // Cap the retained log to keep memory bounded and TextBox rendering cheap.
    private const int MaxLogLength = 200_000;

    // Cap the on-disk log so a long-running tunnel cannot fill the disk.
    private const long MaxLogFileBytes = 2_000_000;

    private void AppendToLog(Guid id, string text)
    {
        var log = Logs.TryGetValue(id, out var existing) ? existing + text : text;
        if (log.Length > MaxLogLength)
        {
            // Drop the oldest part, cutting at a line boundary.
            var cut = log.Length - MaxLogLength;
            var nl = log.IndexOf('\n', cut);
            log = nl >= 0 ? log[(nl + 1)..] : log[cut..];
        }
        Logs[id] = log;
        AppendLogToFile(id, text);
    }

    private static void AppendLogToFile(Guid id, string text)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SSHTunnel", "logs");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"{id}.log");
            var info = new FileInfo(file);
            if (info.Exists && info.Length > MaxLogFileBytes)
                File.Delete(file);
            File.AppendAllText(file, StampTimestamp(text));
        }
        catch { }
    }

    // Prefixes every non-empty line with a date+time stamp so the on-disk log
    // shows when each event happened (ssh output itself carries no timestamps).
    private static string StampTimestamp(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var ts = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ";
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length > 0)
                lines[i] = ts + lines[i];
        }
        return string.Join("\n", lines);
    }

    private static void ClearLogFile(Guid id)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SSHTunnel", "logs");
            var file = Path.Combine(dir, $"{id}.log");
            if (File.Exists(file))
                File.Delete(file);
        }
        catch { }
    }

    public SSHProcessManager(TunnelStatus status)
    {
        _status = status;
        _isNetworkAvailable = NetworkInterface.GetIsNetworkAvailable();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    // Runs an action on the UI thread. Synchronous Dispatcher.Invoke flooded the
    // dispatcher with Normal-priority items under load (every ssh output line
    // triggered one), starving input events and freezing the UI. BeginInvoke with
    // Background priority keeps input (window close, buttons) responsive.
    private static void InvokeUi(Action action)
    {
        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;
            if (dispatcher.CheckAccess())
                action();
            else
                dispatcher.BeginInvoke(DispatcherPriority.Background, action);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"InvokeUi failed: {ex.Message}");
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        InvokeUi(() =>
        {
            var wasAvailable = _isNetworkAvailable;
            _isNetworkAvailable = e.IsAvailable;
            if (!wasAvailable && e.IsAvailable)
                ReconnectPending();
        });
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            // Prevent reconnect attempts from being scheduled while the machine is asleep
            _isNetworkAvailable = false;
            return;
        }

        if (e.Mode != PowerModes.Resume) return;

        InvokeUi(() =>
        {
            _isNetworkAvailable = NetworkInterface.GetIsNetworkAvailable();

            // The SSH links are dead after sleep, but the ssh.exe processes stay
            // alive and only notice after ~90 s of ServerAlive timeouts. Kill them
            // now so the Exited handler can schedule a fast reconnect.
            foreach (var (id, process) in _processes.ToList())
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill();
                }
                catch { }
            }

            ReconnectPending();
        });
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        InvokeUi(() =>
        {
            // NetworkAvailabilityChanged often does not fire when a WiFi link
            // drops and re-associates (the adapter stays "up"), so also react
            // to address changes. Debounce to avoid churn on DHCP/IPv6 noise.
            var now = DateTime.UtcNow;
            if ((now - _lastAddressChangeAt).TotalSeconds < 2) return;
            _lastAddressChangeAt = now;

            if (!NetworkInterface.GetIsNetworkAvailable()) return;
            _isNetworkAvailable = true;
            if (_pendingReconnect.Count > 0)
                ReconnectPending();

            // A network change (Wi-Fi re-association, VPN up/down) can leave
            // established tunnels dead while ssh has not noticed yet. Probe the
            // hosts of connected tunnels and restart the ones that no longer
            // answer, instead of waiting ~90 s for ServerAlive to time out.
            CheckConnectionsAfterNetworkChange();
        });
    }

    private void CheckConnectionsAfterNetworkChange()
    {
        foreach (var (id, config) in _reconnectConfigs.ToList())
        {
            if (_status.GetState(id) != ConnectionState.Connected) continue;
            if (!_processes.TryGetValue(id, out var process) || process.HasExited) continue;
            if (string.IsNullOrEmpty(config.Host) || config.Port == 0) continue;

            // A direct TCP probe is meaningless when the connection goes through
            // a jump host or proxy command.
            var extra = config.AdditionalArgs ?? "";
            if (extra.Contains("-J", StringComparison.OrdinalIgnoreCase)
                || extra.Contains("ProxyCommand", StringComparison.OrdinalIgnoreCase)
                || extra.Contains("ProxyJump", StringComparison.OrdinalIgnoreCase))
                continue;

            var host = config.Host;
            var port = (int)config.Port;
            Task.Run(async () =>
            {
                var reachable = await IsHostReachableAsync(host, port);
                InvokeUi(() =>
                {
                    // Only act if this is still the same tunnel attempt.
                    if (!_processes.TryGetValue(id, out var p) || !ReferenceEquals(p, process) || p.HasExited)
                        return;
                    if (_status.GetState(id) != ConnectionState.Connected)
                        return;
                    if (reachable) return;

                    AppendToLog(id, "[WARN] Host unreachable after network change - restarting tunnel.\n");
                    LogChanged?.Invoke(id);
                    try { p.Kill(); } catch { }
                });
            });
        }
    }

    private static async Task<bool> IsHostReachableAsync(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public List<ushort> CheckPortConflicts(SSHTunnelConfig config)
    {
        var conflicts = new List<ushort>();
        foreach (var entry in config.Tunnels)
        {
            if (entry.LocalPort == 0) continue;
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(IPAddress.Loopback, entry.LocalPort));
            }
            catch (SocketException)
            {
                conflicts.Add(entry.LocalPort);
            }
        }
        return conflicts;
    }

    public void Connect(SSHTunnelConfig config) => ConnectInternal(config, resetRetries: true);

    private void ConnectInternal(SSHTunnelConfig config, bool resetRetries)
    {
        var id = config.Id;
        // Block duplicate attempts while a tunnel is actually connecting or up,
        // but allow starting a fresh attempt from Reconnecting (the retry timer
        // fires while the state is Reconnecting) and from Error/Disconnected.
        if (_status.GetState(id) is ConnectionState.Connecting or ConnectionState.Connected) return;

        _reconnectConfigs[id] = config;
        _pendingReconnect.Remove(id);
        CancelReconnectTimer(id);
        if (resetRetries)
        {
            _retryCounts.Remove(id);
            _manualDisconnects.Remove(id);
        }

        // Launching ssh while the network is down only produces a fast exit 255
        // ("Could not resolve hostname" / "Network is unreachable") and a scary
        // error in the UI. Wait for the network instead: the pending-reconnect
        // machinery (or a network event) will start the real attempt.
        if (!_isNetworkAvailable)
        {
            AppendToLog(id, "[INFO] Network unavailable - waiting for the network before connecting.\n");
            LogChanged?.Invoke(id);
            _pendingReconnect.Add(id);
            ScheduleReconnect(id);
            return;
        }

        _status.SetState(id, ConnectionState.Connecting);

        var sshExe = FindSshExe();
        Logs[id] = ""; // Initialize log before BuildArguments (which may append warnings)
        var args = BuildArguments(config);
        var cmdLine = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));

        // Prepend command line to any warnings from BuildArguments
        var warnings = Logs.TryGetValue(id, out var preLog) ? preLog : "";
        Logs[id] = $"$ {sshExe} {cmdLine}\n\n{warnings}";

        // Persistent log: cleared after argument building so the command line
        // comes first, followed by any warnings from BuildArguments.
        ClearLogFile(id);
        AppendLogToFile(id, $"$ {sshExe} {cmdLine}\n\n{warnings}\n");

        var process = new Process();
        process.StartInfo.FileName = sshExe;
        process.StartInfo.Arguments = cmdLine;
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.CreateNoWindow = true;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.RedirectStandardInput = true;

        // SSH_ASKPASS for password auth
        if (config.AuthMethod == AuthMethod.Password)
        {
            var password = CredentialService.GetPassword(config.Id);
            if (password != null)
            {
                var askpass = CreateAskPassScript(password, config.Id);
                if (askpass != null)
                {
                    process.StartInfo.EnvironmentVariables["SSH_ASKPASS"] = askpass;
                    process.StartInfo.EnvironmentVariables["SSH_ASKPASS_REQUIRE"] = "force";
                    process.StartInfo.EnvironmentVariables["DISPLAY"] = "localhost:0";
                }
            }
        }

        process.EnableRaisingEvents = true;

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            InvokeUi(() =>
            {
                AppendToLog(id, e.Data + "\n");
                LogChanged?.Invoke(id);
                if (IsSessionStartedMarker(e.Data))
                    MarkConnected(id);
            });
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            InvokeUi(() =>
            {
                AppendToLog(id, e.Data + "\n");
                LogChanged?.Invoke(id);
                if (IsSessionStartedMarker(e.Data))
                    MarkConnected(id);
            });
        };

        process.Exited += (_, _) =>
        {
            InvokeUi(() =>
            {
                CleanupAskPassScript(id);
                CleanupTempKeyFile(id);
                if (_connectTimers.TryGetValue(id, out var cts))
                {
                    cts.Cancel();
                    _connectTimers.Remove(id);
                }
                _processes.Remove(id);

                if (process.ExitCode == 0)
                {
                    _status.SetState(id, ConnectionState.Disconnected);
                }
                else
                {
                    var state = _status.GetState(id);
                    // "Connecting" or "Reconnecting" means the tunnel never got
                    // established; a failure after that is an unexpected drop.
                    var wasConnecting = state is ConnectionState.Connecting or ConnectionState.Reconnecting;

                    // Include last lines of SSH log in error message
                    var lastLog = "";
                    if (Logs.TryGetValue(id, out var fullLog) && !string.IsNullOrEmpty(fullLog))
                    {
                        var lines = fullLog.TrimEnd('\n').Split('\n');
                        lastLog = string.Join("\n", lines.Length > 10 ? lines[^10..] : lines);
                    }
                    var msg = $"Connection failed (exit {process.ExitCode})";
                    if (!string.IsNullOrEmpty(lastLog)) msg += "\n" + lastLog;

                    // Auto-reconnect on failed attempts and unexpected disconnects.
                    // Skip when the user disconnected manually, and when the failure
                    // is an authentication error - retrying a wrong password or a
                    // denied key can never succeed.
                    var autoRetry = !_manualDisconnects.Contains(id)
                        && _reconnectConfigs.TryGetValue(id, out var cfg)
                        && cfg.AutoReconnect
                        && !IsAuthFailure(lastLog);

                    if (autoRetry)
                        msg += "\n" + Strings.AutoReconnectInProgress;

                    _status.SetState(id,
                        autoRetry ? ConnectionState.Reconnecting
                            : wasConnecting ? ConnectionState.Error : ConnectionState.Disconnected,
                        wasConnecting ? msg : "");

                    if (autoRetry)
                    {
                        _pendingReconnect.Add(id);
                        if (_isNetworkAvailable)
                            ScheduleReconnect(id);
                    }
                }
                _manualDisconnects.Remove(id);
                if (_pendingImmediateReconnect.Remove(id, out var reconnectCfg))
                    Connect(reconnectCfg);
            });
        };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _processes[id] = process;

            // Connection detection: ssh -v prints "Entering interactive session."
            // once the tunnel is fully established, which marks the tunnel Connected
            // (see MarkConnected). This timer is only a fallback for cases where the
            // marker never appears. 20 s > ConnectTimeout (15 s), so failures are
            // detected by the Exited handler before this timer can lie about success.
            var cts = new CancellationTokenSource();
            _connectTimers[id] = cts;
            Task.Delay(20000, cts.Token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                InvokeUi(() =>
                {
                    if (_processes.TryGetValue(id, out var p) && !p.HasExited)
                        _status.SetState(id, ConnectionState.Connected);
                });
            });
        }
        catch (Exception ex)
        {
            AppendToLog(id, $"ERROR: {ex.Message}\n");
            LogChanged?.Invoke(id);
            _status.SetState(id, ConnectionState.Error, ex.Message);
        }
    }

    public void Disconnect(Guid configId)
    {
        _manualDisconnects.Add(configId);
        _pendingReconnect.Remove(configId);
        CancelReconnectTimer(configId);
        _retryCounts.Remove(configId);

        if (_connectTimers.TryGetValue(configId, out var cts))
        {
            cts.Cancel();
            _connectTimers.Remove(configId);
        }

        if (_processes.TryGetValue(configId, out var process) && !process.HasExited)
        {
            try { process.Kill(); } catch { }
        }
        else
        {
            _status.SetState(configId, ConnectionState.Disconnected);
        }
    }

    public void Toggle(SSHTunnelConfig config)
    {
        if (_status.GetState(config.Id).IsActive())
            Disconnect(config.Id);
        else
            Connect(config);
    }

    public void DisconnectAll()
    {
        foreach (var id in _processes.Keys.ToList())
            Disconnect(id);
    }

    public void DisconnectOnQuit(IEnumerable<SSHTunnelConfig> configs)
    {
        foreach (var config in configs.Where(c => c.DisconnectOnQuit))
            Disconnect(config.Id);
    }

    public void Reconnect(SSHTunnelConfig config)
    {
        var id = config.Id;
        if (!_status.GetState(id).IsActive())
        {
            Connect(config);
            return;
        }
        // Reconnecting means there is no live ssh process to kill, and Disconnect
        // would never trigger the Exited handler that starts the new attempt.
        if (_status.GetState(id) == ConnectionState.Reconnecting)
        {
            Connect(config);
            return;
        }
        _pendingImmediateReconnect[id] = config;
        Disconnect(id);
    }

    public void ReconnectAll()
    {
        foreach (var (id, config) in _reconnectConfigs.ToList())
        {
            if (_status.GetState(id).IsActive())
                Reconnect(config);
        }
    }

    // Auto-reconnect helpers

    private void ScheduleReconnect(Guid id)
    {
        CancelReconnectTimer(id);
        var count = _retryCounts.GetValueOrDefault(id, 0);
        int[] delays = [3000, 5000, 10000, 30000, 60000];
        var delay = delays[Math.Min(count, delays.Length - 1)];
        var cts = new CancellationTokenSource();
        _reconnectTimers[id] = cts;
        Task.Delay(delay, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            InvokeUi(() =>
            {
                if (!_pendingReconnect.Contains(id)) return;
                if (!_reconnectConfigs.TryGetValue(id, out var cfg)) return;
                if (!_isNetworkAvailable)
                {
                    // Still offline: keep polling without escalating the backoff.
                    // Network events normally take care of this; the poll is a
                    // safety net for adapters that stay "up" without connectivity.
                    ScheduleReconnect(id);
                    return;
                }
                _retryCounts[id] = count + 1;
                // Do not reset the retry count - that would restart the backoff
                // escalation on every failed attempt.
                ConnectInternal(cfg, resetRetries: false);
            });
        });
    }

    /// <summary>
    /// Marks a tunnel Connected once ssh reports the session is up. Called from
    /// the stdout/stderr handlers on the UI thread. The marker is printed by
    /// "ssh -N -v" after authentication and after the port forwards are bound,
    /// so it is a reliable signal that the tunnel actually works.
    /// </summary>
    private void MarkConnected(Guid id)
    {
        if (_connectTimers.TryGetValue(id, out var cts))
        {
            cts.Cancel();
            _connectTimers.Remove(id);
        }
        if (_processes.TryGetValue(id, out var p) && !p.HasExited)
            _status.SetState(id, ConnectionState.Connected);
    }

    private static bool IsSessionStartedMarker(string line) =>
        line.Contains("Entering interactive session.", StringComparison.Ordinal);

    private void ReconnectPending()
    {
        if (!_isNetworkAvailable) return;
        foreach (var id in _pendingReconnect.ToList())
        {
            _retryCounts[id] = 0;
            ScheduleReconnect(id);
        }
    }

    /// <summary>
    /// Failures that can never be fixed by retrying: wrong credentials, changed
    /// host keys, or unreadable key files. Note that a plain "Load key ... invalid
    /// format" is NOT included - it is a warning and ssh falls back to other keys.
    /// </summary>
    private static bool IsAuthFailure(string log) =>
        log.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
        || log.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase)
        || log.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.OrdinalIgnoreCase)
        || log.Contains("Too many authentication failures", StringComparison.OrdinalIgnoreCase)
        || log.Contains("UNPROTECTED PRIVATE KEY FILE", StringComparison.OrdinalIgnoreCase)
        || log.Contains("Bad owner or permissions", StringComparison.OrdinalIgnoreCase)
        || log.Contains("Permissions for", StringComparison.OrdinalIgnoreCase);

    private void CancelReconnectTimer(Guid id)
    {
        if (_reconnectTimers.TryGetValue(id, out var cts))
        {
            cts.Cancel();
            _reconnectTimers.Remove(id);
        }
    }

    public void CancelReconnect(Guid configId)
    {
        _pendingReconnect.Remove(configId);
        CancelReconnectTimer(configId);
        _retryCounts.Remove(configId);
        _reconnectConfigs.Remove(configId);
    }

    private List<string> BuildArguments(SSHTunnelConfig config)
    {
        var args = new List<string>
        {
            "-N",
            "-v",
            "-o", "ExitOnForwardFailure=yes",
            "-o", "ServerAliveInterval=30",
            "-o", "ServerAliveCountMax=3",
            "-o", "ConnectTimeout=15",
            "-o", "StrictHostKeyChecking=accept-new",
            "-p", config.Port.ToString()
        };

        switch (config.AuthMethod)
        {
            case AuthMethod.IdentityFile:
                if (!string.IsNullOrEmpty(config.IdentityFile))
                {
                    var keyPath = ResolveIdentityFile(config.IdentityFile, config.Id);
                    if (!string.IsNullOrEmpty(keyPath))
                        args.AddRange(new[] { "-i", keyPath });
                }
                args.AddRange(new[] { "-o", "PasswordAuthentication=no" });
                break;
            case AuthMethod.Password:
                args.AddRange(new[] { "-o", "PreferredAuthentications=password,keyboard-interactive" });
                break;
        }

        foreach (var entry in config.Tunnels)
            args.AddRange(new[] { entry.Type.Flag(), entry.SshArgument });

        if (!string.IsNullOrEmpty(config.AdditionalArgs))
        {
            var extra = config.AdditionalArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            args.AddRange(extra);
        }

        args.Add($"{config.Username}@{config.Host}");
        return args;
    }

    private static string FindSshExe()
    {
        // Check PATH
        var pathDirs = Environment.GetEnvironmentVariable("PATH")?.Split(';') ?? Array.Empty<string>();
        foreach (var dir in pathDirs)
        {
            var candidate = Path.Combine(dir, "ssh.exe");
            if (File.Exists(candidate)) return candidate;
        }
        // Fallback to System32
        var system32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
        if (File.Exists(system32)) return system32;
        return "ssh.exe";
    }

    private static string? CreateAskPassScript(string password, Guid configId)
    {
        try
        {
            var tempDir = Path.GetTempPath();
            var scriptPath = Path.Combine(tempDir, $"sshtunnel-askpass-{configId}.cmd");
            var escaped = password.Replace("\"", "\\\"");
            File.WriteAllText(scriptPath, $"@echo off\r\necho {escaped}\r\n");
            return scriptPath;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to create askpass script: {ex.Message}");
            return null;
        }
    }

    private static void CleanupAskPassScript(Guid configId)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"sshtunnel-askpass-{configId}.cmd");
        try { File.Delete(scriptPath); } catch { }
    }

    /// <summary>
    /// Validates the configured identity file before handing it to ssh.
    /// A public key (*.pub) cannot be used with -i: ssh only warns about the
    /// invalid format and then falls back to default keys / ssh-agent, which is
    /// confusing. Prefer the private counterpart; otherwise skip -i entirely.
    /// </summary>
    private string ResolveIdentityFile(string identityFile, Guid configId)
    {
        if (!identityFile.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
            return ResolveKeyFile(identityFile, configId);

        var privatePath = identityFile[..^4];
        if (File.Exists(privatePath))
        {
            AppendLog(configId,
                $"[WARN] IdentityFile points to a public key ({identityFile}); " +
                $"using the private key ({privatePath}) instead.\n");
            return ResolveKeyFile(privatePath, configId);
        }

        AppendLog(configId,
            $"[WARN] IdentityFile points to a public key ({identityFile}) and the " +
            "private key was not found. Skipping -i and relying on default keys/ssh-agent.\n");
        return "";
    }

    /// <summary>
    /// If key file is on a UNC/network path, copy to local temp with restricted permissions.
    /// Windows OpenSSH cannot verify NTFS ACLs on network paths and rejects the key.
    /// </summary>
    private string ResolveKeyFile(string keyPath, Guid configId)
    {
        // Detect UNC/network paths: \\server\share or \server\share
        var normalized = keyPath.Replace("/", @"\");
        var isUnc = normalized.StartsWith(@"\");

        // Also detect mapped drives pointing to network (e.g. Z:\)
        if (!isUnc)
        {
            try
            {
                var fullPath = Path.GetFullPath(normalized);
                // Check if the resolved path is UNC
                if (fullPath.StartsWith(@"\\"))
                {
                    normalized = fullPath;
                    isUnc = true;
                }
            }
            catch { }
        }

        if (!isUnc)
            return keyPath;

        // Ensure proper UNC prefix (\\server\share)
        if (!normalized.StartsWith(@"\\"))
            normalized = @"\" + normalized;

        AppendLog(configId, $"[INFO] Key file is on network path: {normalized}\n");

        try
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "sshtunnel-keys");
            Directory.CreateDirectory(tempDir);
            var fileName = Path.GetFileName(normalized);
            var tempFile = Path.Combine(tempDir, $"{configId}_{fileName}");

            // Reuse existing temp file if already copied
            if (File.Exists(tempFile))
            {
                AppendLog(configId, $"[INFO] Using existing local key: {tempFile}\n");
                _tempKeyFiles[configId] = tempFile;
                return tempFile;
            }

            if (!File.Exists(normalized))
            {
                AppendLog(configId, $"[WARN] Key file not found: {normalized}\n");
                return keyPath;
            }

            File.Copy(normalized, tempFile);

            // Restrict permissions: remove inheritance, only current user gets full control
            RunCmd("icacls", $"\"{tempFile}\" /inheritance:r /grant:r \"{Environment.UserName}:(F)\"");

            _tempKeyFiles[configId] = tempFile;
            return tempFile;
        }
        catch (Exception ex)
        {
            AppendLog(configId, $"[WARN] Failed to copy key file locally: {ex.Message}\n");
            return keyPath;
        }
    }

    private void AppendLog(Guid configId, string message)
    {
        AppendToLog(configId, message);
        LogChanged?.Invoke(configId);
    }

    private void CleanupTempKeyFile(Guid configId)
    {
        if (_tempKeyFiles.TryGetValue(configId, out var path))
        {
            try
            {
                RunCmd("takeown", $"/f \"{path}\"");
                RunCmd("icacls", $"\"{path}\" /grant \"{Environment.UserName}:(F)\"");
                File.Delete(path);
            }
            catch { }
            _tempKeyFiles.Remove(configId);
        }
    }

    private static void RunCmd(string fileName, string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        proc?.WaitForExit(5000);
    }
}
