using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace Clc.Configuration.Tests;

public sealed partial class PackageConsumerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackedPublishGuardRejectsOperationalNamesUnderTurkishCulture(bool singleFile)
    {
        using var temporary = new TemporaryDirectory();
        var root = temporary.Path;
        var configuration = GetBuildConfiguration();
        var (project, packageCache) = await CreateReleaseSafeguardConsumer(root, """
            using System.Globalization;

            return 0;

            internal static class StartupHook
            {
                public static void Initialize()
                {
                    var culture = CultureInfo.GetCultureInfo("tr-TR");
                    CultureInfo.DefaultThreadCurrentCulture = culture;
                    CultureInfo.CurrentCulture = culture;
                }
            }
            """);
        var hookOutput = Path.Combine(root, "startup-hook");
        await RunDotnetAsync(root, ["build", project, "-c", configuration, "-o", hookOutput], packageCache);
        var hook = Path.Combine(hookOutput, "Clc.Configuration.Tests.dll");

        const string example = """{"Example":"CLC_EXAMPLE_PROBE"}""";
        const string operational = """{"Operational":"CLC_OPERATIONAL_PROBE"}""";
        const string excluded = """{"Excluded":"CLC_EXCLUDED_PROBE"}""";
        var fixtures = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(project)!, "Fixtures")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(fixtures, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "APPLICATION.JSON"), operational);
        File.WriteAllText(Path.Combine(fixtures, "payload.json"), operational);
        File.WriteAllText(Path.Combine(fixtures, "ApPlIcAtIoN.Example.JsOn"), example);
        File.WriteAllText(Path.Combine(fixtures, "ApPlIcAtIoN.JsOn"), excluded);

        var document = XDocument.Load(project);
        document.Root!.Add(XElement.Parse("""
            <ItemGroup>
              <None Remove="Fixtures/**/*" />
              <Content Include="Fixtures/ApPlIcAtIoN.Example.JsOn" Link="config/ApPlIcAtIoN.Example.JsOn" CopyToPublishDirectory="Always" />
              <Content Include="Fixtures/ApPlIcAtIoN.JsOn" Link="excluded/ApPlIcAtIoN.JsOn" CopyToPublishDirectory="Never" />
              <Content Include="Fixtures/nested/APPLICATION.JSON" Link="config/source.json" CopyToPublishDirectory="Always"
                       Condition="'$(GuardCase)' == 'source'" />
              <Content Include="Fixtures/payload.json" Link="config/ApPlIcAtIoN.JsOn" CopyToPublishDirectory="Always"
                       Condition="'$(GuardCase)' == 'destination'" />
            </ItemGroup>
            """),
            XElement.Parse("""
                <Target Name="VerifyGuardCulture" BeforeTargets="ClcConfigurationValidatePublish;ClcConfigurationValidatePublishCopy">
                  <Error Condition="$([System.Text.RegularExpressions.Regex]::IsMatch('I', '(?i)^i$')) Or
                                    !$([System.Text.RegularExpressions.Regex]::IsMatch('ı', '(?i)^I$'))"
                         Text="Publish guard did not run under Turkish casing rules." />
                  <Message Importance="high" Text="Verified Turkish casing in the publish guard process." />
                </Target>
                """),
            XElement.Parse("""
                <Target Name="ReportBundlePreparation" BeforeTargets="PrepareForBundle">
                  <Message Importance="high" Text="Preparing to bundle publish items." />
                </Target>
                """));
        document.Save(project);

        var publish = Path.Combine(root, "publish");
        var executable = OperatingSystem.IsWindows() ? "Clc.Configuration.Tests.exe" : "Clc.Configuration.Tests";
        async Task<string> Publish(string testCase, string directory, int expectedExitCode, bool optOut = false)
        {
            var args = new List<string>
            {
                "publish", project, "-c", configuration, "-o", directory, "--self-contained", "false",
                "--disable-build-servers", $"-p:GuardCase={testCase}"
            };
            if (singleFile)
            {
                args.AddRange(["-r", RuntimeInformation.RuntimeIdentifier, "-p:PublishSingleFile=true", "-p:IncludeAllContentForSelfExtract=true"]);
            }
            if (optOut)
            {
                args.Add("-p:ClcConfigurationValidatePublish=false");
            }
            var result = await RunPackageProcessAsync(root, "dotnet", args, packageCache, expectedExitCode, "DOTNET_STARTUP_HOOKS", hook);
            return result.StandardOutput + result.StandardError;
        }

        foreach (var forbidden in new[] { "source", "destination" })
        {
            var directory = Path.Combine(publish, forbidden);
            var output = await Publish(forbidden, directory, expectedExitCode: 1);
            Assert.True(output.Contains("Verified Turkish casing in the publish guard process.", StringComparison.Ordinal), output);
            Assert.True(output.Contains("CLC_CONFIG001", StringComparison.Ordinal), output);
            Assert.DoesNotContain("CLC_OPERATIONAL_PROBE", output);
            Assert.DoesNotContain("Preparing to bundle publish items.", output);
            Assert.False(File.Exists(Path.Combine(directory, "config", "source.json")));
            Assert.False(File.Exists(Path.Combine(directory, "config", "ApPlIcAtIoN.JsOn")));
        }

        var allowed = Path.Combine(publish, "examples");
        var allowedOutput = await Publish("examples", allowed, expectedExitCode: 0);
        Assert.Contains("Verified Turkish casing in the publish guard process.", allowedOutput);
        var optOutOutput = Path.Combine(publish, "opt-out");
        await Publish("destination", optOutOutput, expectedExitCode: 0, optOut: true);
        if (singleFile)
        {
            var bundle = File.ReadAllBytes(Path.Combine(allowed, executable));
            Assert.True(bundle.AsSpan().IndexOf("CLC_EXAMPLE_PROBE"u8) >= 0);
            Assert.Equal(-1, bundle.AsSpan().IndexOf("CLC_EXCLUDED_PROBE"u8));
            Assert.Equal(-1, bundle.AsSpan().IndexOf("CLC_OPERATIONAL_PROBE"u8));
            var optedOutBundle = File.ReadAllBytes(Path.Combine(optOutOutput, executable));
            Assert.True(optedOutBundle.AsSpan().IndexOf("CLC_OPERATIONAL_PROBE"u8) >= 0);
        }
        else
        {
            Assert.Equal(example, File.ReadAllText(Path.Combine(allowed, "config", "ApPlIcAtIoN.Example.JsOn")));
            Assert.False(File.Exists(Path.Combine(allowed, "excluded", "ApPlIcAtIoN.JsOn")));
            Assert.Equal(operational, File.ReadAllText(Path.Combine(optOutOutput, "config", "ApPlIcAtIoN.JsOn")));
        }
    }
}
