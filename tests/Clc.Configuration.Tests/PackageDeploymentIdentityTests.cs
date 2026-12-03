using System.Runtime.InteropServices;

namespace Clc.Configuration.Tests;

public sealed partial class PackageConsumerTests
{
    [Theory]
    [InlineData("framework-dependent")]
    [InlineData("self-contained")]
    [InlineData("single-file")]
    [InlineData("self-extracting")]
    public async Task PublishedProcessesUseDeploymentLocalIdentity(string mode)
    {
        using var temporary = new TemporaryDirectory();
        var root = temporary.Path;
        var defaultName = $"clc-published-{Guid.NewGuid():N}";
        var (project, packageCache) = await CreateReleaseSafeguardConsumer(root, $$"""
            using Clc.Configuration;
            using Microsoft.Extensions.Hosting;

            const string defaultName = "{{defaultName}}";
            if (ClcConfigurationCommandLine.TryHandle(args, defaultName, out var exitCode))
            {
                return exitCode;
            }
            if (args is ["--runtime-base"])
            {
                Console.WriteLine(AppContext.BaseDirectory);
                return 0;
            }

            var paths = ApplicationDirectoryResolver.Resolve(defaultName, programDataRoot: args[0]);
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            ClcConfigurationBuilderExtensions.AddClcConfiguration(builder, paths);
            Console.WriteLine(builder.GetClcApplicationPaths().ApplicationDataDirectory);
            Console.WriteLine(builder.Configuration["Deployment"]);
            return 0;
            """, """<PackageReference Include="Microsoft.Extensions.Hosting" Version="10.0.0" />""");

        var rid = RuntimeInformation.RuntimeIdentifier;
        string[] publishOptions = mode switch
        {
            "framework-dependent" => ["--self-contained", "false"],
            "self-contained" => ["-r", rid, "--self-contained", "true"],
            "single-file" => ["-r", rid, "--self-contained", "false", "-p:PublishSingleFile=true"],
            _ => ["-r", rid, "--self-contained", "false", "-p:PublishSingleFile=true", "-p:IncludeAllContentForSelfExtract=true"]
        };
        var publish = Path.Combine(root, "publish");
        await RunDotnetAsync(root, ["publish", project, "-c", GetBuildConfiguration(), "-o", publish, .. publishOptions], packageCache);

        var workingDirectory = Directory.CreateDirectory(Path.Combine(root, "working")).FullName;
        var first = Path.Combine(root, "deployment-a");
        var second = Path.Combine(root, "deployment-b");
        var cache = Path.Combine(root, "bundle-cache");
        var operationalRoot = Path.Combine(root, "appdata");
        CopyTree(publish, first);
        CopyTree(publish, second);
        StampDeployment(workingDirectory, defaultName + "-cwd");
        StampDeployment(first, defaultName + "-a");
        StampDeployment(second, defaultName + "-b");

        Task<ProcessResult> Run(string deployment, string argument, int expectedExitCode = 0)
        {
            var useDotnet = mode == "framework-dependent";
            var executable = Path.Combine(deployment, OperatingSystem.IsWindows() ? "Clc.Configuration.Tests.exe" : "Clc.Configuration.Tests");
            string[] arguments = useDotnet ? [Path.Combine(deployment, "Clc.Configuration.Tests.dll"), argument] : [argument];
            return RunPackageProcessAsync(workingDirectory, useDotnet ? "dotnet" : executable,
                arguments, packageCache, expectedExitCode, "DOTNET_BUNDLE_EXTRACT_BASE_DIR", cache);
        }

        async Task AssertIdentity(string deployment, string expectedName)
        {
            var found = await Run(deployment, "--clc-appdata-directory");
            Assert.Equal(ClcApplicationPaths.Resolve(expectedName).ApplicationDataDirectory + Environment.NewLine, found.StandardOutput);
            Assert.Empty(found.StandardError);

            var paths = ClcApplicationPaths.Resolve(expectedName, operationalRoot);
            Directory.CreateDirectory(paths.ConfigurationDirectory);
            File.WriteAllText(paths.ConfigurationFilePath, $$"""{"Deployment":"{{expectedName}}"}""");
            var initialized = await Run(deployment, operationalRoot);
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

    private static async Task<(string Project, string PackageCache)> CreateReleaseSafeguardConsumer(
        string root, string program, string additionalPackageReference = "")
    {
        var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
        var cache = Path.Combine(root, "packages");
        var consumer = Directory.CreateDirectory(Path.Combine(root, "consumer")).FullName;
        var repository = FindRepositoryRoot();
        var version = ResolvePackageVersion();
        File.Copy(Path.Combine(repository, "global.json"), Path.Combine(root, "global.json"));
        await RunDotnetAsync(repository,
            ["pack", Path.Combine(repository, "src", "Clc.Configuration", "Clc.Configuration.csproj"),
             "-c", GetBuildConfiguration(), "--no-build", "--no-restore", "-o", feed,
             $"-p:Version={version}", $"-p:PackageVersion={version}"], cache);
        WritePackageSources(root, feed);

        var project = Path.Combine(consumer, "Clc.Configuration.Tests.csproj");
        File.WriteAllText(project, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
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
