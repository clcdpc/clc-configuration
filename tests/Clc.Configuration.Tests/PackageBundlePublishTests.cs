using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace Clc.Configuration.Tests;

public sealed partial class PackageConsumerTests
{
    [Fact]
    public async Task PackedGuardChecksFinalBundleInputsBeforeGeneration()
    {
        using var temporary = new TemporaryDirectory();
        var root = temporary.Path;
        var (project, cache) = await CreateReleaseSafeguardConsumer(root, "return 0;");
        var directory = Path.GetDirectoryName(project)!;
        var document = XDocument.Load(project);
        document.Root!.Add(XElement.Parse("""
            <PropertyGroup>
              <PublishSingleFile>true</PublishSingleFile>
              <SelfContained>false</SelfContained>
              <IncludeAllContentForSelfExtract>true</IncludeAllContentForSelfExtract>
            </PropertyGroup>
            """), XElement.Parse("""
            <ItemGroup>
              <None Update="owner's example.json" TargetPath="example.json" CopyToPublishDirectory="Always" />
              <None Update="sidecar.txt" CopyToPublishDirectory="Always" ExcludeFromSingleFile="true">
                <TargetPath Condition="'$(GuardCase)' == 'sidecar'">config/Application.Json</TargetPath>
              </None>
            </ItemGroup>
            """));
        document.Save(project);
        File.WriteAllText(Path.Combine(directory, "owner's example.json"), """{"test":"BUNDLE_EXAMPLE_MARKER"}""");
        File.WriteAllText(Path.Combine(directory, "sidecar.txt"), "SIDECAR_MARKER");

        // Directory.Build.targets is imported after NuGet targets. The negative cases have
        // no source payload on disk, so even a missing guard cannot produce a usable bundle.
        File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), """
            <Project>
              <Target Name="ProcessFixtureBundle" BeforeTargets="GenerateSingleFileBundle" DependsOnTargets="PrepareForBundle">
                <ItemGroup>
                  <FilesToBundle Include="absent/nested/APPLICATION.JSON" RelativePath="config/catalog.json"
                                 Condition="'$(GuardCase)' == 'source'" />
                  <FilesToBundle Include="absent/palette.json" RelativePath="nested/ApPlIcAtIoN.JsOn"
                                 Condition="'$(GuardCase)' == 'introduced'" />
                  <FilesToBundle Update="@(FilesToBundle)" Condition="'%(FilesToBundle.RelativePath)' == 'example.json'">
                    <RelativePath>owner's config/application.Example.json</RelativePath>
                    <RelativePath Condition="'$(GuardCase)' == 'renamed' Or '$(GuardCase)' == 'incremental'">nested/ApPlIcAtIoN.JsOn</RelativePath>
                  </FilesToBundle>
                  <FilesToBundle Include="absent/fixture.txt" RelativePath="fixture.txt" Condition="'$(GuardCase)' == 'renamed'" />
                </ItemGroup>
                <Message Importance="high" Text="Processed fixture bundle: @(FilesToBundle->'%(RelativePath)', ', ')" />
              </Target>
            </Project>
            """);
        var rid = RuntimeInformation.RuntimeIdentifier;
        await RunDotnetAsync(directory, ["restore", project, "-r", rid], cache);
        var executableName = Path.GetFileNameWithoutExtension(project) + (OperatingSystem.IsWindows() ? ".exe" : "");
        foreach (var name in new[] { "introduced", "renamed", "source", "sidecar", "allowed", "opt-out" })
        {
            var output = Path.Combine(root, "publish", name);
            var args = new List<string> { "publish", project, "--no-restore", "-r", rid, "-o", output,
                $"-p:GuardCase={(name == "opt-out" ? "source" : name)}" };
            if (name == "opt-out")
            {
                var fixtures = Directory.CreateDirectory(Path.Combine(directory, "absent", "nested")).FullName;
                File.WriteAllText(Path.Combine(fixtures, "APPLICATION.JSON"), """{"test":"EXPLICIT_OPT_OUT_MARKER"}""");
                args.Add("-p:ClcConfigurationValidatePublish=false");
            }
            var result = await RunDotnetAsync(directory, args, cache, name is "allowed" or "opt-out" ? 0 : 1);
            var log = result.StandardOutput + result.StandardError;
            var executable = Path.Combine(output, executableName);
            if (name == "allowed")
            {
                Assert.Contains("owner's config/application.Example.json", log.Replace('\\', '/'));
                var bundle = File.ReadAllBytes(executable);
                Assert.True(bundle.AsSpan().IndexOf("BUNDLE_EXAMPLE_MARKER"u8) >= 0);
                Assert.Equal(-1, bundle.AsSpan().IndexOf("SIDECAR_MARKER"u8));
                Assert.Equal("SIDECAR_MARKER", File.ReadAllText(Path.Combine(output, "sidecar.txt")));
                // Make the existing output newer than every input. Only bundle metadata changes.
                File.SetLastWriteTimeUtc(executable, DateTime.UtcNow.AddHours(1));
                var timestamp = File.GetLastWriteTimeUtc(executable);
                args[^1] = "-p:GuardCase=incremental";
                var incremental = await RunDotnetAsync(directory, args, cache, expectedExitCode: 1);
                Assert.Contains("CLC_CONFIG001", incremental.StandardOutput + incremental.StandardError);
                Assert.Equal(timestamp, File.GetLastWriteTimeUtc(executable));
            }
            else if (name == "opt-out")
            {
                Assert.True(File.ReadAllBytes(executable).AsSpan().IndexOf("EXPLICIT_OPT_OUT_MARKER"u8) >= 0);
            }
            else
            {
                Assert.True(log.Contains("CLC_CONFIG001", StringComparison.Ordinal), log);
                Assert.False(File.Exists(executable));
                Assert.False(File.Exists(Path.Combine(output, "config", "Application.Json")));
                if (name != "sidecar") { Assert.Contains("Processed fixture bundle", log); }
            }
        }
    }
}
