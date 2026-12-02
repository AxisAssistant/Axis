using Axis.Core.Contracts.Platform;
using Axis.Core.Infrastructure.Platform;

namespace Axis.Platform.MacOS;

/// <summary>macOS platform capabilities. Plugin processes use individually signed App Sandbox bundles.</summary>
public sealed class MacPlatformAdapter : IPlatformAdapter, IPluginProcessLauncherProvider
{
    private readonly NullPlatformAdapter _unimplemented = new("macOS", "The macOS desktop capabilities are not implemented yet.");

    public string PlatformName => "macOS";
    public IPluginProcessLauncher PluginProcessLauncher { get; } = new MacPluginProcessLauncher();
    public IInputController Input => _unimplemented.Input;
    public IScreenCapture ScreenCapture => _unimplemented.ScreenCapture;
    public IUiAutomation UiAutomation => _unimplemented.UiAutomation;
    public ICredentialStore Credentials => _unimplemented.Credentials;
    public IAutostart Autostart => _unimplemented.Autostart;
    public IFocusMonitor FocusMonitor => _unimplemented.FocusMonitor;

    public IReadOnlyList<IPlatformCapability> GetCapabilities() =>
        [Input, ScreenCapture, UiAutomation, Credentials, Autostart, FocusMonitor, (IPlatformCapability)PluginProcessLauncher];
}
