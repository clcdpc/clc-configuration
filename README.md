# CLC Configuration

`Clc.Configuration` is a small .NET hosting library for loading an application's authoritative configuration from one `application.json` file under the operating system's ProgramData directory.

The package ID is `Clc.Configuration`. See [NuGet.org for available versions](https://www.nuget.org/packages/Clc.Configuration#versions-body), then add the desired version to the application project.

## Use it during startup

Add the package to an ASP.NET Core application, then call `AddClcConfiguration` immediately after creating the builder and before registering services that read application configuration:

```csharp
using Clc.Configuration;

public static class Program
{
    private static readonly ClcApplication Application = ClcApplication.Standard("ssrs-web");

    public static int Main(string[] args)
    {
        // Optional: opt in before logging, host construction, or operational configuration reads.
        if (ClcConfigurationCommandLine.TryHandle(args, Application, out var exitCode))
        {
            return exitCode;
        }

        var builder = WebApplication.CreateBuilder(args);
        builder.AddClcConfiguration(Application);

        builder.Services.AddOptions<MyOptions>()
            .Bind(builder.Configuration.GetSection("MyOptions"));

        var app = builder.Build();
        app.Run();
        return 0;
    }
}
```

Declare the canonical ID once in `Program.cs`. Use the repository name, normally lowercase kebab-case. Keep any existing `clc-` prefix. The package never adds or strips one. The entire ID must match the deployment grammar `[a-z0-9][a-z0-9-]{0,63}`. Windows device names are also rejected. Validation runs at `Standard`, even when a deployment override exists.

| Startup argument | Default configuration file on a typical Windows host |
| --- | --- |
| `ClcApplication.Standard("clc-api")` | `C:\ProgramData\clc-apps\clc-api\Config\application.json` |
| `ClcApplication.Standard("ssrs-web")` | `C:\ProgramData\clc-apps\ssrs-web\Config\application.json` |
| `ClcApplication.Standard("carousels")` | `C:\ProgramData\clc-apps\carousels\Config\application.json` |
| Legacy string `"clc-api"` | `C:\ProgramData\clc-api\Config\application.json` |
| Legacy string `"clc-ssrs-web"` | `C:\ProgramData\clc-ssrs-web\Config\application.json` |

**Upgrade from 0.1.0-beta.8.** Standard callers change roots even with no source changes. Beta.8 uses `<CommonApplicationData>/clc/<effective segment>`. This candidate uses `<CommonApplicationData>/clc-apps/<effective segment>`. Legacy string overloads keep their flat layout. Follow the [migration steps](#migrating-an-existing-application) before upgrading a standard caller or opting into standard paths.

## Optional deployment-specific directory name

Two deployments can run identical binaries in **Production** and use different operational settings. For example, an application that calls `AddClcConfiguration(ClcApplication.Standard("clc-api"))` ordinarily reads `C:\ProgramData\clc-apps\clc-api\Config\application.json`. In the preview deployment only, place this in the regular `appsettings.json` beside the published application:

```json
{
  "ClcConfiguration": {
    "ApplicationDirectoryName": "clc-api-preview"
  }
}
```

Preview now reads `C:\ProgramData\clc-apps\clc-api-preview\Config\application.json`. Startup, first-run bootstrap, and command-line discovery all read the nested property from the deployment-local `appsettings.json`. For framework-dependent and self-contained folder deployments, including IIS, this is the application base directory. For single-file deployments, place the file beside the deployed executable. With `IncludeAllContentForSelfExtract` enabled, .NET can use an extraction cache as its application base directory. The identity file is still read beside the executable, whether launched by absolute path, relative path, or filename through PATH. The working directory, host content root, environment-specific files, User Secrets, environment variables, command-line values, and previously registered providers cannot select the directory. The host keeps its original environment and content root.

Only the final segment changes. The ID remains `clc-api` and the effective root stays under lowercase `clc-apps`. A legacy call with the same override stays directly under CommonApplicationData. Legacy names and both layouts' overrides accept one portable Unicode directory name of at most 255 UTF-8 bytes. Absolute paths, separators, traversal, control characters, drive or stream syntax, unsafe trailing spaces or dots and Windows device names are rejected.

An absent file, section, or property uses the code-defined default. A present file must be a readable JSON object. Ordinary JSON comments, trailing commas, and case-insensitive property names are supported. The same bounded JSON reader handles both files (4 MiB, maximum depth 32). The section must be an object and the property must be a portable directory name. Explicit nulls, empty or whitespace-only names, invalid names, and duplicate case-insensitive definitions of either the section or the property stop resolution. Values are validated as supplied.

An invalid override stops initialization before either operational directory is used. If the host itself reads malformed JSON while creating its builder, it can report its own parse error before the CLC extension runs. A valid override selects only that directory, even if the default has a working configuration. Normal startup fails if the selected operational file is missing. Bootstrap can create it there. The identity lookup adds no provider or watcher. Unrelated local settings are discarded with the existing providers, subject to the listener controls below. An identically named key in the external file is ordinary application data. Restart the application after changing either file.

## Retrieve the configured application's paths

Configuration initialization records the effective deployment's `ClcApplicationPaths` on the host builder:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.AddClcConfiguration(ClcApplication.Standard("clc-api"));
builder.AddClcLogging(); // Optional with a Clc.Logging reference and using Clc.Logging.

var paths = builder.GetClcApplicationPaths();
```

After successful configuration or bootstrap, Clc.Logging reads the registered `ApplicationDataDirectory` without another identity argument. Downstream code should use this effective root or the `LogsDirectory` and `KeysDirectory` properties directly. Resolving the directory name again as a string would select the legacy layout.

For standard applications, `ApplicationId` and `CanonicalApplicationDataDirectory` describe the ID and root before any override. Both are null for legacy calls. `ApplicationDirectoryName` always identifies the selected storage segment.

`GetClcApplicationPaths` returns the paths from that host builder's latest committed file snapshot without accessing the filesystem. Calling it before the first file snapshot is installed throws `InvalidOperationException`. A file or identity validation failure, or bootstrap's `ConfigurationCreated` stop, preserves the previous values and paths and sends no reload notification. An in-memory test replacement preserves any existing path registration.

## Generic Host and Windows workers

The same extension supports `IHostApplicationBuilder`, including `HostApplicationBuilder`:

```csharp
using Clc.Configuration;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.AddClcConfiguration(ClcApplication.Standard("carousels"));
builder.Services.AddHostedService<Worker>();
using var host = builder.Build();
await host.RunAsync();
```

`Worker` is application-owned. Call the extension before service registration that reads configuration. The web and worker overloads use the same file parser, provider replacement, retained listener controls, and restart-only snapshot. Host environment and content root have already been established by the host builder. Workers use the same optional deployment directory name. The early `--clc-appdata-directory` opt-in also works for workers; see the [Worker sample](samples/Clc.Configuration.Worker).

For a Windows service, retain the application's usual `AddWindowsService` registration and `Microsoft.Extensions.Hosting.WindowsServices` dependency. This library does not install or manage services. Workers need only the .NET 10 base runtime. Reference `Microsoft.Extensions.Hosting` in the worker application to construct and run its host; the library depends on the hosting abstractions and configuration packages. Web applications continue to get ASP.NET Core from the Web SDK. Migrating a worker that currently merges environment files or variables requires explicitly adopting the authoritative-file contract below.

The generic overloads preserve concrete web and worker return types without referencing ASP.NET assemblies. Existing string signatures remain available. Specify the intended type if passing an untyped `default` literal to disambiguate overloads. A default-initialized `ClcApplication` cannot select a directory.

## File convention

Windows and Linux use `Environment.SpecialFolder.CommonApplicationData`. Each layout selects exactly one file.

```text
Standard   <CommonApplicationData>/clc-apps/<effective segment>/Config/application.json
Legacy     <CommonApplicationData>/<effective segment>/Config/application.json
```

The shared parent is lowercase `clc-apps`. Startup never probes a second layout, falls back to the default when an override is present, or merges configurations. Ordinary reads create nothing. A missing file reports `MissingFile` and the selected path.

Standard reads and bootstrap reject symbolic links, junctions, other reparse points and file/directory conflicts from the shared parent through `Config/application.json` as `UnreadableFile`. Operators must protect the common root, shared parent and application directories against unauthorized replacement during access. Path checks cannot prevent concurrent malicious renames. The package does not set ownership, change ACLs or provision Logs or Keys.

Provision `application.json` before starting the application and grant the application identity read access. Alternatively, explicitly opt into the starter-file helper below. The package does not supply application-specific settings.

## Optional first-run bootstrap

Web applications and Generic Host workers can use this **instead of** `AddClcConfiguration`:

```csharp
builder.AddClcConfigurationWithBootstrap(Application);
// Or select another example, absolute or relative to builder.Environment.ContentRootPath:
// builder.AddClcConfigurationWithBootstrap(Application, "templates/example.json");
```

The helper reads and validates the operational `Config/application.json` first. Unreadable or invalid configuration reports the operational path and its failure reason. A directory or dangling link at that path reports `UnreadableFile`. Only when the operational file is genuinely missing does the helper create the directory and copy `<ContentRootPath>/config/example.json` byte for byte to a unique temporary file in `Config`. It closes the copy before publishing it at the final path without overwriting. On Unix this step requires a filesystem that supports hard links. An interruption during copying can leave a temporary file. The next attempt uses a fresh name.

A successful copy **always throws `ClcConfigurationException` with `Reason == ConfigurationCreated`** to stop startup, even if the example has no placeholders. Edit the created file with deployment values, review its permissions, then restart. On subsequent calls, the helper rejects any literal, case-sensitive `REPLACE_ME` substring in the decoded file text, including comments, keys, and connection strings, with `Reason == UnreplacedPlaceholder`. This is a simple marker check, not application-specific validation or secret detection. The existing `AddClcConfiguration` and hostless reader do not enable it.

Missing/unreadable examples report `ExampleFileMissing` / `ExampleFileUnreadable`; creation failures report `BootstrapFailed`. Errors contain the relevant path and remedy, not configuration contents or inner exceptions. Do not catch these errors and continue building the host. The helper does not terminate the process, start services, manage ACLs/certificates, or coordinate concurrent initializers. Run initial setup once under an appropriately permitted identity; normal runtime only needs read access once the file exists.

The consuming application must keep its example sanitized and include it in build/publish output. For a Web/Worker SDK `Content` item, for example:

```xml
<Content Update="config/example.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
```

Use `None`/`Include` as appropriate for the consuming project and remove any conflicting application-owned exclusion. The package's publish guard permits named examples but still rejects operational `application.json`. The [Worker sample](samples/Clc.Configuration.Worker) demonstrates the opt-in and published example. No extra CLI flag is required; `--clc-appdata-directory` remains read-only when handled before builder creation.

## Application data paths and command-line discovery

For hostless standard discovery, `ClcApplicationPaths.Resolve(application)` reads the optional deployment-local override. Legacy `ClcApplicationPaths.Resolve("clc-ssrs-web")` resolves the exact directory name independently of that file. Both return absolute paths including `ConfigurationDirectory` and `ConfigurationFilePath` without reading operational settings, verifying permissions or creating directories. After startup use `builder.GetClcApplicationPaths()` to reuse the committed selection.

Applications can explicitly opt in with the early `TryHandle` call shown above. On `true`, return its exit code immediately, including failures. Do not put this call after logger initialization or `WebApplication.CreateBuilder`; `AddClcConfiguration` does not automatically handle commands or terminate the process.

Run a trusted, complete published application on the target machine:

```text
dotnet "<publish directory>/MyApplication.dll" --clc-appdata-directory
```

The exact, case-sensitive standalone flag prints only the absolute application data directory plus a newline on stdout and exits successfully. It reads only the optional application-local identity file and works from any current directory before operational configuration is provisioned. Discovery does not start the host, read the operational file, initialize logging, or create directories. Extra arguments, duplicate flags, or `=value` / `:value` forms produce a fixed stderr message and exit code `2`; an unreadable or invalid identity file or path resolution failure produces a redacted stderr diagnostic and exit code `1`. Other arguments are untouched and return `false` so the app can continue normally. The library never calls `Environment.Exit`.

Redirected discovery stdout uses UTF-8 without a BOM, including on Windows with an OEM console code page. An interactive console or explicitly supplied `TextWriter` uses its own encoding. If that encoding cannot represent the complete path or the stdout pipe is disconnected, discovery writes a redacted diagnostic to stderr and returns `1`.

PowerShell 7 and Windows PowerShell 5.1 can capture a native command with the following scoped UTF-8 decoder. Applications using `ProcessStartInfo` can instead set `StandardOutputEncoding` to UTF-8 before starting the process.

```powershell
$previousEncoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $appDataDirectory = & dotnet $applicationDll --clc-appdata-directory
    if ($LASTEXITCODE -ne 0) { throw 'Application data directory discovery failed.' }
} finally {
    [Console]::OutputEncoding = $previousEncoding
}
$configurationPath = Join-Path $appDataDirectory 'Config/application.json'
```

Use a known command-capable application version, not an older binary that may ignore an unsupported flag. Invocation requires that published app's compatible runtime (unless self-contained) and reports the invoked binary's convention on the current OS, not another running deployment's state. It can run separately while IIS hosts the app; no service identity, configuration secrets, or running web server are required for discovery.

## Provider behavior

Each startup initialization reads the selected ProgramData `application.json` once. The resulting in-memory snapshot preserves .NET JSON lookup and binding semantics, including case-insensitive keys, arrays, empty objects, and explicit nulls. It replaces ambient providers such as `appsettings*.json`, environment variables, and command-line arguments. The snapshot includes the builder's original defaults for four hosting listener controls.

- `urls`
- `http_ports`
- `https_ports`
- `PreferHostingUrls`

The first successful replacement captures these defaults for that configuration builder. On every subsequent file or in-memory test replacement, an omitted listener key falls back to its original value, or is absent if the host supplied none. An explicit null or empty value in the new settings overrides a default.

Run the first initialization early, before subscribing to reloads or registering services that read configuration. When the host has ambient sources, .NET can notify subscribers once while those sources are being cleared and again when the initial snapshot is installed.

Each subsequent initialization replaces the complete snapshot and sends one host configuration reload notification. Subscribers can read the new values, listener settings, and recorded paths in that callback. If a subscriber throws, the exception propagates and the committed values and paths remain active. Remove any extra configuration sources added since setup before repeating initialization. Use these methods sequentially during startup. File changes take effect on restart.

Keep application settings, including `AllowedHosts` and any `Kestrel` endpoint settings the application needs, in the external file or configure them directly in code. The library does not add middleware, bind options, or validate application-specific rules.

For example, an application can keep its host and domain options together in the one file:

```json
{
  "AllowedHosts": "portal.example.org",
  "MyOptions": {
    "Enabled": true
  }
}
```

The JSON root must be an object. Duplicate property names are rejected case-insensitively at every object depth, and property names containing `:` are rejected because they collide with configuration key paths. JSON comments and trailing commas are accepted. UTF-8 is supported with or without a BOM; UTF-16 and UTF-32 are supported with their BOMs. Invalid text encoding, malformed JSON, and files over 4 MiB stop startup.

## Failure behavior

Startup fails immediately if the OS common application data directory is unavailable or the required file cannot be loaded. File validation failures use `ClcConfigurationException`, which derives from `InvalidOperationException` for existing handlers. Its `Reason` distinguishes missing and unreadable files, invalid encoding, malformed JSON, invalid root shape, duplicate keys, ambiguous keys, size and depth limits, and invalid framework log levels. Diagnostics include the normalized file path and safe numeric parser location when available; they omit configuration values, JSON property paths and names, document excerpts, parser messages, and inner exceptions. The file is never rewritten.

## Hostless deployment validation

`ClcConfigurationReader` exposes the same parser and file validation without constructing a web host:

```csharp
using Clc.Configuration;
using Microsoft.Extensions.Configuration;

try
{
    // Pass the absolute path selected by the existing deployment workflow.
    var configuration = ClcConfigurationReader.LoadFromFile("clc-ssrs-web", configurationPath);
    var database = configuration.GetSection("Database").Get<DatabaseOptions>()
        ?? throw new InvalidOperationException("Database settings are required.");

    ValidateDatabaseForThisApplication(database);
    return CreateDeploymentSuccessResponse();
}
catch (ClcConfigurationException error)
{
    return CreateDeploymentFailureResponse(error.Reason, error.Message);
}
```

Inside the application, `ClcConfigurationReader.Load(ClcApplication.Standard("ssrs-web"))` uses the same deployment-local override and standard path as startup. It reads one snapshot without bootstrap. Legacy `Load("clc-ssrs-web")` reads the exact legacy directory and ignores overrides.

A separate validation tool has its own deployment directory. Run the target application's discovery command and use `LoadFromFile` with the selected absolute file path as shown above. That explicit parser API validates the supplied directory name and reads the specified file without resolving a layout or consulting the tool's `appsettings.json`. The caller selects a trusted path. The example's options, validation and response methods belong to the application.

This operation does not construct a web host, start listeners or background services, initialize logging, generate keys, or modify files. It checks the file under the caller's identity. A successful check does not prove that the IIS identity can read or decrypt every value, or that external services are available. Normal startup still reads and validates the conventional file under the actual runtime identity.

CLC.Deployment remains responsible for orchestrating deployment validation; this reader is only the shared file-loading and validation API.

## Consumer testing helpers

`Clc.Configuration.Testing` provides opt-in in-memory replacement and disposable JSON fixtures. Both use isolated state and preserve the normal listener-setting precedence. Ordinary parser and application tests can stay in the system temporary directory without writing to ProgramData:

```csharp
using Clc.Configuration;
using Clc.Configuration.Testing;

using var fixture = ClcConfigurationTesting.CreateJsonFile("""
    { "MyOptions": { "Enabled": true } }
    """);
var configuration = ClcConfigurationReader.LoadFromFile("clc-ssrs-web", fixture.FilePath);
```

Disposing the fixture removes its temporary directory. If an open file prevents deletion, close it and call `Dispose()` again. Concurrent and repeated disposal calls are safe.

For a consumer app with shared startup composition, override the factory's host builder. Use the app's real executable entry point as `TEntryPoint`; the factory supplies its own host builder and does not invoke production `Program`:

```csharp
using Clc.Configuration;
using Clc.Configuration.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

public sealed class PortalFactory : WebApplicationFactory<Program>
{
    protected override IHostBuilder CreateHostBuilder() =>
        Host.CreateDefaultBuilder()
            .ConfigureWebHostDefaults(web => web.UseStartup<PortalStartup>());

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddClcConfigurationForTesting(new Dictionary<string, string?>
            {
                ["MyOptions:Enabled"] = "true",
                ["MyOptions:Endpoint"] = "https://example.test"
            }));
    }
}
```

`Program` is the actual entry point in the consumer executable, and `PortalStartup` is the same application composition used by production. Keep `AddClcConfiguration` in production `Program` before building the app; the test factory uses `PortalStartup` directly, so it does not call production `Program` or read the conventional operational file. If the app uses top-level statements, expose its generated entry point with `public partial class Program { }`. Add `Microsoft.AspNetCore.Mvc.Testing` to the consumer test project.

## Publish guard

The NuGet package includes a **default-enabled** MSBuild publish guard, imported transitively. It checks ordinary publish items, files shipped beside a single-file executable, static web assets from the app and its references, and files staged by Web publish profiles. For a single-file publish, it checks the inputs both before and after pre-bundle processing.

A source or destination filename of `application.json` at any depth fails publication with `CLC_CONFIG001` before the SDK copies or bundles that file. Matching is case-insensitive and culture-invariant. It accounts for filename normalization by Windows and Web folder publish profiles. Ordinary builds are unaffected.

Exclude operational files in the consuming project, for example:

```xml
<ItemGroup>
  <Content Update="application.json" CopyToPublishDirectory="Never" />
