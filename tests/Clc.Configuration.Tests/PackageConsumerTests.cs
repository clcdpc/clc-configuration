using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Clc.Configuration.Tests;

public sealed partial class PackageConsumerTests
{
    private const string FixtureConsumerProgram = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Threading.Tasks;
        using Clc.Configuration;
        using Clc.Configuration.Testing;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Hosting;
        using Microsoft.Extensions.Configuration;
        using Microsoft.Extensions.Hosting;

        public static class Program
        {
            private const string ApplicationDirectoryName = "APPLICATION_DIRECTORY_NAME_PLACEHOLDER";

            public static async Task<int> Main(string[] args)
            {
                // Discovery must return before any host, config, logging, or fixture setup.
                if (ClcConfigurationCommandLine.TryHandle(args, ApplicationDirectoryName, out var exitCode))
                {
                    return exitCode;
                }

                if (args is ["--probe-explicit", var file])
                {
                    try
                    {
                        ClcConfigurationReader.Load(ApplicationDirectoryName);
                        throw new InvalidOperationException("Unexpected explicit-name configuration.");
                    }
                    catch (ClcConfigurationException e) when (e.Reason == ClcConfigurationErrorReason.MissingFile &&
                        e.FilePath == ClcApplicationPaths.Resolve(ApplicationDirectoryName).ConfigurationFilePath)
                    {
                    }
                    Console.WriteLine(ClcConfigurationReader.LoadFromFile(ApplicationDirectoryName, file)["Deployment"]);
                    return 0;
                }

                if (args is ["--probe-deployment", var temporaryRoot])
                {
                    // Set competing providers in this process only. The deployed file alone selects the directory.
                    Environment.SetEnvironmentVariable("ClcConfiguration__ApplicationDirectoryName", "from-environment");
                    var probe = WebApplication.CreateBuilder(new WebApplicationOptions
                    {
                        Args = ["--ClcConfiguration:ApplicationDirectoryName", "from-command-line"],
                        ContentRootPath = AppContext.BaseDirectory,
                        EnvironmentName = Environments.Production
                    });
                    probe.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ClcConfiguration:ApplicationDirectoryName"] = "from-provider",
                        ["http_ports"] = "8080"
                    });

                    // Exercise public startup against the unprovisioned machine path, then use the same
                    // resolver and initialization with the test assembly's isolated operational root.
                    var selected = ApplicationDirectoryResolver.Resolve(ApplicationDirectoryName, programDataRoot: temporaryRoot);
                    try
                    {
                        probe.AddClcConfiguration(ApplicationDirectoryName);
                        throw new InvalidOperationException("Unexpected machine configuration.");
                    }
                    catch (ClcConfigurationException e) when (e.Reason == ClcConfigurationErrorReason.MissingFile &&
                        e.FilePath == ClcApplicationPaths.Resolve(selected.ApplicationDirectoryName).ConfigurationFilePath)
                    {
                    }

                    ClcConfigurationBuilderExtensions.AddClcConfiguration(probe, selected);
                    if (probe.Configuration["ConnectionStrings:LocalOnly"] != null ||
                        probe.Configuration["ClcConfiguration:ApplicationDirectoryName"] != null ||
                        probe.Configuration["http_ports"] != "8080")
                    {
                        throw new InvalidOperationException("Unexpected retained provider settings.");
                    }
                    Console.WriteLine(probe.GetClcApplicationPaths().ApplicationDataDirectory);
                    Console.WriteLine(probe.Configuration["Deployment"]);
                    return 0;
                }

                if (args.Length != 0)
                {
                    throw new ArgumentException("This isolated package consumer does not accept arguments.");
                }

                var commonApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (string.IsNullOrWhiteSpace(commonApplicationData) || !Path.IsPathFullyQualified(commonApplicationData))
                {
                    throw new InvalidOperationException("The operating-system CommonApplicationData directory is unavailable.");
                }

                var applicationDirectoryName = ApplicationDirectoryName;
                var applicationDirectory = Path.Combine(commonApplicationData, applicationDirectoryName);
                var configurationPath = Path.Combine(applicationDirectory, "Config", "application.json");
                if (Directory.Exists(applicationDirectory) || File.Exists(applicationDirectory) || File.Exists(configurationPath))
                {
                    throw new IOException("The unique package consumer path already exists; refusing to overwrite it.");
                }

