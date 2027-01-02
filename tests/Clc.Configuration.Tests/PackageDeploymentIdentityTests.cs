using System.Runtime.InteropServices;

namespace Clc.Configuration.Tests;

public sealed partial class PackageConsumerTests
{
    [Theory]
    [InlineData("framework-dependent")]
    [InlineData("framework-dependent", true)]
    [InlineData("self-contained")]
    [InlineData("single-file")]
    [InlineData("self-extracting")]
    public async Task PublishedProcessesUseDeploymentLocalIdentity(string mode, bool standard = false)
    {
        using var temporary = new TemporaryDirectory();
        var root = temporary.Path;
        // Opt in to the same fixture on an isolated .NET 11 SDK.
        var compatibilityDotnet = Environment.GetEnvironmentVariable("CLC_TEST_DOTNET11");
        var dotnet = compatibilityDotnet ?? "dotnet";
        var appHostDotnetRoot = compatibilityDotnet is null ? null : Path.GetDirectoryName(compatibilityDotnet);
        var defaultName = $"clc-published-{Guid.NewGuid():N}";
        var identity = standard ? $"ClcApplication.Standard(\"{defaultName}\")" : $"\"{defaultName}\"";
        var (project, packageCache) = await CreateReleaseSafeguardConsumer(root, $$"""
            using System.ComponentModel;
            using System.Runtime.InteropServices;
            using System.Text;
            using Clc.Configuration;
            using Microsoft.Extensions.Hosting;

            var application = {{identity}};
            if (args is ["--launch-with-parent-segment", var executable])
            {
                return NativeLauncher.Run(executable, executable, "--check-native-discovery");
            }
            if (args is ["--launch-with-custom-name", var target, var invocation])
            {
                return NativeLauncher.Run(target, invocation, $"--check-custom-name \"{invocation}\"");
            }
            if (args is ["--check-custom-name", var expectedInvocation])
            {
                if (Environment.Version.Major >= 11 && Environment.GetCommandLineArgs()[0] != expectedInvocation)
                {
                    throw new InvalidOperationException("The native launch did not preserve the custom invocation name.");
                }
                args = ["--clc-appdata-directory"];
            }
            if (args is ["--check-native-discovery"])
            {
                if (Environment.ProcessPath?.Contains(@"\..\", StringComparison.Ordinal) != true)
                {
                    throw new InvalidOperationException("The native launch did not preserve the parent segment.");
                }
                args = ["--clc-appdata-directory"];
            }
            if (ClcConfigurationCommandLine.TryHandle(args, application, out var exitCode))
            {
                return exitCode;
            }
            if (args is ["--runtime-base"])
            {
                Console.WriteLine(AppContext.BaseDirectory);
                return 0;
            }

            var paths = ApplicationDirectoryResolver.Resolve(application, programDataRoot: args[0]);
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            ClcConfigurationBuilderExtensions.AddClcConfiguration(builder, paths);
            Console.WriteLine(builder.GetClcApplicationPaths().ApplicationDataDirectory);
            Console.WriteLine(builder.Configuration["Deployment"]);
            return 0;
            """ + Environment.NewLine + WindowsNativeLauncher,
            """<PackageReference Include="Microsoft.Extensions.Hosting" Version="10.0.0" />""",
            compatibilityDotnet is null ? "net10.0" : "net11.0");

        var rid = RuntimeInformation.RuntimeIdentifier;
        string[] publishOptions = mode switch
        {
            "framework-dependent" => ["--self-contained", "false"],
            "self-contained" => ["-r", rid, "--self-contained", "true"],
            "single-file" => ["-r", rid, "--self-contained", "false", "-p:PublishSingleFile=true"],
            _ => ["-r", rid, "--self-contained", "false", "-p:PublishSingleFile=true", "-p:IncludeAllContentForSelfExtract=true"]
        };
        var publish = Path.Combine(root, "publish");
        await RunDotnetAsync(root, ["publish", project, "-c", GetBuildConfiguration(), "-o", publish, .. publishOptions], packageCache, dotnet: dotnet);

        var workingDirectory = Directory.CreateDirectory(Path.Combine(root, "working")).FullName;
        var first = Path.Combine(root, "deployment-a");
        var second = Path.Combine(root, "deployment-b");
        var cache = Path.Combine(root, "bundle-cache");
        var operationalRoot = Path.Combine(root, "appdata");
        var storageParent = standard ? Path.Combine(operationalRoot, "clc-apps") : operationalRoot;
        string ExpectedRoot(string name) => standard
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "clc-apps", name)
            : ClcApplicationPaths.Resolve(name).ApplicationDataDirectory;
        var executableName = OperatingSystem.IsWindows() ? "Clc.Configuration.Tests.exe" : "Clc.Configuration.Tests";
        CopyTree(publish, first);
        CopyTree(publish, second);
        StampDeployment(workingDirectory, defaultName + "-cwd");
        StampDeployment(first, defaultName + "-a");
        StampDeployment(second, defaultName + "-b");

