using Microsoft.Extensions.Hosting;

namespace Clc.Configuration;

/// <summary>Loads application configuration from the CLC ProgramData convention.</summary>
/// <remarks>Startup and bootstrap resolve the optional nested ClcConfiguration.ApplicationDirectoryName
/// from deployment-local appsettings.json before accessing the operational configuration.
/// Single-file deployments use the directory containing the deployed executable, regardless of invocation spelling, working directory, or bundle extraction.
/// Each replacement applies the snapshot over the builder's original hosting listener defaults
/// and preserves .NET JSON configuration lookup and binding semantics.
/// Initialize sequentially during startup, before subscribing to changes. Clearing ambient sources
/// during first setup can notify before the initial snapshot is available. Later initializations replace
/// the complete snapshot and notify once, with the corresponding paths available in the callback.
/// Validation failures and bootstrap creation preserve prior state. A subscriber exception propagates
/// with the replacement committed. Remove extra sources added after setup before initializing again.</remarks>
public static class ClcConfigurationBuilderExtensions
{
    /// <summary>Returns the application paths recorded with the latest committed file snapshot on this builder.</summary>
    /// <param name="builder">The configured application host builder.</param>
    /// <returns>The paths associated with that snapshot, including when a reload subscriber threw.</returns>
    /// <remarks>Does not load configuration or access the filesystem.</remarks>
    /// <exception cref="ArgumentNullException">The builder is null.</exception>
    /// <exception cref="InvalidOperationException">Configuration has not successfully initialized this builder.</exception>
    public static ClcApplicationPaths GetClcApplicationPaths(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.Properties.TryGetValue(typeof(ClcApplicationPaths), out var value) &&
            value is ClcApplicationPaths paths)
        {
            return paths;
        }

        throw new InvalidOperationException(
            "CLC configuration has not successfully initialized this builder. " +
            "Call AddClcConfiguration or AddClcConfigurationWithBootstrap with the application identity or application directory name before retrieving application paths.");
    }

    /// <summary>Loads the standard application's authoritative deployment-specific configuration snapshot.</summary>
    public static TBuilder AddClcConfiguration<TBuilder>(
        this TBuilder builder, ClcApplication application) where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddClcConfiguration(builder, ClcApplicationPaths.Resolve(application));
        return builder;
    }

    /// <summary>Loads the standard application's configuration, checking for REPLACE_ME. Seeds only a missing file and stops for review.</summary>
    /// <remarks>The example path defaults to config/example.json relative to the host content root.</remarks>
    public static TBuilder AddClcConfigurationWithBootstrap<TBuilder>(
        this TBuilder builder, ClcApplication application, string? exampleConfigurationPath = null)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddClcConfigurationWithBootstrap(builder, ClcApplicationPaths.Resolve(application), exampleConfigurationPath);
        return builder;
    }

    /// <summary>
    /// Reads and validates the operational configuration, including a check for REPLACE_ME.
    /// Only a genuinely missing file triggers publication of a completed template copy without overwriting.
    /// A newly created file always throws ConfigurationCreated so it can be reviewed before startup.
    /// </summary>
    /// <typeparam name="TBuilder">The concrete application builder type.</typeparam>
    /// <param name="builder">The web or Generic Host application builder.</param>
    /// <param name="applicationDirectoryName">The application's default portable directory name beneath OS CommonApplicationData.</param>
    /// <param name="exampleConfigurationPath">An absolute path or a path relative to ContentRootPath; defaults to config/example.json.</param>
    /// <returns>The same builder, with the external configuration loaded.</returns>
    public static TBuilder AddClcConfigurationWithBootstrap<TBuilder>(
        this TBuilder builder,
        string applicationDirectoryName,
        string? exampleConfigurationPath = null) where TBuilder : IHostApplicationBuilder
    {
        AddClcConfigurationWithBootstrap((IHostApplicationBuilder)builder, applicationDirectoryName, exampleConfigurationPath);
        return builder;
    }

    /// <summary>
    /// Checks operational configuration for REPLACE_ME and reports unreadable or invalid files directly.
    /// Copies the template only when the operational file is genuinely missing and never overwrites an existing file.
    /// A new file must be reviewed before restarting.
    /// </summary>
    /// <param name="builder">The application host builder, before services read configuration.</param>
    /// <param name="applicationDirectoryName">The application's default portable directory name beneath OS CommonApplicationData.</param>
    /// <param name="exampleConfigurationPath">An absolute path or a path relative to ContentRootPath; defaults to config/example.json.</param>
    /// <returns>The same builder, with the external configuration loaded.</returns>
    public static IHostApplicationBuilder AddClcConfigurationWithBootstrap(
        this IHostApplicationBuilder builder,
        string applicationDirectoryName,
        string? exampleConfigurationPath = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var paths = ApplicationDirectoryResolver.Resolve(applicationDirectoryName);
        return AddClcConfigurationWithBootstrap(builder, paths, exampleConfigurationPath);
    }

    /// <summary>
    /// Replaces the builder's application configuration providers with the application's
    /// deployment-specific ProgramData <c>application.json</c> snapshot.
    /// </summary>
    /// <typeparam name="TBuilder">The concrete application builder type.</typeparam>
    /// <param name="builder">The web or Generic Host application builder.</param>
    /// <param name="applicationDirectoryName">The application's default portable directory name beneath OS CommonApplicationData.</param>
    /// <returns>The same builder, with the external configuration loaded.</returns>
    public static TBuilder AddClcConfiguration<TBuilder>(
        this TBuilder builder,
        string applicationDirectoryName) where TBuilder : IHostApplicationBuilder
    {
        AddClcConfiguration((IHostApplicationBuilder)builder, applicationDirectoryName);
        return builder;
    }

    /// <summary>
    /// Replaces a Generic Host or worker builder's application configuration providers with
    /// the same authoritative startup snapshot used by the web integration.
    /// </summary>
    /// <param name="builder">The application host builder, before services read configuration.</param>
    /// <param name="applicationDirectoryName">The application's default portable directory name beneath OS CommonApplicationData.</param>
    /// <returns>The same builder, with the external configuration loaded.</returns>
    public static IHostApplicationBuilder AddClcConfiguration(
        this IHostApplicationBuilder builder,
        string applicationDirectoryName)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var paths = ApplicationDirectoryResolver.Resolve(applicationDirectoryName);
        return AddClcConfiguration(builder, paths);
    }

    // Shared initialization paths let tests use resolved temporary paths without a public root override.
    internal static IHostApplicationBuilder AddClcConfiguration(
        IHostApplicationBuilder builder,
        ClcApplicationPaths paths)
    {
        paths.CheckConfigurationPath();
        ExternalConfigurationLoader.AddFromFile(builder, paths.ApplicationDirectoryName, paths.ConfigurationFilePath,
            () => builder.Properties[typeof(ClcApplicationPaths)] = paths);
        return builder;
    }

    internal static IHostApplicationBuilder AddClcConfigurationWithBootstrap(
        IHostApplicationBuilder builder,
        ClcApplicationPaths paths,
        string? exampleConfigurationPath)
    {
        ConfigurationBootstrap.AddFromFile(builder, paths,
            exampleConfigurationPath, () => builder.Properties[typeof(ClcApplicationPaths)] = paths);
        return builder;
    }
}
