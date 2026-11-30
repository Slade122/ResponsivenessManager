using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Services;

internal sealed class CommanderLightingClient(FanControlClient client, string id, string firmware) : ICommanderLighting
{
    public string Firmware { get; } = firmware;
    public bool Active { get; private set; }

    public async Task ApplyAsync(LedEffect effect, byte red, byte green, byte blue, int brightness)
    {
        var state = await client.RequestAsync(new("LightingApply",
            Lighting: new(id, effect, red, green, blue, brightness)));
        Active = state.Lighting?.Active ?? throw new InvalidDataException("Missing Commander CORE lighting acknowledgement.");
    }

    public async Task KeepAliveAsync() =>
        await client.RequestAsync(new("LightingKeepAlive", Lighting: new(id)));

    public async ValueTask DisposeAsync()
    {
        if (!client.CanRestart) await client.RequestAsync(new("LightingRelease", Lighting: new(id)));
        Active = false;
    }
}
