using Axis.Core.Contracts.Platform;
using Axis.Core.Infrastructure.Platform;

namespace Axis.Platform.MacOS;

public sealed class MacOsPlatformAdapter : IPlatformAdapter
{
    private readonly NullPlatformAdapter pending = new("macOS", "This macOS backend is not implemented yet.");
    public string PlatformName => "macOS";
    public IInputController Input => pending.Input;
    public IScreenCapture ScreenCapture => pending.ScreenCapture;
    public IUiAutomation UiAutomation => pending.UiAutomation;
    public ICredentialStore Credentials => new MacOsCredentialStore();
    public IAutostart Autostart => pending.Autostart;
    public IFocusMonitor FocusMonitor => new MacOsFocusMonitor();
}
