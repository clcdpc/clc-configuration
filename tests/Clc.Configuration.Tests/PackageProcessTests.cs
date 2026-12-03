using System.Diagnostics;
using System.Globalization;

namespace Clc.Configuration.Tests;

public sealed partial class PackageConsumerTests
{
    [Fact]
    public async Task PackageProcessTimeoutStopsDescendantHoldingOutputAfterParentExit()
    {
        using var directory = new TemporaryDirectory();
        var pidFile = Path.Combine(directory.Path, "pipe holder.pid");
        var fixture = PackageProcessHost.CreateStartInfo(["--spawn-package-pipe-holder", pidFile]);
        using var process = new Process { StartInfo = fixture };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var timeout = new CancellationTokenSource();
        var capture = CapturePackageProcessAsync(process, expectedExitCode: 0, timeout.Token);
        Process? holder = null;
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, process.ExitCode);
            holder = Process.GetProcessById(int.Parse(File.ReadAllText(pidFile), CultureInfo.InvariantCulture));
            Assert.False(holder.HasExited);
            Assert.False(capture.IsCompleted);

            await timeout.CancelAsync();
            await Assert.ThrowsAsync<TimeoutException>(() => capture.WaitAsync(deadline.Token));
            await holder.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            if (holder is not null)
            {
                using (holder)
                {
                    if (!holder.HasExited)
                    {
                        holder.Kill();
                        await holder.WaitForExitAsync();
                    }
                }
            }

            await timeout.CancelAsync();
            await ((Task)capture).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }
}
