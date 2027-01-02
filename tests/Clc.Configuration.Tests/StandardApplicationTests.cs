using System.Diagnostics;
using System.Text.Json;
using Clc.Configuration.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Clc.Configuration.Tests;

public sealed class StandardApplicationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("clc-standard-").FullName;
    private readonly ClcApplication _application = ClcApplication.Standard("clc-api");
    private string SettingsPath => Path.Combine(_root, "appsettings.json");
    private string CommonData => Path.Combine(_root, "common");

    private ClcApplicationPaths Resolve() => ApplicationDirectoryResolver.Resolve(_application, _root, CommonData);

    private void Override(string name) => File.WriteAllText(SettingsPath,
        JsonSerializer.Serialize(new { ClcConfiguration = new { ApplicationDirectoryName = name } }));

    private static void Write(ClcApplicationPaths paths, string json)
    {
        Directory.CreateDirectory(paths.ConfigurationDirectory);
        File.WriteAllText(paths.ConfigurationFilePath, json);
    }

    [Theory]
    [InlineData("clc-api")]
    [InlineData("api")]
    [InlineData("ssrs-web")]
    [InlineData("carousels")]
    [InlineData("link-shortener")]
    [InlineData("sms-renewal")]
    [InlineData("overdrive-weeder")]
    [InlineData("patron-registration")]
    [InlineData("1")]
    [InlineData("kanbanize-jitbit-connector")]
    public void StandardIdIsUsedVerbatimAndLegacyNameRetainsItsOwnRoot(string id)
    {
        var application = ClcApplication.Standard(id);
        var paths = ApplicationDirectoryResolver.Resolve(application, _root, CommonData);
        var expected = Path.Combine(CommonData, "clc-apps", id);
        Assert.Equal(id, application.Id);
        Assert.Equal(id, paths.ApplicationId);
        Assert.Equal(id, paths.ApplicationDirectoryName);
        Assert.Equal(expected, paths.CanonicalApplicationDataDirectory);
        Assert.Equal(expected, paths.ApplicationDataDirectory);
        Assert.Equal(Path.Combine(expected, "Config"), paths.ConfigurationDirectory);
        Assert.Equal(Path.Combine(expected, "Config", "application.json"), paths.ConfigurationFilePath);
        Assert.Equal(Path.Combine(expected, "Logs"), paths.LogsDirectory);
        Assert.Equal(Path.Combine(expected, "Keys"), paths.KeysDirectory);

        var legacy = ApplicationDirectoryResolver.Resolve(id, _root, CommonData);
        Assert.Null(legacy.ApplicationId);
        Assert.Null(legacy.CanonicalApplicationDataDirectory);
        Assert.Equal(Path.Combine(CommonData, id, "Config", "application.json"), legacy.ConfigurationFilePath);
        Assert.False(Path.Exists(CommonData));
    }

    [Fact]
    public void DiscoveryStartupAndReaderSelectTheSameMissingFile()
    {
        var application = ClcApplication.Standard($"probe-{Guid.NewGuid():N}");
        var paths = ClcApplicationPaths.Resolve(application);
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "clc-apps", application.Id);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.True(ClcConfigurationCommandLine.TryHandle(["--clc-appdata-directory"], application, out var code, output, error));
        Assert.Equal(0, code);
        Assert.Empty(error.ToString());
        Assert.Equal(expected + Environment.NewLine, output.ToString());
        Assert.Equal(expected, paths.ApplicationDataDirectory);

        var web = WebApplication.CreateBuilder();
        var worker = Host.CreateApplicationBuilder();
        var read = Assert.Throws<ClcConfigurationException>(() => ClcConfigurationReader.Load(application));
        Assert.Equal(ClcConfigurationErrorReason.MissingFile, read.Reason);
        Assert.Equal(paths.ConfigurationFilePath, read.FilePath);
        Assert.Equal(read.FilePath, Assert.Throws<ClcConfigurationException>(() => web.AddClcConfiguration(application)).FilePath);
        Assert.Equal(read.FilePath, Assert.Throws<ClcConfigurationException>(() => worker.AddClcConfiguration(application)).FilePath);
        var absent = Path.Combine(_root, "absent.json");
        Assert.Equal(ClcConfigurationErrorReason.ExampleFileMissing, Assert.Throws<ClcConfigurationException>(() =>
            worker.AddClcConfigurationWithBootstrap(application, absent)).Reason);
        Assert.False(Path.Exists(expected));
    }

    [Fact]
    public void StandardIdentityRejectsUninitializedAndNonDeploymentIds()
    {
        Assert.Throws<InvalidOperationException>(() => ClcApplicationPaths.Resolve(default(ClcApplication)));
        Assert.Throws<ArgumentNullException>(() => ClcApplication.Standard(null!));
        Assert.Equal(new string('a', 64), ClcApplication.Standard(new string('a', 64)).Id);
        foreach (var id in new[] { "Clc", "app_name", "a.b", "é", "-worker", " app", new string('a', 65) })
        {
            Assert.Equal("applicationId", Assert.Throws<ArgumentException>(() => ClcApplication.Standard(id)).ParamName);
            Assert.Equal(id, ClcApplicationPaths.Resolve(id, CommonData).ApplicationDirectoryName);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("/root")]
    [InlineData("clc/api")]
    [InlineData(@"clc\api")]
    [InlineData(@"C:\absolute")]
    [InlineData("C:relative")]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\?\C:\root")]
    [InlineData(@"\\.\NUL")]
    [InlineData("app:stream")]
    [InlineData("api\n")]
    [InlineData("api\0")]
    [InlineData("app ")]
    [InlineData("app.")]
    [InlineData("con")]
    [InlineData("nul")]
    [InlineData("prn")]
    [InlineData("aux")]
    [InlineData("com1")]
    [InlineData("lpt9")]
    [InlineData("LPT².txt")]
    [InlineData("CON.txt")]
    [InlineData("con .txt")]
    public void UnsafeIdsAndOverridesFailBeforeAccess(string name)
    {
        Assert.Throws<ArgumentException>(() => ClcApplication.Standard(name));
        Override(name);
        var error = Assert.Throws<ClcConfigurationException>(Resolve);
        Assert.Equal(ClcConfigurationErrorReason.InvalidApplicationDirectoryOverride, error.Reason);
        Assert.Equal(SettingsPath, error.FilePath);
        Assert.False(Path.Exists(CommonData));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeploymentsShareIdentityButKeepIndependentSnapshotsAndEffectivePaths(bool web)
    {
        var original = Resolve();
        Write(original, """{"Value":"original","urls":""}""");
        Override("Preview_é");
        var preview = Resolve();
        var expected = Path.Combine(CommonData, "clc-apps", "Preview_é");
        Assert.Equal(_application.Id, preview.ApplicationId);
        Assert.Equal(original.ApplicationDataDirectory, preview.CanonicalApplicationDataDirectory);
        Assert.Equal("Preview_é", preview.ApplicationDirectoryName);
        Assert.Equal(expected, preview.ApplicationDataDirectory);
        Assert.Equal(Path.Combine(expected, "Logs"), preview.LogsDirectory);
        Assert.Equal(Path.Combine(expected, "Keys"), preview.KeysDirectory);

        IHostApplicationBuilder builder = web ? WebApplication.CreateBuilder() : Host.CreateApplicationBuilder();
        builder.Configuration["urls"] = "original-listener";
        builder.Configuration["Ambient"] = "discard";
        ClcConfigurationBuilderExtensions.AddClcConfiguration(builder, original);
        Assert.Equal("", builder.Configuration["urls"]);
        var missing = Assert.Throws<ClcConfigurationException>(() =>
            ClcConfigurationBuilderExtensions.AddClcConfiguration(builder, preview));
        Assert.Equal(ClcConfigurationErrorReason.MissingFile, missing.Reason);
        Assert.Equal(preview.ConfigurationFilePath, missing.FilePath);
        Assert.Same(original, builder.GetClcApplicationPaths());
        Assert.False(Path.Exists(expected));

        Write(preview, """
            {"Value":"preview","Nested":{"Items":[null,"second"]},"http_ports":null,
             "ClcConfiguration":{"ApplicationDirectoryName":"ignored"}}
            """);
        ClcConfigurationBuilderExtensions.AddClcConfiguration(builder, preview);
        var snapshot = ClcConfigurationReader.Load(preview);
        Write(preview, "{}");
        Assert.Same(preview, builder.GetClcApplicationPaths());
        Assert.Null(builder.Configuration["Ambient"]);
        Assert.Equal("original-listener", builder.Configuration["urls"]);
        Assert.Single(((IConfigurationRoot)builder.Configuration).Providers);
        foreach (var config in new[] { snapshot, builder.Configuration })
        {
            Assert.Equal("preview", config["VALUE"]);
            Assert.Equal("ignored", config["ClcConfiguration:ApplicationDirectoryName"]);
            Assert.Equal(new string?[] { null, "second" }, config.GetSection("nested:items").Get<string?[]>());
            Assert.True(((IConfigurationRoot)config).Providers.Single().TryGet("http_ports", out var ports));
            Assert.Null(ports);
        }
        builder.Configuration.AddClcConfigurationForTesting(new Dictionary<string, string?>());
        Assert.Same(preview, builder.GetClcApplicationPaths());
        Assert.Equal("original", ClcConfigurationReader.Load(original)["Value"]);
    }

    [Fact]
    public void OnlyExplicitBootstrapSeedsTheSelectedLayoutAndNeverReplacesExistingData()
    {
        var legacy = ClcApplicationPaths.Resolve(_application.Id, CommonData);
        Write(legacy, """{"Value":"legacy"}""");
        var previous = ClcApplicationPaths.Resolve(_application.Id, Path.Combine(CommonData, "clc"));
        Write(previous, """{"Value":"previous"}""");
        var previousBytes = File.ReadAllBytes(previous.ConfigurationFilePath);
        var paths = Resolve();
        var missing = Assert.Throws<ClcConfigurationException>(() => ClcConfigurationReader.Load(paths));
        Assert.Equal(ClcConfigurationErrorReason.MissingFile, missing.Reason);
        Assert.Contains(paths.ConfigurationFilePath, missing.Message);
        Assert.False(Path.Exists(paths.ApplicationDataDirectory));

        var builder = Host.CreateApplicationBuilder();
        var template = Path.Combine(_root, "example.json");
        File.WriteAllText(template, """{"Value":"REPLACE_ME"}""");
        void Bootstrap() => ClcConfigurationBuilderExtensions.AddClcConfigurationWithBootstrap(builder, paths, template);
        Assert.Equal(ClcConfigurationErrorReason.ConfigurationCreated, Assert.Throws<ClcConfigurationException>(Bootstrap).Reason);
        Assert.Equal(File.ReadAllBytes(template), File.ReadAllBytes(paths.ConfigurationFilePath));
        Assert.Equal(ClcConfigurationErrorReason.UnreplacedPlaceholder, Assert.Throws<ClcConfigurationException>(Bootstrap).Reason);
        Assert.Throws<InvalidOperationException>(() => builder.GetClcApplicationPaths());

        Write(paths, """{"Value":"standard"}""");
        Bootstrap();
        Assert.Same(paths, builder.GetClcApplicationPaths());
        Assert.Equal("standard", builder.Configuration["Value"]);
        Assert.Equal("legacy", ClcConfigurationReader.Load(legacy)["Value"]);
        Assert.False(Path.Exists(paths.LogsDirectory));
        Assert.False(Path.Exists(paths.KeysDirectory));
        Assert.Equal(previousBytes, File.ReadAllBytes(previous.ConfigurationFilePath));
        File.Delete(legacy.ConfigurationFilePath);
        Assert.Equal(ClcConfigurationErrorReason.MissingFile,
            Assert.Throws<ClcConfigurationException>(() => ClcConfigurationReader.Load(legacy)).Reason);
    }

    [Theory]
    [InlineData("clc-apps")]
    [InlineData("clc-apps/clc-api")]
    [InlineData("clc-apps/clc-api/Config")]
    public void RedirectedDirectoryCannotSupplyOrReceiveConfiguration(string relative)
    {
        var paths = Resolve();
        var link = Path.GetFullPath(relative, CommonData);
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(link)!).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(parent, "outside")).FullName;
        if (OperatingSystem.IsWindows())
        {
            // Junctions exercise the reparse-point guard without requiring symbolic link privileges.
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J {Path.GetFileName(link)} outside")
            {
                WorkingDirectory = parent,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, outside);
        }

        try
        {
            AssertBlocked(paths);
            Assert.Empty(Directory.GetFileSystemEntries(outside));
            var redirected = Path.Combine(outside, Path.GetRelativePath(link, paths.ConfigurationFilePath));
            Directory.CreateDirectory(Path.GetDirectoryName(redirected)!);
            File.WriteAllText(redirected, "{}");
            AssertBlocked(paths);
            Assert.Equal("{}", File.ReadAllText(redirected));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public void ConflictingSharedParentOrLinkedFileIsUnreadable()
    {
        var paths = Resolve();
        var parent = Path.Combine(Directory.CreateDirectory(CommonData).FullName, "clc-apps");
        File.WriteAllText(parent, "occupied");
        AssertBlocked(paths);
        Assert.Equal("occupied", File.ReadAllText(parent));
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(parent);
            Directory.CreateDirectory(paths.ConfigurationDirectory);
            var target = Path.Combine(_root, "outside.json");
            File.CreateSymbolicLink(paths.ConfigurationFilePath, target);
            AssertBlocked(paths);
            Assert.False(Path.Exists(target));
            File.WriteAllText(target, "{}");
            AssertBlocked(paths);
        }
    }

    private void AssertBlocked(ClcApplicationPaths paths)
    {
        var example = Path.Combine(_root, "example.json");
        File.WriteAllText(example, "{}");
        var builder = Host.CreateApplicationBuilder();
        var read = Assert.Throws<ClcConfigurationException>(() => ClcConfigurationReader.Load(paths));
        var bootstrap = Assert.Throws<ClcConfigurationException>(() =>
            ClcConfigurationBuilderExtensions.AddClcConfigurationWithBootstrap(builder, paths, example));
        Assert.Equal(ClcConfigurationErrorReason.UnreadableFile, read.Reason);
        Assert.Equal(ClcConfigurationErrorReason.UnreadableFile, bootstrap.Reason);
        Assert.Throws<InvalidOperationException>(() => builder.GetClcApplicationPaths());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
