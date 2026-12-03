using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Clc.Configuration.Tests;

internal static class PackageProcessHost
{
    private const string StartupHooks = "DOTNET_STARTUP_HOOKS";
    private static string DotnetHost => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
    private static string HostAssembly => typeof(PackageProcessHost).Assembly.Location;

    internal static ProcessStartInfo CreateStartInfo(string[] arguments)
    {
        return new ProcessStartInfo(DotnetHost, [HostAssembly, .. arguments])
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
    }

    internal static string Wrap(ProcessStartInfo startInfo)
    {
        startInfo.ArgumentList.Insert(0, startInfo.FileName);
        startInfo.ArgumentList.Insert(0, "--run-package-command");
        startInfo.ArgumentList.Insert(0, HostAssembly);
        startInfo.FileName = DotnetHost;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        // Load the command's startup hooks in the command's own runtime.
        startInfo.Environment.Remove(StartupHooks, out var startupHooks);
        return JsonSerializer.Serialize(startupHooks);
    }

    public static int Main(string[] args)
    {
        switch (args)
        {
            case ["--discover-with-cp437", var name]:
                if (Console.ReadLine() != "discover")
                {
                    return 2;
                }
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                Console.OutputEncoding = Encoding.GetEncoding(437);
                return ClcConfigurationCommandLine.TryHandle(["--clc-appdata-directory"], name, out var result) &&
                    Console.OutputEncoding.CodePage == 437 ? result : 2;

            case ["--run-package-command", var executable, .. var arguments]:
                if (Console.ReadLine() is not string launch)
                {
                    return 2;
                }

                if (!OperatingSystem.IsWindows() && SetProcessGroup(0, 0) != 0)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create the package process group.");
                }

                var commandStartInfo = new ProcessStartInfo(executable, arguments);
                if (JsonSerializer.Deserialize<string>(launch) is string startupHooks)
                {
                    commandStartInfo.Environment[StartupHooks] = startupHooks;
                }

                using (var command = StartChild(commandStartInfo))
                {
                    command.WaitForExit();
                    return command.ExitCode;
                }

            case ["--spawn-package-pipe-holder", var pidFile]:
                using (var holder = StartChild(CreateStartInfo(["--hold-package-pipes"])))
                {
                    File.WriteAllText(pidFile, holder.Id.ToString(CultureInfo.InvariantCulture));
                }
                return 0;

            case ["--hold-package-pipes"]:
                // Exit on our own if the regression test cannot reach cleanup.
                Thread.Sleep(TimeSpan.FromSeconds(45));
                return 0;

            default:
                return 2;
        }
    }

    private static Process StartChild(ProcessStartInfo startInfo)
    {
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        // Redirect stdin so Windows explicitly passes the inherited stdout and stderr handles.
        startInfo.RedirectStandardInput = true;
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start '{startInfo.FileName}'.");
        process.StandardInput.Close();
        return process;
    }

    internal static SafeFileHandle? CreateWindowsJob()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var job = CreateJobObject(0, 0);
        if (job.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error, "Could not create a job for the package process.");
        }
        return job;
    }

    internal static void JoinWindowsJob(SafeFileHandle job, SafeProcessHandle process)
    {
        if (!AssignProcessToJobObject(job, process))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not assign the package process to its job.");
        }
    }

    internal static async Task StopAsync(Process launcher, SafeFileHandle? job)
    {
        if (job is not null)
        {
            StopWindowsJob(job);
        }
        else if (!launcher.HasExited)
        {
            try
            {
                launcher.Kill();
            }
            catch (InvalidOperationException) when (launcher.HasExited)
            {
                // The launcher exited before it could be stopped.
            }
        }

        await launcher.WaitForExitAsync();
        if (!OperatingSystem.IsWindows())
        {
            // The launcher can no longer spawn work, but its group can outlive it.
            StopUnixGroup(launcher.Id);
        }
    }

    private static void StopWindowsJob(SafeFileHandle job)
    {
        if (!TerminateJobObject(job, 1))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not terminate the package process job.");
        }
    }

    private static void StopUnixGroup(int processId)
    {
        const int sigkill = 9;
        const int noSuchProcess = 3;
        if (Kill(-processId, sigkill) == 0)
        {
            return;
        }

        var error = Marshal.GetLastPInvokeError();
        if (error != noSuchProcess)
        {
            throw new Win32Exception(error, "Could not terminate the package process group.");
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("libc", EntryPoint = "setpgid", SetLastError = true)]
    private static extern int SetProcessGroup(int processId, int groupId);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int processId, int signal);
}
