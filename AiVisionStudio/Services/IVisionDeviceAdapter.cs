namespace AiVisionStudio.Services;

/// <summary>Vendor adapters reference this interface and call their official SDK. No vendor kernel is assumed.</summary>
public interface IVisionDeviceAdapter : IDisposable
{
    Task<string> TestAsync(DeviceProfile profile, CancellationToken cancellationToken);
    Task<DeviceFrame> AcquireAsync(DeviceProfile profile, CancellationToken cancellationToken);
}