        Task<ProcessResult> Run(string deployment, string argument, int expectedExitCode = 0,
            string? invocation = null, string? cwd = null)
        {
            var useDotnet = mode == "framework-dependent" && invocation is null;
            var executable = Path.Combine(deployment, executableName);
            string[] arguments = useDotnet ? [Path.Combine(deployment, "Clc.Configuration.Tests.dll"), argument] : [argument];
            return RunPackageProcessAsync(cwd ?? workingDirectory, useDotnet ? dotnet : invocation ?? executable,
                arguments, packageCache, expectedExitCode, "DOTNET_BUNDLE_EXTRACT_BASE_DIR", cache,
                pathPrefix: invocation == executableName ? deployment : null, appHostDotnetRoot: appHostDotnetRoot);
        }

        async Task AssertIdentity(string deployment, string expectedName, string? invocation = null, string? cwd = null)
        {
            var found = await Run(deployment, "--clc-appdata-directory", invocation: invocation, cwd: cwd);
            Assert.Equal(ExpectedRoot(expectedName) + Environment.NewLine, found.StandardOutput);
            Assert.Empty(found.StandardError);

            var paths = ClcApplicationPaths.Resolve(expectedName, storageParent);
            Directory.CreateDirectory(paths.ConfigurationDirectory);
            File.WriteAllText(paths.ConfigurationFilePath, $$"""{"Deployment":"{{expectedName}}"}""");
            var initialized = await Run(deployment, operationalRoot, invocation: invocation, cwd: cwd);
            Assert.Equal($"{paths.ApplicationDataDirectory}{Environment.NewLine}{expectedName}{Environment.NewLine}", initialized.StandardOutput);
            Assert.Empty(initialized.StandardError);
        }

        var firstBase = (await Run(first, "--runtime-base")).StandardOutput.TrimEnd();
        var secondBase = (await Run(second, "--runtime-base")).StandardOutput.TrimEnd();
        if (mode == "self-extracting")
        {
            Assert.Equal(firstBase, secondBase);
            Assert.StartsWith(cache + Path.DirectorySeparatorChar, firstBase);
        }
        else
        {
            Assert.Equal(first, Path.TrimEndingDirectorySeparator(firstBase));
            Assert.Equal(second, Path.TrimEndingDirectorySeparator(secondBase));
        }
        await AssertIdentity(first, defaultName + "-a");
        await AssertIdentity(second, defaultName + "-b");

        if (mode == "self-extracting")
        {
            StampDeployment(firstBase, defaultName + "-cached");
            if (OperatingSystem.IsWindows())
            {
                var pathWithParentSegment = Path.Combine(first, "..", Path.GetFileName(second), executableName);
                var native = await RunPackageProcessAsync(workingDirectory, Path.Combine(first, executableName),
                    ["--launch-with-parent-segment", pathWithParentSegment], packageCache,
                    environmentName: "DOTNET_BUNDLE_EXTRACT_BASE_DIR", environmentValue: cache,
                    appHostDotnetRoot: appHostDotnetRoot);
                Assert.Equal(ClcApplicationPaths.Resolve(defaultName + "-b").ApplicationDataDirectory + Environment.NewLine,
                    native.StandardOutput);
                Assert.Empty(native.StandardError);

                var extractedDll = Path.Combine(firstBase, "Clc.Configuration.Tests.dll");
                var custom = await RunPackageProcessAsync(workingDirectory, Path.Combine(first, executableName),
                    ["--launch-with-custom-name", Path.Combine(second, executableName), extractedDll], packageCache,
                    environmentName: "DOTNET_BUNDLE_EXTRACT_BASE_DIR", environmentValue: cache,
                    appHostDotnetRoot: appHostDotnetRoot);
                Assert.Equal(ClcApplicationPaths.Resolve(defaultName + "-b").ApplicationDataDirectory + Environment.NewLine,
                    custom.StandardOutput);
                Assert.Empty(custom.StandardError);
            }
        }
        var relative = Path.GetRelativePath(workingDirectory, Path.Combine(second, executableName));
        await AssertIdentity(second, defaultName + "-b", relative);
        await AssertIdentity(first, defaultName + "-a", executableName, first);
        await AssertIdentity(second, defaultName + "-b", executableName);