</ItemGroup>
```

Use the item's actual path and item type (`None` instead of `Content` when appropriate). Ordinary `appsettings.json` files and intentionally publishable examples such as `application.Example.json` and `Config/example.json` remain allowed. They must not contain deployment credentials.

A project with a deliberate exception can explicitly opt out:

```xml
<PropertyGroup>
  <ClcConfigurationValidatePublish>false</ClcConfigurationValidatePublish>
</PropertyGroup>
```

Only `false` disables the guard. It checks filenames in the standard SDK publish pipeline. Contents, secrets under other names, and custom copy or deployment steps are outside its scope. Use a clean publish destination to avoid shipping stale files from earlier publishes.

## Side-by-side deployment acceptance

The deployment process must **preserve or stamp the deployment-local `appsettings.json` on every deployment**, before discovery, validation, or startup. Replacing the preview file with ordinary publish output can silently reselect the code-defined default. Clc.Configuration leaves stamping and preservation to deployment tooling.

1. On a test machine, publish one command-capable application with a known default, such as `ClcApplication.Standard("clc-api")`. Copy the same output into two separate deployment directories. Set both hosts to Production.
2. Leave the first deployment on its default. Stamp the preview deployment with the JSON above. From a third directory, run `dotnet "<absolute path to each application DLL>" --clc-appdata-directory` for each folder deployment, or pass the same flag directly to each single-file executable. Verify the reported paths end in `clc-apps/clc-api` and `clc-apps/clc-api-preview`.
3. Under each reported directory, provision `Config/application.json` with its own harmless `DeploymentProbe` value and grant the runtime identity read access. Start each app and inspect `builder.Configuration["DeploymentProbe"]` and `builder.GetClcApplicationPaths().ApplicationDataDirectory` after initialization. Each value should identify its deployment and each path should match discovery.
4. Redeploy the original output to both directories, preserving or reapplying the preview stamp. Repeat discovery and restart both applications. Verify the same paths and probe values.

## Build and test

The suite covers path resolution, provider authority, listener defaults, configuration parsing and snapshots, isolated host startup, and the packaged public APIs. On Windows and Linux, it compiles and publishes the checked-in Web and Worker entry points against a locally packed NuGet package and runs their discovery commands. Temporary consumer projects use the repository's `global.json`, isolated NuGet caches, and source mapping for the local package. The Worker test runs with only Microsoft.NETCore.App installed in its isolated runtime.

Separate deployment fixtures exercise malformed discovery commands, side-by-side deployment identity, hostless reads, isolated startup, and ordinary and single-file publish guards. The tests use temporary configuration files and leave machine application data untouched. The version-handoff script checks the local fallback, explicit matching properties, the CI version, and the expected mismatch failure. Each case builds the library and tests in its own temporary SDK artifacts directory. Nested no-build packs read from that case’s build and intermediate directories. Cleanup preserves ordinary Release outputs for subsequent no-build tests and packing. For successful cases the script checks package metadata, the restored version, and the installed assembly payload without publishing or starting consumer apps.

```bash
dotnet restore Clc.Configuration.slnx --locked-mode
dotnet build Clc.Configuration.slnx --configuration Release --no-restore
dotnet test Clc.Configuration.slnx --configuration Release --no-build --no-restore
bash scripts/test_package_consumer_versions.sh
```

For a focused .NET 11 compatibility run, set `CLC_TEST_DOTNET11` to the full path of an isolated .NET 11 SDK's `dotnet` executable. After the .NET 10 Release build above, run the built tests directly with VSTest so the fixtures can select their own SDK.

```sh
dotnet vstest tests/Clc.Configuration.Tests/bin/Release/net10.0/Clc.Configuration.Tests.dll /TestCaseFilter:FullyQualifiedName~PublishedProcessesUseDeploymentLocalIdentity
```

## License and NuGet package

This library is licensed under MIT. The repository's `LICENSE` file identifies Central Library Consortium as the copyright holder, and the package includes that file, the README, MIT license metadata, and the `clcdpc/clc-configuration` Git repository link.

Before the first release, verify availability of the `Clc.Configuration` ID and the `Clc.` prefix policy in the CLC NuGet organization account.

## NuGet trusted publishing setup

The release workflow follows the CLC `rest-client` pattern. Its trusted-publishing login identity is the NuGet username `mfields`; the package owner is the `clcdpc` NuGet organization. Those values serve different roles. The package author metadata is `Central Library Consortium` and does not grant ownership.

Before publishing the first package:

1. In the `clcdpc` NuGet organization account, confirm the `Clc.Configuration` ID and `Clc.` prefix are available and that the package will be owned by `clcdpc`. The existing `Clc.Rest.Client` package is owned by `clcdpc`; verify the new package's owner list after its first upload as well.
2. Add a NuGet.org trusted-publishing policy owned by the `clcdpc` organization for GitHub Actions. Set repository owner `clcdpc`, repository `clc-configuration`, workflow file `build-test-publish.yaml`, environment `nuget-production`, and scope the policy to `Clc.Configuration` where package scopes are available. Use the existing CLC login identity `mfields` in the workflow. No long-lived NuGet API key or GitHub secret is required.
3. In GitHub repository settings, create the `nuget-production` environment. Restrict deployments to tags beginning with `v` and add any required reviewer protection for the CLC release process. The workflow grants `id-token: write` only to this publish job.

The NuGet policy and GitHub environment above are setup requirements for this repository; they have not been created or verified here. For current policy steps, see [NuGet.org Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing).

## Releasing from a version tag

The Git tag is the source of both the assembly version and NuGet package version. Use `v<major>.<minor>.<patch>` for a stable release and optionally add a SemVer prerelease suffix such as `-beta.2`. For example, `v1.2.3-beta.2` produces package version `1.2.3-beta.2`. The workflow validates each `v` tag before restore and build; malformed tags fail with an error.

```text
git tag <release-tag>
git push origin <release-tag>
```

No GitHub Release object is needed. The tag starts Windows and Linux build/test checks, package validation, and artifact upload. Untagged pull request and `master` builds use `0.0.0-ci.<run number>.<attempt>`; local builds use `0.0.0-local` unless a version is supplied. The package-version test verifies that the consumer restores the same resolved version into its isolated package cache. Before writing the SHA-256 sidecar, the validator checks the package metadata and reads the managed assembly identity and informational version from `lib/net10.0/Clc.Configuration.dll`. It accepts the expected version with the optional SDK suffix matching the package’s source commit. After checks pass, a separate publish job downloads the package and SHA-256 sidecar, verifies the checksum and tag, enters `nuget-production`, and obtains a short-lived key through NuGet trusted publishing. Pull requests and ordinary branch pushes cannot publish.

Published package versions are immutable. A duplicate-version conflict fails the publish step and requires operator investigation. If an earlier upload may have succeeded, verify the existing package before deciding how to proceed.

## Migrating an existing application

**The package never migrates existing application data automatically.**

1. Record each deployment's current root and override. Back up configuration, Data Protection keys and logs. Stop writers for the cutover and retain the original data for rollback.
2. Upgrade the package and pass the same `ClcApplication` to discovery and startup. For example, explicitly map the old directory `clc-ssrs-web` to `ClcApplication.Standard("ssrs-web")`. Keep `clc-api` as `ClcApplication.Standard("clc-api")`. Review local and preview overrides.
3. Run the new binary with `--clc-appdata-directory` before startup. Provision the reported root and permissions. Securely copy the authoritative `Config/application.json`, preserve the complete key ring and its protection settings, and retain or archive logs according to policy. Keep the Data Protection application discriminator stable for existing protected data. Point application-owned key storage and logging at the effective paths.
4. Verify file access under the service identity, configuration validation, key continuity and log destinations. Start the migrated version and confirm its registered paths match discovery.

For managed IIS installations, coordinate the consumer upgrade with a published Clc.Deployment toolkit that independently resolves the same canonical root. Application overrides never redirect elevated toolkit operations. Provision any effective override separately. Keep compatible pins until cutover, including for existing nested installations that need a separate migration plan. Never rename or adopt an unrelated `CLC` directory. Use the target binary's discovery result for mixed-version fleets.
