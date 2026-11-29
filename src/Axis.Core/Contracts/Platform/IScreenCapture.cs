namespace Axis.Core.Contracts.Platform;

public sealed record ScreenRegion(int X, int Y, int Width, int Height);

public sealed record ScreenCaptureResult(
    byte[] ImageBytes,
    string MediaType,
    int Width,
    int Height,
    DateTimeOffset CapturedUtc);

public interface IScreenCapture : IPlatformCapability
{
    Task<ScreenCaptureResult> CaptureScreenAsync(ScreenRegion? region, CancellationToken cancellationToken);
}
