using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TrustTunnelManager.Application.Abstractions;
using TrustTunnelManager.Domain.Models;

namespace TrustTunnelManager.Infrastructure.Clients;

/// <summary>
/// Monitors HTTPS connectivity through the configured VPN interface and
/// restarts only the configured TrustTunnel Client systemd unit.
/// </summary>
public sealed class TrustTunnelWatchdogService : BackgroundService, ITrustTunnelWatchdogStatus
{
    private static readonly Regex InterfaceNameRegex =
        new(@"^[A-Za-z0-9_.:-]{1,15}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly ILocalTrustTunnelClientManager _clientManager;
    private readonly ProcessCommandRunner _runner;
    private readonly ILogger<TrustTunnelWatchdogService> _logger;
    private readonly WatchdogOptions _options;
    private readonly object _stateLock = new();

    private int _consecutiveFailures;
    private DateTimeOffset? _lastRestartAtUtc;
    private string? _lastRestartMessage;
    private WatchdogSnapshot _snapshot;

    public TrustTunnelWatchdogService(
        IConfiguration configuration,
        ProcessCommandRunner runner,
        ILocalTrustTunnelClientManager clientManager,
        ILogger<TrustTunnelWatchdogService> logger)
    {
        _runner = runner;
        _clientManager = clientManager;
        _logger = logger;

        var enabled = configuration.GetValue("Watchdog:Enabled", true);
        var interfaceName = configuration["Watchdog:Interface"] ?? "tun0";
        if (enabled && !InterfaceNameRegex.IsMatch(interfaceName))
            throw new InvalidOperationException("Watchdog:Interface должен содержать корректное имя Linux-интерфейса.");

        var probeUrl = configuration["Watchdog:ProbeUrl"] ?? "https://www.cloudflare.com/cdn-cgi/trace";
        if (enabled && (!Uri.TryCreate(probeUrl, UriKind.Absolute, out var probeUri) ||
                        probeUri.Scheme != Uri.UriSchemeHttps ||
                        string.IsNullOrWhiteSpace(probeUri.Host) ||
                        !string.IsNullOrEmpty(probeUri.UserInfo) ||
                        !string.IsNullOrEmpty(probeUri.Fragment)))
        {
            throw new InvalidOperationException("Watchdog:ProbeUrl должен быть корректным HTTPS URL.");
        }

        var curlPath = configuration["Watchdog:CurlPath"] ?? "/usr/bin/curl";
        if (enabled && !Path.IsPathRooted(curlPath))
            throw new InvalidOperationException("Watchdog:CurlPath должен быть абсолютным путём.");

        var useSudo = configuration.GetValue("Watchdog:UseSudo", true);
        var sudoPath = configuration["Watchdog:SudoPath"] ?? "/usr/bin/sudo";
        if (enabled && useSudo && !Path.IsPathRooted(sudoPath))
            throw new InvalidOperationException("Watchdog:SudoPath должен быть абсолютным путём.");

        _options = new WatchdogOptions(
            enabled,
            interfaceName,
            probeUrl,
            curlPath,
            sudoPath,
            useSudo,
            ReadBounded(configuration, "Watchdog:InitialDelaySeconds", 120, 0, 3600),
            ReadBounded(configuration, "Watchdog:IntervalSeconds", 60, 10, 3600),
            ReadBounded(configuration, "Watchdog:FailureThreshold", 3, 1, 20),
            ReadBounded(configuration, "Watchdog:RestartCooldownSeconds", 300, 30, 86_400),
            ReadBounded(configuration, "Watchdog:ConnectTimeoutSeconds", 5, 1, 30),
            ReadBounded(configuration, "Watchdog:MaxTimeSeconds", 12, 2, 120));

        if (_options.MaxTimeSeconds <= _options.ConnectTimeoutSeconds)
            _options = _options with { MaxTimeSeconds = _options.ConnectTimeoutSeconds + 1 };

        _snapshot = new WatchdogSnapshot(
            enabled,
            enabled ? WatchdogState.Waiting : WatchdogState.Disabled,
            interfaceName,
            0,
            _options.FailureThreshold,
            null,
            null,
            enabled ? "Ожидание первой проверки." : "Watchdog отключён настройкой.",
            null,
            null);
    }

    public WatchdogSnapshot GetSnapshot()
    {
        var snapshot = Volatile.Read(ref _snapshot);

        if (_clientManager.IsManualStopRequested)
        {
            return snapshot with
            {
                State = WatchdogState.StoppedByUser,
                LastCheckSucceeded = null,
                LastCheckMessage = "Служба остановлена администратором. Watchdog не будет запускать её до команды Старт или Перезапуск."
            };
        }

        if (snapshot.State == WatchdogState.StoppedByUser)
        {
            return snapshot with
            {
                State = WatchdogState.Waiting,
                LastCheckSucceeded = null,
                LastCheckMessage = "Остановка снята. Ожидание следующей проверки VPN."
            };
        }

        return snapshot;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("TrustTunnel VPN watchdog is disabled by configuration.");
            return;
        }

        if (!OperatingSystem.IsLinux())
        {
            Publish(WatchdogState.Unsupported, null, null, "Watchdog поддерживается только в Linux.");
            _logger.LogWarning("TrustTunnel VPN watchdog is supported only on Linux.");
            return;
        }

        if (!File.Exists(_options.CurlPath) ||
            (_options.UseSudo && !File.Exists(_options.SudoPath)))
        {
            var missingPath = !File.Exists(_options.CurlPath) ? _options.CurlPath : _options.SudoPath;
            Publish(WatchdogState.ConfigurationError, null, null,
                $"Не найден исполняемый файл watchdog: {missingPath}");
            _logger.LogError("VPN watchdog executable was not found: {Path}", missingPath);
            return;
        }

        _logger.LogInformation(
            "TrustTunnel VPN watchdog started. Interface={Interface}, Interval={IntervalSeconds}s, FailureThreshold={FailureThreshold}, RestartCooldown={RestartCooldownSeconds}s.",
            _options.InterfaceName,
            _options.IntervalSeconds,
            _options.FailureThreshold,
            _options.RestartCooldownSeconds);

        try
        {
            if (_options.InitialDelaySeconds > 0)
                await Task.Delay(TimeSpan.FromSeconds(_options.InitialDelaySeconds), stoppingToken);

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.IntervalSeconds));
            await CheckSafelyAsync(stoppingToken);

