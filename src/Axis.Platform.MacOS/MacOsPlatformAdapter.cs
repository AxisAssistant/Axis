using Axis.Core.Contracts.Platform;
using Axis.Core.Infrastructure.Platform;

namespace Axis.Platform.MacOS;

public sealed class MacOsPlatformAdapter : IPlatformAdapter
{
    private readonly NullPlatformAdapter pending = new("macOS", "This macOS backend is not implemented yet.");
    public string PlatformName => "macOS";
    public IInputController Input { get; } = new MacOsInputController();
    public IScreenCapture ScreenCapture { get; } = new MacOsScreenCapture();
    public IUiAutomation UiAutomation { get; } = new MacOsUiAutomation();
    public ICredentialStore Credentials => new MacOsCredentialStore();
    public IAutostart Autostart => pending.Autostart;
    public IFocusMonitor FocusMonitor => new MacOsFocusMonitor();
}
