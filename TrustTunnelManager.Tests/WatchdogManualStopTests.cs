using Microsoft.Extensions.Configuration;
using TrustTunnelManager.Infrastructure.Clients;
using Xunit;

namespace TrustTunnelManager.Tests;

public sealed class WatchdogManualStopTests
{
    [Fact]
    public async Task Manual_stop_persists_and_blocks_watchdog_restarts_until_start()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/true"))
            return;

        var stateDirectory = Path.Combine(
            Path.GetTempPath(),
            "trusttunnelmanager-tests",
            Guid.NewGuid().ToString("N"));

        try
        {
            var manager = CreateManager(stateDirectory, "/usr/bin/true");

            var stop = await manager.ExecuteAsync("stop");

            Assert.True(stop.Success, stop.Message);
            Assert.True(manager.IsManualStopRequested);

            // Simulate a Manager process restart: the new instance must read the marker.
            var restartedManager = CreateManager(stateDirectory, "/usr/bin/true");
            Assert.True(restartedManager.IsManualStopRequested);

            var watchdogRestart = await restartedManager.ExecuteWatchdogRestartAsync();

            Assert.False(watchdogRestart.Success);
            Assert.Contains("остановлена администратором", watchdogRestart.Message,
                StringComparison.OrdinalIgnoreCase);
            Assert.True(restartedManager.IsManualStopRequested);

            var start = await restartedManager.ExecuteAsync("start");

            Assert.True(start.Success, start.Message);
            Assert.False(restartedManager.IsManualStopRequested);

            var recoveryRestart = await restartedManager.ExecuteWatchdogRestartAsync();
            Assert.True(recoveryRestart.Success, recoveryRestart.Message);
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
                Directory.Delete(stateDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Failed_stop_does_not_leave_manual_stop_marker()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/false"))
            return;

        var stateDirectory = Path.Combine(
            Path.GetTempPath(),
            "trusttunnelmanager-tests",
            Guid.NewGuid().ToString("N"));

        try
        {
            var manager = CreateManager(stateDirectory, "/usr/bin/false");

            var stop = await manager.ExecuteAsync("stop");

            Assert.False(stop.Success);
            Assert.False(manager.IsManualStopRequested);
        }
        finally
        {
            if (Directory.Exists(stateDirectory))
                Directory.Delete(stateDirectory, recursive: true);
        }
    }

    private static SystemdTrustTunnelClientManager CreateManager(
        string stateDirectory,
        string systemctlPath)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mesh:StateDirectory"] = stateDirectory,
                ["TrustTunnelClient:ServiceUnit"] = "trusttunnel-client.service",
                ["TrustTunnelClient:SystemctlPath"] = systemctlPath,
                ["TrustTunnelClient:UseSudo"] = "false",
                ["TrustTunnelClient:CommandTimeoutSeconds"] = "5"
            })
            .Build();

        return new SystemdTrustTunnelClientManager(
            configuration,
            new ProcessCommandRunner());
    }
}
