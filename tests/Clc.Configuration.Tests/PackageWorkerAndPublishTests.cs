using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace Clc.Configuration.Tests;

public sealed partial class PackageConsumerTests
{
    private const string WorkerFixtureProgram = """
        using Clc.Configuration;
        using Clc.Configuration.Testing;

        const string applicationDirectoryName = "APPLICATION_DIRECTORY_NAME_PLACEHOLDER";
        var paths = ClcApplicationPaths.Resolve(applicationDirectoryName);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [], EnvironmentName = "Production"
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ambient:Only"] = "must-disappear", ["http_ports"] = "8080"
        });
        try
        {
            builder.AddClcConfiguration(applicationDirectoryName);
            throw new InvalidOperationException("A unique missing conventional file unexpectedly loaded.");
        }
        catch (ClcConfigurationException error)
        {
            if (error.Reason != ClcConfigurationErrorReason.MissingFile || error.FilePath != paths.ConfigurationFilePath)
            {
                throw;
            }
        }
        // The public bootstrap integration is also available from the packed assembly.
        // Its missing-example failure must not create anything under machine ProgramData.
        try
        {
            builder.AddClcConfigurationWithBootstrap(applicationDirectoryName,
                exampleConfigurationPath: Path.Combine(AppContext.BaseDirectory, "absent-example.json"));
            throw new InvalidOperationException("A missing example unexpectedly bootstrapped configuration.");
        }
        catch (ClcConfigurationException error) when (error.Reason == ClcConfigurationErrorReason.ExampleFileMissing)
        {
        }
        builder.Configuration.AddClcConfigurationForTesting(new Dictionary<string, string?>
        {
            ["Worker:Value"] = "package-backed-worker"
        });
        builder.Services.AddHostedService<ProbeWorker>();
        using var host = builder.Build();
        await host.StartAsync();
        await host.StopAsync();
        if (Directory.Exists(paths.ApplicationDataDirectory))
        {
            throw new InvalidOperationException("The worker created a conventional configuration directory.");
        }

        internal sealed class ProbeWorker(IConfiguration configuration, IHostEnvironment environment) : IHostedService
        {
            public Task StartAsync(CancellationToken cancellationToken)
            {
                if (configuration["Worker:Value"] != "package-backed-worker" ||
                    configuration["Ambient:Only"] is not null || configuration["http_ports"] != "8080" ||
                    environment.EnvironmentName != "Production")
                {
                    throw new InvalidOperationException("Worker configuration or host identity was not preserved.");
                }
                Console.WriteLine("Started package-backed Generic Host worker.");
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """;

