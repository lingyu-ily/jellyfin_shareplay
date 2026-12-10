namespace Jellyfin.Plugin.SharePlay.Configuration;

/// <summary>
/// Provides access to the active <see cref="PluginConfiguration"/>.
/// </summary>
public interface ISharePlayConfigurationProvider
{
    /// <summary>
    /// Gets the current plugin configuration.
    /// </summary>
    PluginConfiguration Current { get; }
}

/// <summary>
/// Default configuration provider backed by <see cref="Plugin.Instance"/>.
/// </summary>
public sealed class PluginConfigurationProvider : ISharePlayConfigurationProvider
{
    private static readonly PluginConfiguration DefaultConfiguration = new();

    /// <inheritdoc />
    public PluginConfiguration Current => Plugin.Instance?.Configuration ?? DefaultConfiguration;
}
