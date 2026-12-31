using System.Text;
using System.Text.Json;
using Clc.Configuration.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Xunit.Abstractions;

namespace Clc.Configuration.Tests;

public sealed class ConfigurationBootstrapTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartupAndHostlessSnapshotsMatchFrameworkJsonEntriesAndBinding(bool web)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("""
            {
              // The same document is read by both providers.
              "Bytes": [1, 2, 3],
              "EmptyBytes": [],
              "Base64Bytes": "AQID",
              "ExplicitNull": null,
              "NullElements": ["before", null, "after"],
              "EmptyArray": [],
              "EmptyObject": {},
              "EmptyString": "",
              "Enabled": true,
              "Count": -42,
              "Ratio": 1.25e1,
              "Nested": {"Name": "nested"},
              "Items": [{"Name": "first"}, {"Name": "second"}],
              "Matrix": [[1, 2], [3]],
              "urls": null,
              "http_ports": "",
              "Logging": {"LogLevel": {"Default": "wArNiNg"}},
            }
            """);
        using var stream = File.OpenRead(fixture.ConfigurationPath);
        using var framework = (ConfigurationRoot)new ConfigurationBuilder().AddJsonStream(stream).Build();
        using var hostless = (ConfigurationRoot)ClcConfigurationReader.LoadFromFile(
            BootstrapFixture.AppName, fixture.ConfigurationPath);
        var builder = fixture.CreateBuilder(web);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["urls"] = "http://original.test",
            ["http_ports"] = "8080"
        });
        builder.Configuration.AddClcConfigurationForTesting(new Dictionary<string, string?> { ["Bytes:3"] = "9" });
        fixture.Load(builder, bootstrap: !web);

        var frameworkProvider = Assert.Single(framework.Providers);
        Assert.False(frameworkProvider.TryGet("Bytes", out _));
        Assert.False(frameworkProvider.TryGet("Nested", out _));
        Assert.True(frameworkProvider.TryGet("ExplicitNull", out var explicitNull));
        Assert.Null(explicitNull);
        var expectedOptions = Assert.IsType<SnapshotOptions>(framework.Get<SnapshotOptions>());
        Assert.Equal(new byte[] { 1, 2, 3 }, expectedOptions.Bytes);
        Assert.Equal(new byte[] { 1, 2, 3 }, expectedOptions.Base64Bytes);
        Assert.Equal(new string?[] { "before", null, "after" }, expectedOptions.NullElements);
        var expectedExisting = new SnapshotOptions { Bytes = [9], ExplicitNull = "before", EmptyArray = [9] };
        framework.Bind(expectedExisting);

        foreach (var snapshot in new[] { hostless, (IConfigurationRoot)builder.Configuration })
        {
            var provider = snapshot.Providers.Last();
            foreach (var key in framework.AsEnumerable().Select(pair => pair.Key).Append("MISSING"))
            {
                Assert.Equal(frameworkProvider.TryGet(key, out var expected), provider.TryGet(key, out var actual));
                Assert.Equal(expected, actual);
            }

            Assert.Equal(framework["bYtEs:1"], snapshot["bYtEs:1"]);
            Assert.Equal("second", snapshot["iTeMs:1:nAmE"]);
            Assert.Equal("3", snapshot["Matrix:1:0"]);
            Assert.Null(snapshot["urls"]);
            Assert.Equal("", snapshot["http_ports"]);
            Assert.Equal(expectedOptions.Bytes, snapshot.GetSection("bYtEs").Get<byte[]>());
            Assert.Equal(JsonSerializer.Serialize(expectedOptions), JsonSerializer.Serialize(snapshot.Get<SnapshotOptions>()));

            var existing = new SnapshotOptions { Bytes = [9], ExplicitNull = "before", EmptyArray = [9] };
            snapshot.Bind(existing);
            Assert.Equal(JsonSerializer.Serialize(expectedExisting), JsonSerializer.Serialize(existing));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacementNotifiesOnceWithCompleteValuesAndPaths(bool web)
    {
        using var fixture = new BootstrapFixture();
        var builder = fixture.CreateBuilder(web);
        builder.Configuration["urls"] = "original";
        fixture.WriteConfiguration("""{"Required":"first","urls":"first","Removed":"first"}""");
        fixture.Load(builder);
        var observed = new List<(string? Required, string? Urls, string? Removed, string Directory)>();
        using var subscription = ChangeToken.OnChange(builder.Configuration.GetReloadToken, () =>
            observed.Add((builder.Configuration["Required"], builder.Configuration["urls"],
                builder.Configuration["Removed"], builder.GetClcApplicationPaths().ApplicationDirectoryName)));

        fixture.WriteConfiguration("""{"Required":"second","urls":""}""", "second");
        fixture.Load(builder, bootstrap: false, applicationDirectoryName: "second");
        fixture.WriteConfiguration("""{"Required":"third"}""", "third");
        fixture.Load(builder, applicationDirectoryName: "third");

        Assert.Equal([("second", "", null, "second"), ("third", "original", null, "third")], observed);
        Assert.Single(builder.Configuration.Sources);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InitialInstallationRetriesProviderCleanupBeforePublishing(bool aggregate)
    {
        using var fixture = new BootstrapFixture();
        var builder = fixture.CreateBuilder();
        using var configuration = (ConfigurationManager)builder.Configuration;
        IConfigurationRoot root = configuration;
        configuration.Sources.Clear();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = "original" });
        Exception failure = aggregate
            ? new AggregateException("provider cleanup")
            : new ApplicationException("provider cleanup");
        ((IConfigurationBuilder)configuration).Add(new FailingCleanupSource(failure));
        fixture.WriteConfiguration("""{"Required":"new"}""");
        var token = root.GetReloadToken();

        Assert.Same(failure, Record.Exception(() => fixture.Load(builder)));
        Assert.False(token.HasChanged);
        Assert.Throws<InvalidOperationException>(() => builder.GetClcApplicationPaths());
        Assert.Null(configuration["Required"]);

        var paths = fixture.Load(builder);
        Assert.Single(root.Providers);
        Assert.Null(configuration["AmbientOnly"]);
        Assert.Equal("original", configuration["urls"]);
        Assert.Equal("new", configuration["Required"]);
        Assert.Same(paths, builder.GetClcApplicationPaths());
    }

    [Fact]
    public void InitialInstallationWithOneSourceDoesNotRecordPathsWhenCleanupFails()
    {
        using var fixture = new BootstrapFixture();
        var builder = fixture.CreateBuilder();
        using var configuration = (ConfigurationManager)builder.Configuration;
        configuration.Sources.Clear();
        var failure = new AggregateException("provider cleanup");
        ((IConfigurationBuilder)configuration).Add(new FailingCleanupSource(failure));
        fixture.WriteConfiguration("""{"Required":"new"}""");
        var token = ((IConfiguration)configuration).GetReloadToken();

        Assert.Same(failure, Assert.Throws<AggregateException>(() => fixture.Load(builder, bootstrap: false)));
        Assert.Throws<InvalidOperationException>(() => builder.GetClcApplicationPaths());
        Assert.False(token.HasChanged);
        Assert.Equal("old", configuration["AmbientOnly"]);

        var paths = fixture.Load(builder, bootstrap: false);
        Assert.Null(configuration["AmbientOnly"]);
        Assert.Equal("new", configuration["Required"]);
        Assert.Same(paths, builder.GetClcApplicationPaths());
    }

    private sealed class FailingCleanupSource(Exception failure) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new Provider(failure);

        private sealed class Provider(Exception failure) : ConfigurationProvider, IConfigurationProvider
        {
            public override void Load() => Data["AmbientOnly"] = "old";

            IChangeToken IConfigurationProvider.GetReloadToken() => new Token(failure);
        }

        private sealed class Token(Exception failure) : IChangeToken
        {
            public bool HasChanged => false;
            public bool ActiveChangeCallbacks => true;

            public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => new Registration(failure);
        }

        private sealed class Registration(Exception failure) : IDisposable
        {
            private bool disposed;

            public void Dispose()
            {
                if (disposed) { return; }
                disposed = true;
                throw failure;
            }
        }
    }

    [Fact]
    public void AdditionalSourcesMustBeRemovedBeforeReplacement()
    {
        using var fixture = new BootstrapFixture();
        var builder = fixture.CreateBuilder();
        fixture.WriteConfiguration("""{"Required":"first"}""");
        var first = fixture.Load(builder);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Extra"] = "added" });
        var token = builder.Configuration.GetReloadToken();
        fixture.WriteConfiguration("""{"Required":"second"}""", "second");

        Assert.Throws<InvalidOperationException>(() => fixture.Load(builder, applicationDirectoryName: "second"));
        Assert.False(token.HasChanged);
        Assert.Same(first, builder.GetClcApplicationPaths());
        Assert.Equal("first", builder.Configuration["Required"]);
        builder.Configuration.Sources.RemoveAt(1);
        fixture.Load(builder, applicationDirectoryName: "second");
        Assert.Null(builder.Configuration["Extra"]);
        Assert.Equal("second", builder.Configuration["Required"]);
    }

    [Theory]
    [InlineData(null, ClcConfigurationErrorReason.MissingFile)]
    [InlineData("{", ClcConfigurationErrorReason.MalformedJson)]
    [InlineData("""{"Logging":{"LogLevel":{"Default":"invalid"}}}""", ClcConfigurationErrorReason.InvalidFrameworkLogLevel)]
    [InlineData("""{"Key":"REPLACE_ME"}""", ClcConfigurationErrorReason.UnreplacedPlaceholder)]
    public void RejectedFilePreservesSnapshotPathsAndToken(string? json, ClcConfigurationErrorReason reason)
    {
        using var fixture = new BootstrapFixture();
        var builder = fixture.CreateBuilder();
        fixture.WriteConfiguration("""{"Required":"first","urls":"original"}""");
        var first = fixture.Load(builder);
        var token = builder.Configuration.GetReloadToken();
        if (json is not null) { fixture.WriteConfiguration(json, "second"); }

        var error = Assert.Throws<ClcConfigurationException>(() =>
            fixture.Load(builder, bootstrap: json is not null, applicationDirectoryName: "second"));
        Assert.Equal(reason, error.Reason);
        Assert.False(token.HasChanged);
        Assert.Same(first, builder.GetClcApplicationPaths());
        Assert.Equal("first", builder.Configuration["Required"]);
        Assert.Equal("original", builder.Configuration["urls"]);
    }

    [Fact]
    public void ThrowingSubscriberLeavesReplacementCommittedAndAllowsRetry()
    {
        using var fixture = new BootstrapFixture();
        var builder = fixture.CreateBuilder();
        builder.Configuration["http_ports"] = "8080";
        fixture.WriteConfiguration("""{"Required":"first","http_ports":"9000"}""");
        fixture.Load(builder);
        var failure = new InvalidOperationException("subscriber");
        using var subscription = builder.Configuration.GetReloadToken().RegisterChangeCallback(_ => throw failure, null);
        fixture.WriteConfiguration("""{"Required":"second"}""", "second");

        var error = Assert.Throws<AggregateException>(() => fixture.Load(builder, applicationDirectoryName: "second"));

        Assert.Same(failure, Assert.Single(error.Flatten().InnerExceptions));
        Assert.Equal("second", builder.Configuration["Required"]);
        Assert.Equal("second", builder.GetClcApplicationPaths().ApplicationDirectoryName);
        Assert.Equal("8080", builder.Configuration["http_ports"]);
        subscription.Dispose();
        fixture.WriteConfiguration("""{"Required":"third"}""", "third");
        fixture.Load(builder, bootstrap: false, applicationDirectoryName: "third");
        Assert.Equal("third", builder.Configuration["Required"]);
        Assert.Equal("third", builder.GetClcApplicationPaths().ApplicationDirectoryName);
        Assert.Equal("8080", builder.Configuration["http_ports"]);
    }

    private sealed class SnapshotOptions
    {
        public byte[]? Bytes { get; set; }
        public byte[]? EmptyBytes { get; set; }
        public byte[]? Base64Bytes { get; set; }
        public string? ExplicitNull { get; set; }
        public string?[]? NullElements { get; set; }
        public int[]? EmptyArray { get; set; }
        public SnapshotItem? EmptyObject { get; set; }
        public string? EmptyString { get; set; }
        public bool Enabled { get; set; }
        public int Count { get; set; }
        public double Ratio { get; set; }
        public SnapshotItem? Nested { get; set; }
        public SnapshotItem[]? Items { get; set; }
        public int[][]? Matrix { get; set; }
    }

    private sealed class SnapshotItem
    {
        public string? Name { get; set; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileAndTestReplacementsShareOnlyTheOriginalListenerDefaults(bool web)
    {
        using var fixture = new BootstrapFixture();
        var builder = fixture.CreateBuilder(web);
        builder.Configuration.Sources.Clear();
        fixture.WriteConfiguration("invalid");
        Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder));

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["urls"] = "http://original.test",
            ["http_ports"] = "7100",
            ["preferHostingUrls"] = ""
        });
        fixture.WriteConfiguration("""
            {"urls":"http://first.test","http_ports":"7101","https_ports":"7443","preferHostingUrls":"true"}
            """);
        fixture.Load(builder);
        Assert.Equal("http://first.test", builder.Configuration["urls"]);
        Assert.Equal("7101", builder.Configuration["http_ports"]);
        Assert.Equal("7443", builder.Configuration["https_ports"]);
        Assert.Equal("true", builder.Configuration["preferHostingUrls"]);

        fixture.WriteConfiguration("""{"urls":null,"http_ports":"","https_ports":"8443"}""");
        var paths = fixture.Load(builder, bootstrap: false);
        Assert.Null(builder.Configuration["urls"]);
        Assert.Equal("", builder.Configuration["http_ports"]);
        Assert.Equal("8443", builder.Configuration["https_ports"]);
        Assert.Equal("", builder.Configuration["preferHostingUrls"]);

        builder.Configuration.AddClcConfigurationForTesting(new Dictionary<string, string?>
        {
            ["urls"] = "",
            ["http_ports"] = null,
            ["preferHostingUrls"] = "false"
        });
        Assert.Equal("", builder.Configuration["urls"]);
        Assert.Null(builder.Configuration["http_ports"]);
        Assert.Null(builder.Configuration["https_ports"]);
        Assert.Equal("false", builder.Configuration["preferHostingUrls"]);
        Assert.Same(paths, builder.GetClcApplicationPaths());

        fixture.WriteConfiguration("{}");
        fixture.Load(builder, bootstrap: false);
        Assert.Equal("http://original.test", builder.Configuration["urls"]);
        Assert.Equal("7100", builder.Configuration["http_ports"]);
        Assert.Null(builder.Configuration["https_ports"]);
        Assert.Equal("", builder.Configuration["preferHostingUrls"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SuccessfulInitializationRecordsPathsForOnlyThatBuilder(bool web, bool bootstrap)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("{\"Value\":\"configured\"}");
        var builder = fixture.CreateBuilder(web);
        var otherBuilder = fixture.CreateBuilder(web);

        var paths = fixture.Load(builder, bootstrap: bootstrap);

        Assert.Same(paths, builder.GetClcApplicationPaths());
        Assert.Same(paths, builder.Properties[typeof(ClcApplicationPaths)]);
        Assert.Equal(fixture.ConfigurationPath, paths.ConfigurationFilePath);
        Assert.Equal(Path.GetDirectoryName(fixture.ConfigurationPath), paths.ConfigurationDirectory);
        Assert.Equal(Path.GetDirectoryName(paths.ConfigurationDirectory), paths.ApplicationDataDirectory);
        Assert.Equal("configured", builder.Configuration["Value"]);
        Assert.Throws<InvalidOperationException>(() => otherBuilder.GetClcApplicationPaths());

        const string otherName = "clc-other-test";
        fixture.WriteConfiguration("{}", otherName);
        var otherPaths = fixture.Load(otherBuilder, bootstrap: bootstrap, applicationDirectoryName: otherName);
        Assert.Same(otherPaths, otherBuilder.GetClcApplicationPaths());
        Assert.NotEqual(paths.ApplicationDataDirectory, otherPaths.ApplicationDataDirectory);
        Assert.Same(paths, builder.GetClcApplicationPaths());

        // Retrieval uses the recorded object even when the configuration no longer exists.
        File.Delete(fixture.ConfigurationPath);
        Assert.Same(paths, builder.GetClcApplicationPaths());
        Assert.False(File.Exists(fixture.ConfigurationPath));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FailedInitializationDoesNotRecordPaths(bool web, bool bootstrap)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("not json");
        var builder = fixture.CreateBuilder(web);

        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder, bootstrap: bootstrap));

        Assert.Equal(ClcConfigurationErrorReason.MalformedJson, error.Reason);
        Assert.False(builder.Properties.ContainsKey(typeof(ClcApplicationPaths)));
        Assert.Throws<InvalidOperationException>(() => builder.GetClcApplicationPaths());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OnlySuccessfulReinitializationUpdatesTheRecordedPaths(bool web, bool bootstrap)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("{}");
        var builder = fixture.CreateBuilder(web);
        var first = fixture.Load(builder, bootstrap: !bootstrap);
        const string nextName = "clc-next-test";
        fixture.WriteConfiguration("{\"Value\":\"latest\"}", nextName);

        var latest = fixture.Load(builder, bootstrap: bootstrap, applicationDirectoryName: nextName);

        Assert.NotEqual(first.ApplicationDataDirectory, latest.ApplicationDataDirectory);
        Assert.Same(latest, builder.GetClcApplicationPaths());
        Assert.Equal("latest", builder.Configuration["Value"]);

        fixture.WriteConfiguration("not json");
        Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder, bootstrap: bootstrap));
        Assert.Same(latest, builder.GetClcApplicationPaths());
        Assert.Equal("latest", builder.Configuration["Value"]);

        // The public entry point also preserves the previous registration on validation failure.
        Assert.Throws<ArgumentException>(() =>
        {
            if (bootstrap) { builder.AddClcConfigurationWithBootstrap("../invalid"); }
            else { builder.AddClcConfiguration("../invalid"); }
        });
        Assert.Same(latest, builder.GetClcApplicationPaths());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BootstrapCreationPreservesPreviouslyConfiguredPaths(bool web)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("{}");
        fixture.WriteExample("{}");
        var builder = fixture.CreateBuilder(web);
        var paths = fixture.Load(builder);

        var token = builder.Configuration.GetReloadToken();
        var error = Assert.Throws<ClcConfigurationException>(() =>
            fixture.Load(builder, applicationDirectoryName: "clc-new-bootstrap-test"));

        Assert.False(token.HasChanged);
        Assert.Equal(ClcConfigurationErrorReason.ConfigurationCreated, error.Reason);
        Assert.Same(paths, builder.GetClcApplicationPaths());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstRunCreatesTheConventionalFileThenStopsUntilItIsEdited(bool web)
    {
        using var fixture = new BootstrapFixture();
        const string example = "{\"Token\":\"SECRET_SENTINEL_REPLACE_ME\"}";
        fixture.WriteExample(example);
        var builder = fixture.CreateBuilder(web);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Before"] = "retained" });
        var sources = builder.Configuration.Sources.ToArray();

        var created = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder));

        Assert.Equal(ClcConfigurationErrorReason.ConfigurationCreated, created.Reason);
        Assert.Equal(fixture.ConfigurationPath, created.FilePath);
        Assert.Contains("Startup has stopped", created.Message);
        Assert.Equal(example, File.ReadAllText(fixture.ConfigurationPath));
        Assert.Equal(example, File.ReadAllText(fixture.ExamplePath));
        Assert.Equal(sources, builder.Configuration.Sources);
        Assert.False(builder.Properties.ContainsKey(typeof(ClcApplicationPaths)));
        Assert.Throws<InvalidOperationException>(() => builder.GetClcApplicationPaths());
        Assert.Null(created.InnerException);
        Assert.DoesNotContain("SECRET_SENTINEL", created.ToString());

        var unfinished = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder));
        Assert.Equal(ClcConfigurationErrorReason.UnreplacedPlaceholder, unfinished.Reason);
        Assert.DoesNotContain("SECRET_SENTINEL", unfinished.ToString());
        Assert.Null(unfinished.InnerException);
        Assert.Equal(sources, builder.Configuration.Sources);
        Assert.Throws<InvalidOperationException>(() => builder.GetClcApplicationPaths());

        File.WriteAllText(fixture.ConfigurationPath, "{\"Token\":\"edited\"}");
        var paths = fixture.Load(builder);
        Assert.Same(paths, builder.GetClcApplicationPaths());
        Assert.Equal("edited", builder.Configuration["Token"]);
        Assert.Null(builder.Configuration["Before"]);
    }

    [Fact]
    public void FirstRunStopsEvenWhenExampleHasNoPlaceholders()
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteExample("{}");
        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));
        Assert.Equal(ClcConfigurationErrorReason.ConfigurationCreated, error.Reason);
        Assert.Equal("{}", File.ReadAllText(fixture.ConfigurationPath));
    }

    [Fact]
    public void BootstrapPublishesExactExampleBytesAlongsideAStaleTempFile()
    {
        using var fixture = new BootstrapFixture();
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(fixture.ConfigurationPath)!);
        var stale = Path.Combine(directory.FullName, Path.GetRandomFileName());
        File.WriteAllText(stale, "interrupted");
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.ExamplePath)!);
        byte[] example = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("{\r\n}\r\n")];
        File.WriteAllBytes(fixture.ExamplePath, example);

        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));

        Assert.Equal(ClcConfigurationErrorReason.ConfigurationCreated, error.Reason);
        Assert.Equal(example, File.ReadAllBytes(fixture.ConfigurationPath));
        Assert.Equal("interrupted", File.ReadAllText(stale));
        Assert.Equal(2, directory.GetFiles().Length);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void BootstrapCleansUpPartialCopiesAndPreservesACompetingDestination(bool competingFile, bool standard)
    {
        using var fixture = new BootstrapFixture();
        var paths = standard
            ? ApplicationDirectoryResolver.Resolve(ClcApplication.Standard(BootstrapFixture.AppName), fixture.BaseDirectory, fixture.ContentRoot)
            : fixture.ResolvePaths(BootstrapFixture.AppName);
        var path = paths.ConfigurationFilePath;
        using var source = new TestCopyStream(destination =>
        {
            destination.Write("partial"u8);
            Assert.False(File.Exists(path));
            if (!competingFile) { throw new IOException("SECRET copy failure"); }
            File.WriteAllText(path, "winner");
        });

        var error = Assert.Throws<ClcConfigurationException>(() => ConfigurationBootstrap.CopyConfiguration(source, paths));

        Assert.Equal(ClcConfigurationErrorReason.BootstrapFailed, error.Reason);
        Assert.Equal(path, error.FilePath);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("SECRET", error.ToString());
        var files = Directory.GetFiles(Path.GetDirectoryName(path)!);
        if (competingFile)
        {
            Assert.Equal(path, Assert.Single(files));
            Assert.Equal("winner", File.ReadAllText(path));
        }
        else
        {
            Assert.Empty(files);
        }
    }

    private sealed class TestCopyStream(Action<Stream> copy) : MemoryStream
    {
        public override void CopyTo(Stream destination, int bufferSize) => copy(destination);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitExampleCanBeAbsoluteOrRelativeToContentRoot(bool absolute)
    {
        using var fixture = new BootstrapFixture();
        var relative = Path.Combine("templates", "custom.json");
        var path = Path.Combine(fixture.ContentRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"Source\":\"custom\"}");

        var error = Assert.Throws<ClcConfigurationException>(() =>
            fixture.Load(fixture.CreateBuilder(), absolute ? path : relative));

        Assert.Equal(ClcConfigurationErrorReason.ConfigurationCreated, error.Reason);
        Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(fixture.ConfigurationPath));
    }

    [Fact]
    public void WindowsDriveRelativePathsCannotDependOnTheProcessDirectory()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new BootstrapFixture();
        foreach (var path in new[] { "C:example.json", @"\templates\example.json" })
        {
            Assert.Throws<ArgumentException>(() => fixture.Load(fixture.CreateBuilder(), path));
        }
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.ConfigurationPath)));
    }

    [Fact]
    public void MissingExampleFailsBeforeCreatingDestinationDirectories()
    {
        using var fixture = new BootstrapFixture();
        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));
        Assert.Equal(ClcConfigurationErrorReason.ExampleFileMissing, error.Reason);
        Assert.Equal(fixture.ExamplePath, error.FilePath);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.ConfigurationPath)));
    }

    [Fact]
    public void DirectoryInsteadOfExampleIsReportedAsUnreadable()
    {
        using var fixture = new BootstrapFixture();
        Directory.CreateDirectory(fixture.ExamplePath);
        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));
        Assert.Equal(ClcConfigurationErrorReason.ExampleFileUnreadable, error.Reason);
        Assert.False(File.Exists(fixture.ConfigurationPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryAtOperationalPathIsUnreadableAndKeepsExistingData(bool withExample)
    {
        using var fixture = new BootstrapFixture();
        if (withExample)
        {
            fixture.WriteExample("{\"Token\":\"SECRET_SENTINEL\"}");
        }
        Directory.CreateDirectory(fixture.ConfigurationPath);
        var sentinelPath = Path.Combine(fixture.ConfigurationPath, "keep.txt");
        File.WriteAllText(sentinelPath, "keep");

        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));

        Assert.Equal(ClcConfigurationErrorReason.UnreadableFile, error.Reason);
        Assert.Equal(fixture.ConfigurationPath, error.FilePath);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("SECRET_SENTINEL", error.ToString());
        Assert.Equal("keep", File.ReadAllText(sentinelPath));
    }

    [Fact]
    public void UnreadableOperationalFileKeepsPriorConfigurationAndPaths()
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("""{"Value":"previous"}""");
        var builder = fixture.CreateBuilder();
        var previous = fixture.Load(builder);
        const string nextName = "clc-locked-test";
        const string nextJson = """{"Value":"locked"}""";
        fixture.WriteConfiguration(nextJson, nextName);
        var nextPath = fixture.ResolvePaths(nextName).ConfigurationFilePath;
        var token = builder.Configuration.GetReloadToken();
        ClcConfigurationException error;
        using (File.Open(nextPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder, applicationDirectoryName: nextName));
        }

        Assert.Equal(ClcConfigurationErrorReason.UnreadableFile, error.Reason);
        Assert.Equal(nextPath, error.FilePath);
        Assert.False(token.HasChanged);
        Assert.Null(error.InnerException);
        Assert.Equal(nextJson, File.ReadAllText(nextPath));
        Assert.Equal("previous", builder.Configuration["Value"]);
        Assert.Same(previous, builder.GetClcApplicationPaths());
    }

    [Fact]
    public void FileAtOperationalParentPathPreventsBootstrap()
    {
        using var fixture = new BootstrapFixture();
        var paths = fixture.ResolvePaths(BootstrapFixture.AppName);
        Directory.CreateDirectory(paths.ApplicationDataDirectory);
        File.WriteAllText(paths.ConfigurationDirectory, "occupied");

        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));

        Assert.Equal(ClcConfigurationErrorReason.UnreadableFile, error.Reason);
        Assert.Equal(fixture.ConfigurationPath, error.FilePath);
        Assert.Equal("occupied", File.ReadAllText(paths.ConfigurationDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DanglingOperationalLinkPreventsBootstrap(bool linkInParentPath)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteExample("{}");
        var path = linkInParentPath ? Path.GetDirectoryName(fixture.ConfigurationPath)! : fixture.ConfigurationPath;
        var target = Path.Combine(fixture.ContentRoot, "missing");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            if (linkInParentPath) { Directory.CreateSymbolicLink(path, target); }
            else { File.CreateSymbolicLink(path, target); }
        }
        catch (IOException error) when (OperatingSystem.IsWindows() && error.HResult == unchecked((int)0x80070522))
        {
            output.WriteLine("Windows denied symbolic link creation. This case requires Developer Mode or link privileges.");
            return;
        }

        var failure = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));

        Assert.Equal(ClcConfigurationErrorReason.UnreadableFile, failure.Reason);
        Assert.Equal(fixture.ConfigurationPath, failure.FilePath);
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));
        Assert.False(Path.Exists(target));
    }

    [Theory]
    [InlineData(ClcConfigurationErrorReason.MalformedJson)]
    [InlineData(ClcConfigurationErrorReason.InvalidEncoding)]
    [InlineData(ClcConfigurationErrorReason.SizeLimitExceeded)]
    [InlineData(ClcConfigurationErrorReason.InvalidFrameworkLogLevel)]
    public void InvalidOperationalConfigurationReportsItsOwnFailureWithoutAnExample(ClcConfigurationErrorReason reason)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration(reason switch
        {
            ClcConfigurationErrorReason.MalformedJson => """{"Token":"SECRET_SENTINEL\uD800"}""",
            ClcConfigurationErrorReason.InvalidFrameworkLogLevel => """{"Logging":{"LogLevel":{"Default":"SECRET_SENTINEL"}}}""",
            _ => "{}"
        });
        if (reason == ClcConfigurationErrorReason.InvalidEncoding)
        {
            File.WriteAllBytes(fixture.ConfigurationPath, [0xff]);
        }
        else if (reason == ClcConfigurationErrorReason.SizeLimitExceeded)
        {
            using var file = File.OpenWrite(fixture.ConfigurationPath);
            file.SetLength(ExternalConfigurationLoader.MaximumConfigurationBytes + 1);
        }

        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));

        Assert.Equal(reason, error.Reason);
        Assert.Equal(fixture.ConfigurationPath, error.FilePath);
        Assert.DoesNotContain("SECRET_SENTINEL", error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void MissingFileErrorFromReloadSubscriberDoesNotTriggerBootstrap()
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("{}");
        var builder = fixture.CreateBuilder();
        var failure = new ClcConfigurationException(ClcConfigurationErrorReason.MissingFile, fixture.ConfigurationPath, null, null);
        using var subscription = builder.Configuration.GetReloadToken().RegisterChangeCallback(_ => throw failure, null);

        var error = Assert.Throws<AggregateException>(() => fixture.Load(builder));

        Assert.Same(failure, Assert.Single(error.Flatten().InnerExceptions));
        Assert.Equal("{}", File.ReadAllText(fixture.ConfigurationPath));
        Assert.Single(builder.Configuration.Sources);
        Assert.Equal(fixture.ConfigurationPath, builder.GetClcApplicationPaths().ConfigurationFilePath);
    }

    [Fact]
    public void ExistingConfigurationIsNotOverwrittenOrDependentOnAnExample()
    {
        using var fixture = new BootstrapFixture();
        const string existing = "{\"Value\":\"existing\",\"urls\":\"http://external.test\"}";
        fixture.WriteConfiguration(existing);
        var builder = fixture.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Value"] = "ambient",
            ["AmbientOnly"] = "removed",
            ["http_ports"] = "8080"
        });
        // No example exists. Even an unusable source option is irrelevant to an existing file.
        fixture.Load(builder, " ");
        Assert.Equal("existing", builder.Configuration["Value"]);
        Assert.Null(builder.Configuration["AmbientOnly"]);
        Assert.Equal("8080", builder.Configuration["http_ports"]);
        Assert.Equal("http://external.test", builder.Configuration["urls"]);
        Assert.Equal(existing, File.ReadAllText(fixture.ConfigurationPath));
        fixture.WriteExample("{\"Value\":\"replacement\"}");
        fixture.Load(builder);
        Assert.Equal(existing, File.ReadAllText(fixture.ConfigurationPath));
        File.WriteAllText(fixture.ConfigurationPath, "{\"Value\":\"later\"}");
        Assert.Equal("existing", builder.Configuration["Value"]);
    }

    [Theory]
    [InlineData("{\"Value\":\"REPLACE_ME\"}")]
    [InlineData("{\"Connection\":\"Server=private;Password=REPLACE_ME;\"}")]
    [InlineData("{\"Values\":[\"REPLACE_ME\"]}")]
    [InlineData("{\"REPLACE_ME\":\"value\"}")]
    [InlineData("{ /* REPLACE_ME */ \"Value\":\"value\"}")]
    public void LiteralMarkerAnywhereInExistingTextStopsOnlyTheOptedInHelper(string json)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration(json);
        var builder = fixture.CreateBuilder();
        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder));
        Assert.Equal(ClcConfigurationErrorReason.UnreplacedPlaceholder, error.Reason);
        Assert.Equal(json, File.ReadAllText(fixture.ConfigurationPath));
        Assert.DoesNotContain("Server=private", error.ToString());
        // Preserve the existing normal-startup and hostless-reader contract.
        ExternalConfigurationLoader.AddFromFile(builder, BootstrapFixture.AppName, fixture.ConfigurationPath);
        ClcConfigurationReader.LoadFromFile(BootstrapFixture.AppName, fixture.ConfigurationPath);
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf16")]
    [InlineData("utf32")]
    public void MarkerCheckingUsesTheSameDecodedSnapshotForSupportedEncodings(string name)
    {
        using var fixture = new BootstrapFixture();
        var encoding = name switch { "utf16" => Encoding.Unicode, "utf32" => Encoding.UTF32, _ => Encoding.UTF8 };
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.ConfigurationPath)!);
        File.WriteAllText(fixture.ConfigurationPath, "{\"Token\":\"REPLACE_ME\"}", encoding);
        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));
        Assert.Equal(ClcConfigurationErrorReason.UnreplacedPlaceholder, error.Reason);
    }

    [Theory]
    [InlineData("replace_me")]
    [InlineData("Replace_Me")]
    [InlineData("REPLACE\\u005fME")]
    public void MarkerIsLiteralAndCaseSensitive(string value)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("{\"Value\":\"" + value + "\"}");
        fixture.Load(fixture.CreateBuilder());
    }

    [Fact]
    public void InvalidExistingJsonStillFailsWithoutReplacingIt()
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("not json");
        fixture.WriteExample("{}");
        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));
        Assert.Equal(ClcConfigurationErrorReason.MalformedJson, error.Reason);
        Assert.Equal("not json", File.ReadAllText(fixture.ConfigurationPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicBootstrapOverloadsUseContentRootAndDoNotWriteWhenExampleIsAbsent(bool web)
    {
        using var fixture = new BootstrapFixture();
        var name = $"clc-bootstrap-public-{Guid.NewGuid():N}";
        var builder = fixture.CreateBuilder(web);
        var error = Assert.Throws<ClcConfigurationException>(() =>
        {
            if (builder is WebApplicationBuilder webBuilder) { webBuilder.AddClcConfigurationWithBootstrap(name); }
            else { builder.AddClcConfigurationWithBootstrap(name); }
        });
        Assert.Equal(ClcConfigurationErrorReason.ExampleFileMissing, error.Reason);
        Assert.Equal(fixture.ExamplePath, error.FilePath);
        Assert.False(Directory.Exists(ClcApplicationPaths.Resolve(name).ApplicationDataDirectory));
        Assert.False(builder.Properties.ContainsKey(typeof(ClcApplicationPaths)));
        Assert.Throws<InvalidOperationException>(() => builder.GetClcApplicationPaths());
    }

    [Fact]
    public void PublicOverloadsRejectNullBuilders()
    {
        Assert.Throws<ArgumentNullException>(() =>
            ClcConfigurationBuilderExtensions.AddClcConfigurationWithBootstrap((WebApplicationBuilder)null!, "clc-test"));
        Assert.Throws<ArgumentNullException>(() =>
            ClcConfigurationBuilderExtensions.AddClcConfigurationWithBootstrap((IHostApplicationBuilder)null!, "clc-test"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Other":{"ApplicationDirectoryName":"elsewhere"},"ClcConfiguration:ApplicationDirectoryName":"elsewhere"}""")]
    [InlineData("""{"ClcConfiguration":{}}""")]
    public void AbsentNestedPropertyUsesTheDefault(string json)
    {
        using var fixture = new BootstrapFixture();
        File.WriteAllText(fixture.SettingsPath, json);
        fixture.WriteConfiguration("{}");
        Assert.Equal(fixture.ConfigurationPath, fixture.Load(fixture.CreateBuilder(), bootstrap: false).ConfigurationFilePath);
    }

    [Fact]
    public void IndependentInitializationsOfTheSameDefaultKeepTheirOwnIdentity()
    {
        using var fixture = new BootstrapFixture();
        var original = fixture.CreateBuilder();
        var preview = fixture.CreateBuilder();
        fixture.WriteConfiguration("""{"Value":"original"}""");
        fixture.WriteConfiguration("""{"Value":"preview"}""", "preview");
        var first = fixture.Load(original, bootstrap: false);
        File.WriteAllText(fixture.SettingsPath, """{"ClcConfiguration":{"ApplicationDirectoryName":"preview"}}""");
        var second = fixture.Load(preview, bootstrap: false);
        File.Delete(fixture.SettingsPath);
        Assert.Equal(fixture.ConfigurationPath, first.ConfigurationFilePath);
        Assert.Equal(fixture.ResolvePaths("preview").ConfigurationFilePath, second.ConfigurationFilePath);
        Assert.Equal("original", original.Configuration["Value"]);
        Assert.Equal("preview", preview.Configuration["Value"]);
        Assert.Same(first, original.GetClcApplicationPaths());
        Assert.Same(second, preview.GetClcApplicationPaths());
        Assert.Equal(first.ConfigurationFilePath, fixture.Load(preview, bootstrap: false).ConfigurationFilePath);
        Assert.Equal("original", preview.Configuration["Value"]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"  \"")]
    [InlineData("42")]
    [InlineData("false")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"../SECRET\"")]
    [InlineData("\"C:\\\\SECRET\"")]
    [InlineData("\"CON.txt\"")]
    [InlineData("\"SECRET \"")]
    [InlineData("\"SECRET\\uDC00\"")]
    [MemberData(nameof(OversizedOverride))]
    public void InvalidOverrideCannotFallBackToPreviouslyLoadedDefault(string value)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteConfiguration("""{"Value":"original"}""");
        var builder = fixture.CreateBuilder();
        var previous = fixture.Load(builder);
        File.WriteAllText(fixture.SettingsPath, """{"ClcConfiguration":{"ApplicationDirectoryName":""" + value + "}}");
        var token = builder.Configuration.GetReloadToken();
        foreach (var bootstrap in new[] { true, false })
        {
            var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder, bootstrap: bootstrap));
            Assert.Equal(ClcConfigurationErrorReason.InvalidApplicationDirectoryOverride, error.Reason);
            Assert.False(token.HasChanged);
            Assert.Equal(fixture.SettingsPath, error.FilePath);
            Assert.Contains("ClcConfiguration:ApplicationDirectoryName", error.Message);
            Assert.DoesNotContain("SECRET", error.ToString());
            Assert.Null(error.InnerException);
            Assert.Same(previous, builder.GetClcApplicationPaths());
            Assert.Equal("original", builder.Configuration["Value"]);
        }
    }

    public static TheoryData<string> OversizedOverride => new() { "\"" + new string('é', 128) + "\"" };

    [Theory]
    [InlineData("""{"ClcConfiguration":null}""")]
    [InlineData("""{"ClcConfiguration":"SECRET"}""")]
    [InlineData("""{"ClcConfiguration":[]}""")]
    [InlineData("""{"ClcConfiguration":{},"clcConfiguration":{}}""")]
    [InlineData("""{"ClcConfiguration":{"ApplicationDirectoryName":"SECRET","applicationDirectoryName":"SECRET"}}""")]
    [InlineData("""{"SECRET":""", ClcConfigurationErrorReason.MalformedJson)]
    [InlineData("[]", ClcConfigurationErrorReason.InvalidRootShape)]
    public void InvalidSettingsStopBootstrapBeforeCreatingFiles(string json,
        ClcConfigurationErrorReason reason = ClcConfigurationErrorReason.InvalidApplicationDirectoryOverride)
    {
        using var fixture = new BootstrapFixture();
        fixture.WriteExample("{}");
        File.WriteAllText(fixture.SettingsPath, json);
        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));
        Assert.Equal(reason, error.Reason);
        Assert.Equal(fixture.SettingsPath, error.FilePath);
        Assert.DoesNotContain("SECRET", error.ToString());
        Assert.Null(error.InnerException);
        Assert.False(File.Exists(fixture.ConfigurationPath));
    }

    [Fact]
    public void UnreadableSettingsAreDifferentFromAnAbsentFile()
    {
        using var fixture = new BootstrapFixture();
        Directory.CreateDirectory(fixture.SettingsPath);
        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));
        Assert.Equal(ClcConfigurationErrorReason.UnreadableFile, error.Reason);
        Assert.Equal(fixture.SettingsPath, error.FilePath);
    }

    [Fact]
    public void DanglingSettingsLinkDoesNotSelectTheDefaultOnUnix()
    {
        // Windows developer mode or administrative privileges would be needed to create the fixture.
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var fixture = new BootstrapFixture();
        File.CreateSymbolicLink(fixture.SettingsPath, Path.Combine(fixture.BaseDirectory, "missing.json"));
        var error = Assert.Throws<ClcConfigurationException>(() => fixture.Load(fixture.CreateBuilder()));
        Assert.Equal(ClcConfigurationErrorReason.UnreadableFile, error.Reason);
        Assert.Equal(fixture.SettingsPath, error.FilePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OverrideIsResolvedBeforeLoadingOrBootstrapping(bool web)
    {
        using var fixture = new BootstrapFixture();
        File.WriteAllText(fixture.SettingsPath, """
            { // Only the nested identity selects a directory.
              "clcCONFIGURATION":{"applicationDIRECTORYname":"preview",},
              "Logging":{"LogLevel":{"Default":"irrelevant"}},
              "ConnectionStrings":{"Default":"local-only"},
            }
            """);
        File.WriteAllText(Path.Combine(fixture.ContentRoot, "appsettings.json"),
            """{"ClcConfiguration":{"ApplicationDirectoryName":"wrong-content-root"}}""");
        const string example = """{"Value":"REPLACE_ME"}""";
        fixture.WriteExample(example);
        var builder = fixture.CreateBuilder(web);
        Assert.Throws<ArgumentException>(() => fixture.Load(builder, applicationDirectoryName: "../invalid"));
        var missing = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder, bootstrap: false));
        Assert.Equal(ClcConfigurationErrorReason.MissingFile, missing.Reason);
        var created = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder));
        Assert.Equal(ClcConfigurationErrorReason.ConfigurationCreated, created.Reason);
        Assert.Equal(fixture.ResolvePaths("preview").ConfigurationFilePath, created.FilePath);
        Assert.Equal(missing.FilePath, created.FilePath);
        Assert.Equal(example, File.ReadAllText(created.FilePath));
        var placeholder = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder));
        Assert.Equal(ClcConfigurationErrorReason.UnreplacedPlaceholder, placeholder.Reason);
        Assert.False(Directory.Exists(fixture.ResolvePaths(BootstrapFixture.AppName).ApplicationDataDirectory));
        const string operational = """{"Value":"preview","ClcConfiguration":{"ApplicationDirectoryName":"elsewhere"}}""";
        File.WriteAllText(created.FilePath, operational);
        Assert.Equal(created.FilePath, fixture.Load(builder).ConfigurationFilePath);
        Assert.Equal("preview", builder.Configuration["Value"]);
        Assert.Equal("elsewhere", builder.Configuration["ClcConfiguration:ApplicationDirectoryName"]);
        Assert.Null(builder.Configuration["ConnectionStrings:Default"]);
        Assert.Equal(operational, File.ReadAllText(created.FilePath));

        fixture.WriteConfiguration("""{"Value":"default"}""");
        File.Delete(created.FilePath);
        var stillMissing = Assert.Throws<ClcConfigurationException>(() => fixture.Load(builder, bootstrap: false));
        Assert.Equal(created.FilePath, stillMissing.FilePath);
        Assert.Equal(created.FilePath, builder.GetClcApplicationPaths().ConfigurationFilePath);
    }

    private sealed class BootstrapFixture : IDisposable
    {
        internal const string AppName = "clc-bootstrap-test";
        private readonly string root = Directory.CreateTempSubdirectory("clc-bootstrap-test-").FullName;
        internal string ContentRoot => Directory.CreateDirectory(Path.Combine(root, "content")).FullName;
        internal string BaseDirectory => Directory.CreateDirectory(Path.Combine(root, "deployment")).FullName;
        internal string SettingsPath => Path.Combine(BaseDirectory, "appsettings.json");
        internal string ExamplePath => Path.Combine(ContentRoot, "config", "example.json");
        internal string ConfigurationPath => ResolvePaths(AppName).ConfigurationFilePath;

        internal ClcApplicationPaths ResolvePaths(string applicationDirectoryName) =>
            ClcApplicationPaths.Resolve(applicationDirectoryName, Path.Combine(root, "appdata"));

        internal IHostApplicationBuilder CreateBuilder(bool web = false)
        {
            string[] args = ["--hostBuilder:reloadConfigOnChange=false"];
            return web
                ? WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = ContentRoot })
                : Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = ContentRoot });
        }

        internal void WriteExample(string json)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ExamplePath)!);
            File.WriteAllText(ExamplePath, json);
        }

        internal void WriteConfiguration(string json, string applicationDirectoryName = AppName)
        {
            var paths = ResolvePaths(applicationDirectoryName);
            Directory.CreateDirectory(paths.ConfigurationDirectory);
            File.WriteAllText(paths.ConfigurationFilePath, json);
        }

        internal ClcApplicationPaths Load(IHostApplicationBuilder builder, string? example = null,
            bool bootstrap = true, string applicationDirectoryName = AppName)
        {
            var paths = ApplicationDirectoryResolver.Resolve(applicationDirectoryName, BaseDirectory, Path.Combine(root, "appdata"));
            var result = bootstrap
                ? ClcConfigurationBuilderExtensions.AddClcConfigurationWithBootstrap(builder, paths, example)
                : ClcConfigurationBuilderExtensions.AddClcConfiguration(builder, paths);
            Assert.Same(builder, result);
            return paths;
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