    [Fact]
    public async Task PackedNuGetPackageSupportsWorkersAndGuardsPublishOutput()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var packageFeed = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "feed")).FullName;
        var packageCache = Path.Combine(temporaryDirectory.Path, "nuget-cache");
        var consumerDirectory = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "worker")).FullName;
        var configuration = GetBuildConfiguration();
        var repositoryRoot = FindRepositoryRoot();
        File.Copy(Path.Combine(repositoryRoot, "global.json"), Path.Combine(temporaryDirectory.Path, "global.json"));
        var expectedVersion = ResolvePackageVersion();
        var projectPath = Path.Combine(consumerDirectory, "Clc.Configuration.Worker.csproj");
        var template = Path.Combine(repositoryRoot, "samples", "Clc.Configuration.Worker");
        File.Copy(Path.Combine(template, "Clc.Configuration.Worker.csproj"), projectPath);
        File.Copy(Path.Combine(template, "Program.cs"), Path.Combine(consumerDirectory, "Program.cs"));
        Directory.CreateDirectory(Path.Combine(consumerDirectory, "config"));
        File.Copy(Path.Combine(template, "config", "example.json"), Path.Combine(consumerDirectory, "config", "example.json"));
        var project = XDocument.Load(projectPath);
        project.Descendants("PackageReference").Single(item => (string?)item.Attribute("Include") == "Clc.Configuration")
            .SetAttributeValue("Version", expectedVersion);
        project.Save(projectPath);

        await RunDotnetAsync(repositoryRoot,
            ["pack", Path.Combine(repositoryRoot, "src", "Clc.Configuration", "Clc.Configuration.csproj"),
             "--configuration", configuration, "--no-build", "--no-restore", "--output", packageFeed,
             $"-p:Version={expectedVersion}", $"-p:PackageVersion={expectedVersion}"], packageCache);
        using (var package = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(packageFeed, "*.nupkg"))))
        {
            Assert.NotNull(package.GetEntry("buildTransitive/Clc.Configuration.targets"));
            Assert.DoesNotContain(GetPackageMetadata(package).Descendants(),
                item => item.Name.LocalName == "frameworkReference");
        }
        var sources = WritePackageSources(temporaryDirectory.Path, packageFeed);
        await RunDotnetAsync(consumerDirectory,
            ["restore", projectPath, "--configfile", sources,
             "--packages", packageCache], packageCache);

        var runtimeHost = CreateBaseRuntime(Path.Combine(temporaryDirectory.Path, "base-runtime"));
        var runtimes = await RunDotnetAsync(temporaryDirectory.Path, ["--list-runtimes"], packageCache, dotnet: runtimeHost);
        Assert.StartsWith("Microsoft.NETCore.App ", runtimes.StandardOutput);
        Assert.Single(runtimes.StandardOutput.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));

        var publishRoot = Path.Combine(temporaryDirectory.Path, "publish");
        async Task<ProcessResult> Publish(string name, string? enabled, int expectedExitCode = 0, string? lateItemBefore = null)
        {
            var arguments = new List<string>
            {
                "publish", projectPath, "--configuration", configuration, "--no-restore",
                "--output", Path.Combine(publishRoot, name), $"-p:GuardCase={name}"
            };
            if (enabled is not null) { arguments.Add($"-p:ClcConfigurationValidatePublish={enabled}"); }
            if (lateItemBefore is not null) { arguments.Add($"-p:LateItemBefore={lateItemBefore}"); }
            return await RunDotnetAsync(consumerDirectory, arguments, packageCache, expectedExitCode);
        }

        // Compile and publish the actual sample with package references, never project references.
        await Publish("sample", null);
        Assert.Equal(File.ReadAllText(Path.Combine(template, "config", "example.json")),
            File.ReadAllText(Path.Combine(publishRoot, "sample", "config", "example.json")));
        var sampleAssembly = Path.Combine(publishRoot, "sample", "Clc.Configuration.Worker.dll");
        var discovery = await RunDotnetAsync(temporaryDirectory.Path,
            [sampleAssembly, "--clc-appdata-directory"], packageCache, dotnet: runtimeHost);
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "clc-apps");
        Assert.Equal(Path.Combine(parent, "clc-configuration-worker") + Environment.NewLine,
            discovery.StandardOutput);
        Assert.Empty(discovery.StandardError);
        var previewName = $"clc-worker-preview-{Guid.NewGuid():N}";
        File.WriteAllText(Path.Combine(publishRoot, "sample", "appsettings.json"),
            $$"""{"ClcConfiguration":{ "ApplicationDirectoryName":"{{previewName}}" } }""");
        var preview = await RunDotnetAsync(temporaryDirectory.Path,
            [sampleAssembly, "--clc-appdata-directory"], packageCache, dotnet: runtimeHost);
        Assert.Equal(Path.Combine(parent, previewName) + Environment.NewLine, preview.StandardOutput);
        Assert.Empty(preview.StandardError);
        Assert.False(Directory.Exists(Path.Combine(parent, previewName)));
        using (var runtime = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(publishRoot, "sample", "Clc.Configuration.Worker.runtimeconfig.json"))))
        {
            Assert.Equal("Microsoft.NETCore.App", runtime.RootElement.GetProperty("runtimeOptions")
                .GetProperty("framework").GetProperty("name").GetString());
            Assert.False(runtime.RootElement.GetProperty("runtimeOptions").TryGetProperty("frameworks", out _));
        }
        using (var dependencies = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(publishRoot, "sample", "Clc.Configuration.Worker.deps.json"))))
        {
            Assert.DoesNotContain(dependencies.RootElement.GetProperty("libraries").EnumerateObject(),
                item => item.Name.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal));
        }

        // The published fixture runs a real hosted service, but never provisions machine ProgramData.
        var name = $"clc-worker-package-{Guid.NewGuid():N}";
        Assert.False(Directory.Exists(ClcApplicationPaths.Resolve(name).ApplicationDataDirectory));
        File.WriteAllText(Path.Combine(consumerDirectory, "Program.cs"),
            WorkerFixtureProgram.Replace("APPLICATION_DIRECTORY_NAME_PLACEHOLDER", name));
        await Publish("worker", "true");
        var worker = await RunDotnetAsync(temporaryDirectory.Path,
            [Path.Combine(publishRoot, "worker", "Clc.Configuration.Worker.dll")], packageCache, dotnet: runtimeHost);
        Assert.Contains("Started package-backed Generic Host worker.", worker.StandardOutput);
        Assert.False(Directory.Exists(ClcApplicationPaths.Resolve(name).ApplicationDataDirectory));

        var fixtureDirectory = Directory.CreateDirectory(Path.Combine(consumerDirectory, "Fixtures")).FullName;
        const string sentinel = "{\"PublishGuard\":\"HARMLESS_SENTINEL\"}";
        File.WriteAllText(Path.Combine(fixtureDirectory, "application.json"), sentinel);
        File.WriteAllText(Path.Combine(fixtureDirectory, "payload.json"), "{}");
        File.WriteAllText(Path.Combine(fixtureDirectory, "application.Example.json"), "{}");
        File.WriteAllText(Path.Combine(fixtureDirectory, "example.json"), "{}");
        project.Root!.Add(XElement.Parse("""
            <ItemGroup>
              <Content Remove="config/example.json" />
              <None Remove="Fixtures/**/*" />
              <Content Remove="Fixtures/**/*" />
              <Content Include="Fixtures/application.Example.json" Link="application.Example.json" CopyToPublishDirectory="PreserveNewest" />
              <Content Include="Fixtures/example.json" Link="Config/example.json" CopyToPublishDirectory="PreserveNewest" />
              <Content Include="Fixtures/application.json" Link="application.json" CopyToPublishDirectory="PreserveNewest"
                       Condition="'$(GuardCase)' == 'root' Or '$(GuardCase)' == 'default-on' Or '$(GuardCase)' == 'invalid-optout' Or '$(GuardCase)' == 'explicit-off'" />
              <Content Include="Fixtures/payload.json" Link="nested/ApPlIcAtIoN.JsOn" CopyToPublishDirectory="PreserveNewest"
                       Condition="'$(GuardCase)' == 'renamed-output'" />
              <Content Include="Fixtures/application.json" Link="nested/renamed.json" CopyToPublishDirectory="PreserveNewest"
                       Condition="'$(GuardCase)' == 'renamed-source'" />
              <Content Include="Fixtures/application.json" Link="application.json" CopyToPublishDirectory="Never"
                       Condition="'$(GuardCase)' == 'excluded'" />
            </ItemGroup>
            """));
        project.Root.Add(XElement.Parse("""
            <Target Name="AddLatePublishItem" BeforeTargets="$(LateItemBefore)" Condition="'$(LateItemBefore)' != ''">
              <ItemGroup>
                <ResolvedFileToPublish Include="Fixtures/application.json" RelativePath="config/application.json"
                                       CopyToPublishDirectory="PreserveNewest" />
              </ItemGroup>
            </Target>
            """));
        project.Save(projectPath);

        async Task AssertLateFileRejected(string beforeTarget)
        {
            var result = await Publish(beforeTarget, null, expectedExitCode: 1, lateItemBefore: beforeTarget);
            Assert.Contains("CLC_CONFIG001", result.StandardOutput + result.StandardError);
            Assert.False(File.Exists(Path.Combine(publishRoot, beforeTarget, "config", "application.json")));
        }

        await AssertLateFileRejected("ComputeFilesToPublish");
        foreach (var allowed in new[] { "examples", "excluded" })
        {
            await Publish(allowed, "true");
            Assert.True(File.Exists(Path.Combine(publishRoot, allowed, "application.Example.json")));
            Assert.True(File.Exists(Path.Combine(publishRoot, allowed, "Config", "example.json")));
            Assert.False(File.Exists(Path.Combine(publishRoot, allowed, "application.json")));
        }
        // The guard does not alter an ordinary build or silently drop files.
        await RunDotnetAsync(consumerDirectory,
            ["build", projectPath, "--configuration", configuration, "--no-restore",
             "-p:GuardCase=root", "-p:ClcConfigurationValidatePublish=true"], packageCache);
        foreach (var forbidden in new[] { "root", "renamed-output", "renamed-source" })
        {
            var result = await Publish(forbidden, "true", expectedExitCode: 1);
            Assert.Contains("CLC_CONFIG001", result.StandardOutput + result.StandardError);
            Assert.DoesNotContain("HARMLESS_SENTINEL", result.StandardOutput + result.StandardError);
        }
        var defaultFailure = await Publish("default-on", null, expectedExitCode: 1);
        Assert.Contains("CLC_CONFIG001", defaultFailure.StandardOutput + defaultFailure.StandardError);
        var typoFailure = await Publish("invalid-optout", "fasle", expectedExitCode: 1);
        Assert.Contains("CLC_CONFIG001", typoFailure.StandardOutput + typoFailure.StandardError);
        await Publish("explicit-off", "false");
        Assert.Equal(sentinel, File.ReadAllText(Path.Combine(publishRoot, "explicit-off", "application.json")));
        Assert.Equal(sentinel, File.ReadAllText(Path.Combine(fixtureDirectory, "application.json")));

        publishRoot = Path.Combine(temporaryDirectory.Path, "single-file");
        project.Root.Add(XElement.Parse("""
            <PropertyGroup>
              <PublishSingleFile>true</PublishSingleFile>
              <UseCurrentRuntimeIdentifier>true</UseCurrentRuntimeIdentifier>
              <SelfContained>false</SelfContained>
              <IncludeAllContentForSelfExtract>true</IncludeAllContentForSelfExtract>
            </PropertyGroup>
            """));
        project.Root.Add(XElement.Parse("""
            <ItemGroup>
              <Content Update="Fixtures/**/*" ExcludeFromSingleFile="false" />
            </ItemGroup>
            """));
        project.Save(projectPath);
        File.WriteAllText(Path.Combine(fixtureDirectory, "example.json"), """{"Example":"BUNDLED_EXAMPLE"}""");
        await RunDotnetAsync(consumerDirectory,
            ["restore", projectPath, "--configfile", sources, "--packages", packageCache], packageCache);

        var executable = OperatingSystem.IsWindows() ? "Clc.Configuration.Worker.exe" : "Clc.Configuration.Worker";
        await AssertLateFileRejected("ComputeFilesToPublish");
        await AssertLateFileRejected("GeneratePublishDependencyFile");
        Assert.False(File.Exists(Path.Combine(publishRoot, "GeneratePublishDependencyFile", executable)));
        foreach (var forbidden in new[] { "root", "renamed-output", "renamed-source" })
        {
            var result = await Publish(forbidden, null, expectedExitCode: 1);
            Assert.Contains("CLC_CONFIG001", result.StandardOutput + result.StandardError);
            Assert.False(File.Exists(Path.Combine(publishRoot, forbidden, executable)));
        }

        await Publish("excluded", null);
        var bundle = File.ReadAllBytes(Path.Combine(publishRoot, "excluded", executable));
        Assert.True(bundle.AsSpan().IndexOf("BUNDLED_EXAMPLE"u8) >= 0);
        Assert.Equal(-1, bundle.AsSpan().IndexOf("HARMLESS_SENTINEL"u8));

        await Publish("explicit-off", "false");
        bundle = File.ReadAllBytes(Path.Combine(publishRoot, "explicit-off", executable));
        Assert.True(bundle.AsSpan().IndexOf("HARMLESS_SENTINEL"u8) >= 0);
    }
}
