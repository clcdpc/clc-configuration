using System.Xml.Linq;

namespace Clc.Configuration.Tests;

public sealed partial class PackageConsumerTests
{
    [Fact]
    public async Task PackedGuardChecksSelectedStaticWebAssetsBeforeCopy()
    {
        using var temporary = new TemporaryDirectory();
        var root = temporary.Path;
        var (template, cache) = await CreateReleaseSafeguardConsumer(root, "return 0;");
        const string content = """{"test":"static asset fixture"}""";
        void Fixture(string relativePath)
        {
            var path = Path.Combine(root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        var library = Path.Combine(root, "Library", "Library.csproj");
        Fixture("Library/wwwroot/nested/ApPlIcAtIoN.JsOn");
        File.WriteAllText(library, """
            <Project Sdk="Microsoft.NET.Sdk.Razor">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
            </Project>
            """);
        Fixture("inputs/application.json");
        Fixture("inputs/palette.json");
        // Stop at the first SDK copy even if the package ever loses the Web guard.
        File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), """
            <Project>
              <Target Name="AssertStaticCopyWasBlocked" Condition="'$(ExpectStaticRejection)' == 'true'"
                      BeforeTargets="_PublishCopyStaticWebAssetsPreserveNewest;_PublishCopyStaticWebAssetsAlways;_PublishCopyStaticWebAssetsIfDifferent">
                <Error Text="Reached the static asset copy boundary without CLC validation." />
              </Target>
            </Project>
            """);

        foreach (var (name, destination) in new[]
        {
            ("root", "application.json"),
            ("nested", "nested/APPLICATION.JSON"),
            ("source", "linked/catalog.json"),
            ("destination", "linked/ApPlIcAtIoN.JsOn"),
            ("reference", "_content/Library/nested/ApPlIcAtIoN.JsOn"),
            ("allowed", "config/application.Example.json"),
            ("opt-out", "application.json")
        })
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            var project = Path.Combine(directory, "Web.csproj");
            var document = XDocument.Load(template);
            document.Root!.SetAttributeValue("Sdk", "Microsoft.NET.Sdk.Web");
            var items = new XElement("ItemGroup");
            document.Root.Add(items);
            File.WriteAllText(Path.Combine(directory, "Program.cs"), "return 0;");
            var catalog = name == "allowed" ? "owner's catalog.json" : "catalog.json";
            Fixture($"{name}/wwwroot/{catalog}");
            if (name is "source" or "destination")
            {
                var source = name == "source" ? "application.json" : "palette.json";
                items.Add(new XElement("Content", new XAttribute("Include", $"../inputs/{source}"),
                    new XAttribute("Link", $"wwwroot/{destination}"),
                    new XAttribute("CopyToPublishDirectory", name == "source" ? "Always" : "IfDifferent")));
            }
            else if (name == "reference")
            {
                items.Add(new XElement("ProjectReference", new XAttribute("Include", library)));
            }
            else
            {
                Fixture($"{name}/wwwroot/{destination}");
            }
            if (name == "allowed")
            {
                Fixture($"{name}/wwwroot/excluded/application.json");
                items.Add(new XElement("Content", new XAttribute("Update", "wwwroot/excluded/application.json"),
                    new XAttribute("CopyToPublishDirectory", "Never")));
            }
            document.Save(project);
            await RunDotnetAsync(directory, ["restore", project], cache);
            if (name == "root")
            {
                await RunDotnetAsync(directory, ["build", project, "--no-restore"], cache);
            }

            var output = Path.Combine(root, "publish", name);
            var args = new List<string> { "publish", project, "--no-restore", "-o", output };
            if (name == "opt-out") { args.Add("-p:ClcConfigurationValidatePublish=false"); }
            var allowed = name is "allowed" or "opt-out";
            if (!allowed) { args.Add("-p:ExpectStaticRejection=true"); }
            var result = await RunDotnetAsync(directory, args, cache, allowed ? 0 : 1);
            var webRoot = Path.Combine(output, "wwwroot");
            var asset = Path.Combine(webRoot, destination);
            if (allowed)
            {
                Assert.Equal(content, File.ReadAllText(asset));
                Assert.Equal(content, File.ReadAllText(Path.Combine(webRoot, catalog)));
                Assert.False(File.Exists(Path.Combine(webRoot, "excluded", "application.json")));
            }
            else
            {
                Assert.Contains("CLC_CONFIG001", result.StandardOutput + result.StandardError);
                Assert.Contains(Path.GetFileName(destination), result.StandardOutput + result.StandardError);
                Assert.False(File.Exists(asset));
            }
        }
    }

    [Fact]
    public async Task PackedGuardChecksWebProfileStagingAfterExclusions()
    {
        using var temporary = new TemporaryDirectory();
        var root = temporary.Path;
        var (project, cache) = await CreateReleaseSafeguardConsumer(root, "return 0;");
        var document = XDocument.Load(project);
        document.Root!.SetAttributeValue("Sdk", "Microsoft.NET.Sdk.Web");
        document.Root.Add(XElement.Parse("""
            <ItemGroup>
              <DotNetPublishFiles Include="../palette.json" DestinationRelativePath="$(FixtureDestination)">
                <Exclude>$(ExcludeFixture)</Exclude>
              </DotNetPublishFiles>
              <DotNetPublishFiles Include="../owner's example.json" DestinationRelativePath="nested/owner's example.json" />
              <Content Include="../palette.json" Link="nested/Application.Json." CopyToPublishDirectory="Always"
                       Condition="'$(UseOrdinaryCopy)' == 'true'" />
            </ItemGroup>
            """));
        document.Save(project);
        File.WriteAllText(Path.Combine(root, "palette.json"), "{}");
        File.WriteAllText(Path.Combine(root, "owner's example.json"), "{}");
        var staging = Path.Combine(root, "staging");
        var output = Path.Combine(root, "output");
        foreach (var (destination, exclude, ordinaryCopy, rejected) in new[]
        {
            ("nested/Application.Json", false, false, true),
            ("nested/Application.Json.", false, false, true),
            ("nested/Application.Json.", true, true, true),
            ("nested/Application.Json", true, false, false)
        })
        {
            var result = await RunDotnetAsync(root, ["build", project, "-p:DeployOnBuild=true",
                "-p:WebPublishMethod=FileSystem", $"-p:PublishUrl={output}",
                $"-p:PublishIntermediateOutputPath={staging}{Path.DirectorySeparatorChar}",
                $"-p:FixtureDestination={destination}", $"-p:ExcludeFixture={exclude}", $"-p:UseOrdinaryCopy={ordinaryCopy}"],
                cache, rejected ? 1 : 0);
            if (!rejected)
            {
                Assert.Equal("{}", File.ReadAllText(Path.Combine(output, "nested", "owner's example.json")));
            }
            else
            {
                Assert.Contains("CLC_CONFIG001", result.StandardOutput + result.StandardError);
                Assert.False(File.Exists(Path.Combine(staging, destination)));
                Assert.False(File.Exists(Path.Combine(output, destination)));
            }
            Assert.False(File.Exists(Path.Combine(staging, "nested", "Application.Json")));
            Assert.False(File.Exists(Path.Combine(output, "nested", "Application.Json")));
        }
    }
}