        if (mode == "framework-dependent")
        {
            const string toolName = "clc-identity-fixture";
            var toolFeed = Path.Combine(root, "tool-feed");
            var toolPath = Path.Combine(root, "tool-launchers");
            await RunDotnetAsync(root, ["pack", project, "-c", GetBuildConfiguration(), "-o", toolFeed,
                "-p:PackAsTool=true", $"-p:PackageId={toolName}", $"-p:ToolCommandName={toolName}",
                "-p:Version=1.0.0"], packageCache, dotnet: dotnet);
            await RunDotnetAsync(root, ["tool", "install", toolName, "--version", "1.0.0",
                "--tool-path", toolPath, "--source", toolFeed], packageCache, dotnet: dotnet);
            var toolDll = Directory.GetFiles(toolPath, "Clc.Configuration.Tests.dll", SearchOption.AllDirectories).Single();
            StampDeployment(Path.GetDirectoryName(toolDll)!, defaultName + "-tool");
            StampDeployment(toolPath, defaultName + "-shim");
            var shim = Path.Combine(toolPath, OperatingSystem.IsWindows() ? toolName + ".exe" : toolName);
            var tool = await RunPackageProcessAsync(workingDirectory, shim, ["--clc-appdata-directory"], packageCache,
                appHostDotnetRoot: appHostDotnetRoot);
            Assert.Equal(ExpectedRoot(defaultName + "-tool") + Environment.NewLine,
                tool.StandardOutput);
            Assert.Empty(tool.StandardError);
        }

        StampDeployment(second, defaultName + "-restamped");
        await AssertIdentity(second, defaultName + "-restamped");
        await AssertIdentity(first, defaultName + "-a");

        var secondSettings = Path.Combine(second, "appsettings.json");
        File.Delete(secondSettings);
        await AssertIdentity(second, defaultName);
        File.WriteAllText(secondSettings, "{}");
        await AssertIdentity(second, defaultName);
        StampDeployment(second, "../REDACTED_SENTINEL");
        var invalid = await Run(second, "--clc-appdata-directory", expectedExitCode: 1);
        Assert.Empty(invalid.StandardOutput);
        Assert.Contains(secondSettings, invalid.StandardError);
        Assert.Contains("ClcConfiguration:ApplicationDirectoryName", invalid.StandardError);
        Assert.DoesNotContain("REDACTED_SENTINEL", invalid.StandardError);
    }

    private static void StampDeployment(string directory, string name) =>
        File.WriteAllText(Path.Combine(directory, "appsettings.json"),
            $$$"""{"ClcConfiguration":{"ApplicationDirectoryName":"{{{name}}}"}}""");

    private const string WindowsNativeLauncher = """
        internal static class NativeLauncher
        {
            internal static int Run(string executable, string invocation, string arguments)
            {
                const uint createNoWindow = 0x08000000;
                GetStartupInfoW(out var startup);
                var commandLine = new StringBuilder($"\"{invocation}\" {arguments}");
                // The explicit application name preserves the spelling used by the native launcher.
                if (!CreateProcessW(executable, commandLine, 0, 0, true, createNoWindow, 0, 0, in startup, out var child))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
                try
                {
                    if (WaitForSingleObject(child.Process, uint.MaxValue) != 0 ||
                        !GetExitCodeProcess(child.Process, out var exitCode))
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    }
                    return exitCode;
                }
                finally
                {
                    CloseHandle(child.Thread);
                    CloseHandle(child.Process);
                }
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct StartupInfo
            {
                public uint Size;
                public nint Reserved, Desktop, Title;
                public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
                public ushort ShowWindow, ReservedSize;
                public nint ReservedBytes, StandardInput, StandardOutput, StandardError;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct ProcessInformation
            {
                public nint Process, Thread;
                public uint ProcessId, ThreadId;
            }

            [DllImport("kernel32.dll", ExactSpelling = true)]
            private static extern void GetStartupInfoW(out StartupInfo startup);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine, nint processAttributes,
                nint threadAttributes, bool inheritHandles, uint creationFlags, nint environment, nint currentDirectory,
                in StartupInfo startup, out ProcessInformation process);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            private static extern bool GetExitCodeProcess(nint process, out int exitCode);

            [DllImport("kernel32.dll", ExactSpelling = true)]
            private static extern bool CloseHandle(nint handle);
        }
        """;

    private static async Task<(string Project, string PackageCache)> CreateReleaseSafeguardConsumer(
        string root, string program, string additionalPackageReference = "", string targetFramework = "net10.0")
    {
        var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
        var cache = Path.Combine(root, "packages");
        var consumer = Directory.CreateDirectory(Path.Combine(root, "consumer")).FullName;
        var repository = FindRepositoryRoot();
        var version = ResolvePackageVersion();
        if (targetFramework == "net10.0")
        {
            File.Copy(Path.Combine(repository, "global.json"), Path.Combine(root, "global.json"));
        }
        await RunDotnetAsync(repository,
            ["pack", Path.Combine(repository, "src", "Clc.Configuration", "Clc.Configuration.csproj"),
             "-c", GetBuildConfiguration(), "--no-build", "--no-restore", "-o", feed,
             $"-p:Version={version}", $"-p:PackageVersion={version}"], cache);
        WritePackageSources(root, feed);

        var project = Path.Combine(consumer, "Clc.Configuration.Tests.csproj");
        File.WriteAllText(project, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>{{targetFramework}}</TargetFramework>
                <OutputType>Exe</OutputType>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Clc.Configuration" Version="{{version}}" />
                {{additionalPackageReference}}
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(consumer, "Program.cs"), program);
        return (project, cache);
    }
}