                // Probe the fixed production path only with a unique absent name; this call is read-only.
                var productionBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
                try
                {
                    productionBuilder.AddClcConfiguration(applicationDirectoryName);
                    throw new InvalidOperationException("The public startup extension unexpectedly loaded a missing file.");
                }
                catch (ClcConfigurationException exception)
                {
                    if (exception.Reason != ClcConfigurationErrorReason.MissingFile || exception.FilePath != configurationPath)
                    {
                        throw;
                    }
                }

                if (Directory.Exists(applicationDirectory) || File.Exists(configurationPath))
                {
                    throw new InvalidOperationException("The public startup extension created a configuration fixture.");
                }

                using (var jsonFixture = ClcConfigurationTesting.CreateJsonFile(
                    "{\"DeploymentProbe\":\"loaded-without-host\"}"))
                {
                    var deploymentConfiguration = ClcConfigurationReader.LoadFromFile(
                        "clc-package-test",
                        jsonFixture.FilePath);
                    if (deploymentConfiguration["DeploymentProbe"] != "loaded-without-host")
                    {
                        throw new InvalidOperationException("The packaged hostless reader did not load its fixture.");
                    }
                }

                var testConfiguration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["urls"] = "http://127.0.0.1:0",
                        ["Removed:Provider"] = "should-be-removed"
                    })
                    .AddClcConfigurationForTesting(new Dictionary<string, string?>
                    {
                        ["Testing:Fixture"] = "loaded-from-testing-helper"
                    })
                    .Build();
                if (testConfiguration["Testing:Fixture"] != "loaded-from-testing-helper" ||
                    testConfiguration["urls"] != "http://127.0.0.1:0" ||
                    testConfiguration["Removed:Provider"] is not null)
                {
                    throw new InvalidOperationException("The packaged testing helper did not replace and preserve its providers.");
                }

                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Consumer:Fixture"] = "ambient-value",
                    ["Ambient:Only"] = "should-be-removed",
                    ["urls"] = "http://127.0.0.1:0"
                });
                builder.Configuration.AddClcConfigurationForTesting(new Dictionary<string, string?>
                {
                    ["Consumer:Fixture"] = "loaded-from-package"
                });

                await using var app = builder.Build();
                if (app.Configuration["Consumer:Fixture"] != "loaded-from-package" ||
                    app.Configuration["Ambient:Only"] is not null ||
                    app.Configuration["urls"] != "http://127.0.0.1:0")
                {
                    throw new InvalidOperationException("The packed testing helper did not replace providers and retain listener settings.");
                }

                await app.StartAsync();
                await app.StopAsync();
                Console.WriteLine("Loaded packed test settings and started an isolated host.");
                return 0;
            }
        }
        """;

    [Fact]
    public async Task PackedNuGetPackageLoadsHostlessFixturesAndStartsAnIsolatedConsumer()
    {
        using var temporaryDirectory = new TemporaryDirectory();

        var packageFeed = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "feed")).FullName;
        var packageCache = Path.Combine(temporaryDirectory.Path, "nuget-cache");
        var consumerDirectory = Directory.CreateDirectory(Path.Combine(temporaryDirectory.Path, "consumer")).FullName;

        var configuration = GetBuildConfiguration();
        var repositoryRoot = FindRepositoryRoot();
        var libraryProject = Path.Combine(repositoryRoot, "src", "Clc.Configuration", "Clc.Configuration.csproj");
        var expectedPackageVersion = ResolvePackageVersion();
        CopyConsumerProject(consumerDirectory, expectedPackageVersion);
        var applicationDirectoryName = $"clc-package-consumer-{Guid.NewGuid():N}";
        var paths = ClcApplicationPaths.Resolve(applicationDirectoryName);
        Assert.False(Directory.Exists(paths.ApplicationDataDirectory));
        File.WriteAllText(Path.Combine(consumerDirectory, "Program.cs"),
            FixtureConsumerProgram.Replace("APPLICATION_DIRECTORY_NAME_PLACEHOLDER", applicationDirectoryName));
        Assert.Equal(expectedPackageVersion, GetConsumerPackageVersion(consumerDirectory));
        var consumerProject = Path.Combine(consumerDirectory, "Clc.Configuration.Consumer.csproj");
        File.WriteAllText(Path.Combine(consumerDirectory, "appsettings.json"), "{}");
        File.WriteAllText(Path.Combine(consumerDirectory, "appsettings.Production.json"),
            """{"ClcConfiguration":{"ApplicationDirectoryName":"wrong-environment-file"}}""");
        var sources = WritePackageSources(temporaryDirectory.Path, packageFeed);

        await RunDotnetAsync(
            repositoryRoot,
            [
                "pack", libraryProject, "--configuration", configuration, "--no-build", "--no-restore", "--output", packageFeed,
                $"-p:Version={expectedPackageVersion}", $"-p:PackageVersion={expectedPackageVersion}"
            ],
            packageCache);

        Assert.False(Directory.Exists(packageCache));
        await RunDotnetAsync(
            consumerDirectory,
            [
                "restore", consumerProject, "--configfile", sources, "--packages", packageCache,
                $"-p:Version={expectedPackageVersion}", $"-p:PackageVersion={expectedPackageVersion}"
            ],
            packageCache);

        var packagePath = Assert.Single(Directory.GetFiles(packageFeed, "*.nupkg"));
        Assert.Equal(expectedPackageVersion, GetPackageMetadataValue(packagePath, "version"));
        Assert.Equal("Clc.Configuration", GetPackageMetadataValue(packagePath, "id"));
        Assert.Equal("Central Library Consortium", GetPackageMetadataValue(packagePath, "authors"));

        using (var package = ZipFile.OpenRead(packagePath))
        {
            var metadata = GetPackageMetadata(package);
            var license = metadata.Elements().Single(element => element.Name.LocalName == "license");
            Assert.Equal("expression", (string?)license.Attribute("type"));
            Assert.Equal("MIT", license.Value);
            Assert.Equal(
                "https://github.com/clcdpc/clc-configuration",
                (string?)metadata.Elements().Single(element => element.Name.LocalName == "repository").Attribute("url"));
            Assert.Equal("git", (string?)metadata.Elements().Single(element => element.Name.LocalName == "repository").Attribute("type"));
            Assert.Equal("README.md", metadata.Elements().Single(element => element.Name.LocalName == "readme").Value);
            Assert.NotNull(package.GetEntry("README.md"));
            Assert.NotNull(package.GetEntry("LICENSE"));
        }

        var cachedAssemblyPath = Path.Combine(
            packageCache,
            "clc.configuration",
            expectedPackageVersion.ToLowerInvariant(),
            "lib",
            "net10.0",
            "Clc.Configuration.dll");
        Assert.True(File.Exists(cachedAssemblyPath), "Restore did not install the package in the isolated cache.");
        Assert.Equal(
            GetPackedAssemblyHash(packagePath),
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cachedAssemblyPath))));

        await RunDotnetAsync(
            consumerDirectory,
            [
                "build", consumerProject, "--configuration", configuration, "--no-restore",
                $"-p:Version={expectedPackageVersion}", $"-p:PackageVersion={expectedPackageVersion}"
            ],
            packageCache);

        // Publish and invoke the actual package-backed binary, not dotnet run. This also
        // runs in CI on both Windows and Linux, before any conventional file exists.
        var publishDirectory = Path.Combine(temporaryDirectory.Path, "published consumer");
        await RunDotnetAsync(
            consumerDirectory,
            [
                "publish", consumerProject, "--configuration", configuration, "--no-build", "--no-restore",
                "--output", publishDirectory,
                $"-p:Version={expectedPackageVersion}", $"-p:PackageVersion={expectedPackageVersion}"
            ],
            packageCache);
        var assembly = Path.Combine(publishDirectory, "Clc.Configuration.Tests.dll");
        var filesBefore = Directory.GetFiles(publishDirectory, "*", SearchOption.AllDirectories).Order().ToArray();
        var discovery = await RunDotnetAsync(
            temporaryDirectory.Path, [assembly, "--clc-appdata-directory"], packageCache);
        Assert.Equal(paths.ApplicationDataDirectory + Environment.NewLine, discovery.StandardOutput);
        Assert.Empty(discovery.StandardError);

        foreach (var arguments in new string[][]
        {
            ["--clc-appdata-directory", "SECRET"],
            ["SECRET", "--clc-appdata-directory"],
            ["--clc-appdata-directory", "--clc-appdata-directory"],
            ["--clc-appdata-directory=SECRET"],
            ["--clc-appdata-directory:SECRET"]
        })
        {
            var invalid = await RunDotnetAsync(
                temporaryDirectory.Path, [assembly, .. arguments], packageCache, expectedExitCode: 2);
            Assert.Empty(invalid.StandardOutput);
            Assert.Equal("Use --clc-appdata-directory alone, without a value or other arguments." + Environment.NewLine,
                invalid.StandardError);
        }

        Assert.False(Directory.Exists(paths.ApplicationDataDirectory));
        Assert.False(File.Exists(paths.ConfigurationFilePath));
        Assert.Equal(filesBefore, Directory.GetFiles(publishDirectory, "*", SearchOption.AllDirectories).Order().ToArray());

        await VerifySideBySideDeployments(temporaryDirectory.Path, assembly, applicationDirectoryName, packageCache);

        var runResult = await RunDotnetAsync(
            consumerDirectory,
            [
                "run", "--project", consumerProject, "--configuration", configuration, "--no-build", "--no-restore",
                $"-p:Version={expectedPackageVersion}", $"-p:PackageVersion={expectedPackageVersion}"
            ],
            packageCache);

        var output = runResult.StandardOutput + runResult.StandardError;
        Assert.Contains("Loaded packed test settings and started an isolated host.", output);
        Assert.DoesNotContain("SECRET", output);
    }

    private static async Task VerifySideBySideDeployments(string workingDirectory, string publishedAssembly,
        string defaultName, string packageCache)
    {
        var publish = Path.GetDirectoryName(publishedAssembly)!;
        var operationalRoot = Path.Combine(workingDirectory, "appdata");
        var previewName = defaultName + "-preview";
        var settings = $$$"""{"ClcConfiguration":{"ApplicationDirectoryName":"{{{previewName}}}"},"ConnectionStrings":{"LocalOnly":"removed"}}""";
        File.WriteAllText(Path.Combine(workingDirectory, "appsettings.json"),
            """{"ClcConfiguration":{"ApplicationDirectoryName":"wrong-working-directory"}}""");

        // Re-copy the exact same publish output and reapply the preview stamp on each deployment.
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var name in new[] { defaultName, previewName })
            {
                var deployment = Directory.CreateDirectory(Path.Combine(workingDirectory, name)).FullName;
                CopyTree(publish, deployment, overwrite: true);
                if (name == previewName)
                {
                    File.WriteAllText(Path.Combine(deployment, "appsettings.json"), settings);
                }
                var assembly = Path.Combine(deployment, Path.GetFileName(publishedAssembly));
                var machinePaths = ClcApplicationPaths.Resolve(name);
                var discovery = await RunDotnetAsync(workingDirectory, [assembly, "--clc-appdata-directory"], packageCache);
                Assert.Equal(machinePaths.ApplicationDataDirectory + Environment.NewLine, discovery.StandardOutput);
                Assert.Empty(discovery.StandardError);
                Assert.False(Directory.Exists(machinePaths.ApplicationDataDirectory));

                var isolated = ClcApplicationPaths.Resolve(name, operationalRoot);
                if (pass == 0)
                {
                    Directory.CreateDirectory(isolated.ConfigurationDirectory);
                    File.WriteAllText(isolated.ConfigurationFilePath, $$"""{"Deployment":"{{name}}"}""");
                }
                var startup = await RunDotnetAsync(workingDirectory, [assembly, "--probe-deployment", operationalRoot], packageCache);
                Assert.Equal(isolated.ApplicationDataDirectory + Environment.NewLine + name + Environment.NewLine, startup.StandardOutput);
                Assert.Empty(startup.StandardError);
            }
        }

        var preview = Path.Combine(workingDirectory, previewName);
        var previewAssembly = Path.Combine(preview, Path.GetFileName(publishedAssembly));
        File.WriteAllText(Path.Combine(preview, "appsettings.json"),
            """{"ClcConfiguration":{"ApplicationDirectoryName":"../SECRET"}}""");
        var invalid = await RunDotnetAsync(workingDirectory, [previewAssembly, "--clc-appdata-directory"], packageCache, 1);
        Assert.Empty(invalid.StandardOutput);
        Assert.Contains("appsettings.json", invalid.StandardError);
        Assert.Contains("ClcConfiguration:ApplicationDirectoryName", invalid.StandardError);
        Assert.DoesNotContain("SECRET", invalid.StandardError);
        // An unrelated command still reaches the explicit APIs despite the invalid local override.
        var explicitFile = ClcApplicationPaths.Resolve(defaultName, operationalRoot).ConfigurationFilePath;
        var unrelated = await RunDotnetAsync(workingDirectory, [previewAssembly, "--probe-explicit", explicitFile], packageCache);
        Assert.Equal(defaultName + Environment.NewLine, unrelated.StandardOutput);
        Assert.Empty(unrelated.StandardError);
    }

    private static Task<ProcessResult> RunDotnetAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        string packageCache,
        int expectedExitCode = 0,
        string dotnet = "dotnet") =>
        RunPackageProcessAsync(workingDirectory, dotnet, arguments, packageCache, expectedExitCode);

    private static async Task<ProcessResult> RunPackageProcessAsync(
        string workingDirectory,
        string executable,
        IReadOnlyList<string> arguments,
        string packageCache,
        int expectedExitCode = 0,
        string? environmentName = null,
        string? environmentValue = null)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        process.StartInfo.Environment["NUGET_PACKAGES"] = packageCache;
        if (environmentName is not null)
        {
            process.StartInfo.Environment[environmentName] = environmentValue;
        }
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        Assert.True(process.Start(), "Could not start the dotnet process.");
        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();
        var outputTask = ReadToEndAsync(process.StandardOutput, standardOutput);
        var errorTask = ReadToEndAsync(process.StandardError, standardError);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("The package consumer process did not exit within three minutes.");
        }
        await Task.WhenAll(outputTask, errorTask);

        var result = new ProcessResult(process.ExitCode, standardOutput.ToString(), standardError.ToString());
        Assert.True(
            result.ExitCode == expectedExitCode,
            $"{executable} {string.Join(' ', arguments)} exited with {result.ExitCode}.{Environment.NewLine}{result.StandardOutput}{result.StandardError}");
        return result;
    }

    private static string WritePackageSources(string directory, string packageFeed)
    {
        var path = Path.Combine(directory, "NuGet.Config");
        new XDocument(new XElement("configuration",
            new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", "local"), new XAttribute("value", packageFeed)),
                new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", "https://api.nuget.org/v3/index.json"))),
            new XElement("packageSourceMapping",
                new XElement("packageSource", new XAttribute("key", "local"),
                    new XElement("package", new XAttribute("pattern", "Clc.Configuration"))),
                new XElement("packageSource", new XAttribute("key", "nuget.org"),
                    new XElement("package", new XAttribute("pattern", "*")))))).Save(path);
        return path;
    }

    private static string GetPackedAssemblyHash(string packagePath)
    {
        using var package = ZipFile.OpenRead(packagePath);
        var assembly = package.GetEntry("lib/net10.0/Clc.Configuration.dll");
        Assert.NotNull(assembly);
        using var stream = assembly!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }

    private static string ResolvePackageVersion()
    {
        var evaluatedVersion = GetTestAssemblyProperty("Clc.Configuration.Tests.Version");
        var evaluatedPackageVersion = GetTestAssemblyProperty("Clc.Configuration.Tests.PackageVersion");
        if (!StringComparer.Ordinal.Equals(evaluatedVersion, evaluatedPackageVersion))
        {
            throw new InvalidOperationException(
                $"The packed-consumer smoke test requires the evaluated MSBuild properties Version and PackageVersion to match; got Version '{evaluatedVersion}' and PackageVersion '{evaluatedPackageVersion}'.");
        }

        var expectedVersion = Environment.GetEnvironmentVariable("CLC_CONFIGURATION_PACKAGE_SMOKE_EXPECTED_VERSION");
        if (!string.IsNullOrWhiteSpace(expectedVersion)
            && !StringComparer.Ordinal.Equals(expectedVersion, evaluatedPackageVersion))
        {
            throw new InvalidOperationException(
                $"The test build's evaluated PackageVersion '{evaluatedPackageVersion}' does not match the regression's expected version '{expectedVersion}'.");
        }

        var suppliedVersion = Environment.GetEnvironmentVariable("PACKAGE_VERSION");
        if (!string.IsNullOrWhiteSpace(suppliedVersion))
        {
            if (!StringComparer.Ordinal.Equals(suppliedVersion, evaluatedPackageVersion))
            {
                throw new InvalidOperationException(
                    $"PACKAGE_VERSION '{suppliedVersion}' does not match the test build's evaluated PackageVersion '{evaluatedPackageVersion}'.");
            }
        }

        return evaluatedPackageVersion;
    }

    private static string GetTestAssemblyProperty(string key)
    {
        var attribute = typeof(PackageConsumerTests)
            .Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(candidate => StringComparer.Ordinal.Equals(candidate.Key, key));
        return attribute?.Value
            ?? throw new InvalidOperationException($"The test build did not include the evaluated MSBuild property '{key}'.");
    }

    private static string GetConsumerPackageVersion(string consumerDirectory)
    {
        var project = XDocument.Load(Path.Combine(consumerDirectory, "Clc.Configuration.Consumer.csproj"));
        var packageReference = project
            .Descendants()
            .Single(element =>
                element.Name.LocalName == "PackageReference"
                && (string?)element.Attribute("Include") == "Clc.Configuration");
        return (string?)packageReference.Attribute("Version")
            ?? packageReference.Elements().Single(element => element.Name.LocalName == "Version").Value;
    }

    private static string GetPackageMetadataValue(string packagePath, string elementName)
    {
        using var package = ZipFile.OpenRead(packagePath);
        return GetPackageMetadata(package).Elements().Single(element => element.Name.LocalName == elementName).Value;
    }

    private static XElement GetPackageMetadata(ZipArchive package)
    {
        var nuspec = Assert.Single(
            package.Entries,
            entry => entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        using var stream = nuspec.Open();
        var document = XDocument.Load(stream);
        return document.Root!.Elements().Single(element => element.Name.LocalName == "metadata");
    }

    private static async Task ReadToEndAsync(StreamReader reader, StringBuilder destination)
    {
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            destination.Append(buffer, 0, count);
        }
    }

    private static void CopyConsumerProject(string consumerDirectory, string packageVersion)
    {
        var templateDirectory = Path.Combine(FindRepositoryRoot(), "samples", "Clc.Configuration.Consumer");
        var copiedProjectPath = Path.Combine(consumerDirectory, "Clc.Configuration.Consumer.csproj");
        File.Copy(
            Path.Combine(templateDirectory, "Clc.Configuration.Consumer.csproj"),
            copiedProjectPath);

        var project = XDocument.Load(copiedProjectPath);
        // Use existing friend assembly access so the published fixture can initialize against a temporary root.
        project.Root!.Element("PropertyGroup")!.Add(new XElement("AssemblyName", "Clc.Configuration.Tests"));
        var packageReference = project
            .Descendants()
            .Single(element =>
                element.Name.LocalName == "PackageReference"
                && (string?)element.Attribute("Include") == "Clc.Configuration");
        packageReference.SetAttributeValue("Version", packageVersion);
        project.Save(copiedProjectPath);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Clc.Configuration.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not find the Clc.Configuration repository root.");
    }

    private static string GetBuildConfiguration()
    {
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly string _path = Directory.CreateTempSubdirectory("clc-configuration-package-test-").FullName;

        internal string Path => _path;

        public void Dispose()
        {
            Directory.Delete(_path, recursive: true);
        }
    }
}
