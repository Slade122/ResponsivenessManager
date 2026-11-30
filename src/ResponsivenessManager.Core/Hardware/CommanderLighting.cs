namespace ResponsivenessManager.Core.Hardware;

public interface ICommanderLighting : IAsyncDisposable
{
    string Firmware { get; }
    bool Active { get; }
    Task ApplyAsync(LedEffect effect, byte red, byte green, byte blue, int brightness);
    Task KeepAliveAsync();
}

public sealed record CommanderLightingRequest(string DeviceId, LedEffect Effect = LedEffect.Static,
    byte Red = 0, byte Green = 0, byte Blue = 0, int Brightness = 100);
public sealed record CommanderLightingStatus(string Firmware, bool Active);