            while (await timer.WaitForNextTickAsync(stoppingToken))
                await CheckSafelyAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("TrustTunnel VPN watchdog is stopping.");
        }
    }

    private async Task CheckSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await CheckAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var checkedAt = DateTimeOffset.UtcNow;
            _logger.LogError(exception, "Unexpected error in TrustTunnel VPN watchdog.");
            Publish(WatchdogState.Degraded, checkedAt, false,
                "Внутренняя ошибка watchdog: " + Truncate(exception.Message));
        }
    }

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (_clientManager.IsManualStopRequested)
        {
            _consecutiveFailures = 0;
            Publish(WatchdogState.StoppedByUser, DateTimeOffset.UtcNow, null,
                "Служба остановлена администратором. Автоматические перезапуски приостановлены.");
            return;
        }

        var result = await ProbeAsync(cancellationToken);
        var checkedAt = DateTimeOffset.UtcNow;

        // A Stop command may have arrived while the probe was in progress.
        if (_clientManager.IsManualStopRequested)
        {
            _consecutiveFailures = 0;
            Publish(WatchdogState.StoppedByUser, checkedAt, null,
                "Служба остановлена администратором. Автоматические перезапуски приостановлены.");
            return;
        }

        if (result.Success)
        {
            var previousState = GetSnapshot().State;
            _consecutiveFailures = 0;
            Publish(WatchdogState.Healthy, checkedAt, true,
                $"HTTPS через интерфейс {_options.InterfaceName} доступен.");

            if (previousState != WatchdogState.Healthy)
                _logger.LogInformation("VPN health check succeeded through {Interface}.", _options.InterfaceName);

            return;
        }

        var failureMessage = FirstNonEmpty(
            result.StandardError,
            result.StandardOutput,
            $"curl завершился с кодом {result.ExitCode}.");
        failureMessage = Truncate(failureMessage);

        if (IsProbeConfigurationError(failureMessage))
        {
            Publish(WatchdogState.ConfigurationError, checkedAt, false, failureMessage);
            _logger.LogError("VPN watchdog probe is not configured correctly: {Failure}", failureMessage);
            return;
        }

        if (_consecutiveFailures < int.MaxValue)
            _consecutiveFailures++;

        _logger.LogWarning(
            "VPN health check failed ({Failures}/{Threshold}) through {Interface}: {Failure}",
            _consecutiveFailures,
            _options.FailureThreshold,
            _options.InterfaceName,
            failureMessage);

        if (_consecutiveFailures < _options.FailureThreshold)
        {
            Publish(WatchdogState.Degraded, checkedAt, false, failureMessage);
            return;
        }

        if (_lastRestartAtUtc is { } lastRestartAt)
        {
            var nextAllowedRestart = lastRestartAt.AddSeconds(_options.RestartCooldownSeconds);
            if (checkedAt < nextAllowedRestart)
            {
                var remainingSeconds = Math.Max(1, (int)Math.Ceiling((nextAllowedRestart - checkedAt).TotalSeconds));
                Publish(WatchdogState.RestartCooldown, checkedAt, false,
                    $"VPN недоступен. Повторный перезапуск будет разрешён через {remainingSeconds} сек. Последняя ошибка: {failureMessage}");
                return;
            }
        }

        // Set the cooldown before invoking systemctl, matching the old watchdog's
        // behavior and preventing rapid restart loops when systemctl itself fails.
        _lastRestartAtUtc = checkedAt;
        _lastRestartMessage = "Перезапуск службы выполняется.";
        Publish(WatchdogState.Restarting, checkedAt, false, failureMessage);

        OperationResult restartResult;
        try
        {
            restartResult = await _clientManager.ExecuteWatchdogRestartAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            restartResult = new OperationResult(false, exception.Message);
        }

        _lastRestartMessage = restartResult.Message;

        // ExecuteWatchdogRestartAsync also checks the marker while holding the same
        // operation gate as manual commands. Reflect that intentional stop instead
        // of reporting it as a watchdog restart failure.
        if (_clientManager.IsManualStopRequested)
        {
            _consecutiveFailures = 0;
            Publish(WatchdogState.StoppedByUser, checkedAt, null,
                "Служба остановлена администратором. Автоматические перезапуски приостановлены.");
            return;
        }

        if (restartResult.Success)
        {
            Publish(WatchdogState.Restarted, checkedAt, false,
                $"VPN недоступен после {_consecutiveFailures} проверок. Команда перезапуска клиента выполнена.");
            _logger.LogWarning("TrustTunnel Client service restart was requested by the VPN watchdog.");
        }
        else
        {
            Publish(WatchdogState.RestartFailed, checkedAt, false,
                $"Не удалось перезапустить TrustTunnel Client: {Truncate(restartResult.Message)}");
            _logger.LogError("VPN watchdog could not restart TrustTunnel Client: {Message}", restartResult.Message);
        }
    }

    private async Task<CommandResult> ProbeAsync(CancellationToken cancellationToken)
    {
        var arguments = new[]
        {
            "--interface", _options.InterfaceName,
            "--connect-timeout", _options.ConnectTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            "--max-time", _options.MaxTimeSeconds.ToString(CultureInfo.InvariantCulture),
            "--silent",
            "--show-error",
            "--fail",
            "--output", "/dev/null",
            "--url", _options.ProbeUrl
        };

        var executable = _options.UseSudo ? _options.SudoPath : _options.CurlPath;
        var commandArguments = _options.UseSudo
            ? new[] { "-n", "--", _options.CurlPath }.Concat(arguments)
            : arguments;

        return await _runner.RunAsync(
            executable,
            commandArguments,
            TimeSpan.FromSeconds(_options.MaxTimeSeconds + 5),
            cancellationToken);
    }

    private void Publish(
        WatchdogState state,
        DateTimeOffset? checkedAt,
        bool? checkSucceeded,
        string? message)
    {
        lock (_stateLock)
        {
            Volatile.Write(ref _snapshot, new WatchdogSnapshot(
                _options.Enabled,
                state,
                _options.InterfaceName,
                _consecutiveFailures,
                _options.FailureThreshold,
                checkedAt,
                checkSucceeded,
                message,
                _lastRestartAtUtc,
                _lastRestartMessage));
        }
    }

    private static int ReadBounded(
        IConfiguration configuration, string key, int defaultValue, int minimum, int maximum) =>
        Math.Clamp(configuration.GetValue(key, defaultValue), minimum, maximum);

    private static bool IsProbeConfigurationError(string message) =>
        message.Contains("a password is required", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("not allowed to execute", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("command not allowed", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase);

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "Неизвестная ошибка.";

    private static string Truncate(string value) =>
        value.Length <= 400 ? value : value[..400];

    private sealed record WatchdogOptions(
        bool Enabled,
        string InterfaceName,
        string ProbeUrl,
        string CurlPath,
        string SudoPath,
        bool UseSudo,
        int InitialDelaySeconds,
        int IntervalSeconds,
        int FailureThreshold,
        int RestartCooldownSeconds,
        int ConnectTimeoutSeconds,
        int MaxTimeSeconds);
}
