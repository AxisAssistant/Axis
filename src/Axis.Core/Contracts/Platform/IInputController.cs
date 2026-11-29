namespace Axis.Core.Contracts.Platform;

public enum MouseButton
{
    Left,
    Right,
    Middle
}

[Flags]
public enum KeyModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
    Meta = 8
}

public interface IInputController : IPlatformCapability
{
    Task MovePointerAsync(int x, int y, CancellationToken cancellationToken);
    Task ClickAsync(int x, int y, MouseButton button, CancellationToken cancellationToken);
    Task TypeTextAsync(string text, CancellationToken cancellationToken);
    Task PressKeyAsync(string key, KeyModifiers modifiers, CancellationToken cancellationToken);
}
