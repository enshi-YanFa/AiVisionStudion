namespace AiVisionStudio.Services;

public sealed partial class DeviceRuntime
{
    private readonly Dictionary<string, ModbusTcpClientSession> _modbusClients = new();

    // Read-only status for the device editor. Checking status must never connect or send a PDU.
    internal string GetModbusClientEndpoint(DeviceProfile profile)
    {
        lock (_gate)
            return _modbusClients.TryGetValue(profile.Id, out var session) && session.Matches(profile.Host, profile.Port)
                ? session.GetLocalEndpoint()
                : null;
    }

    internal ModbusTcpClientSession GetModbusClient(DeviceProfile profile)
    {
        lock (_gate)
        {
            if (_modbusClients.TryGetValue(profile.Id, out var session) && session.Matches(profile.Host, profile.Port))
                return session;
            StopModbusClient(profile.Id);
            session = new ModbusTcpClientSession(profile.Host, profile.Port);
            _modbusClients.Add(profile.Id, session);
            return session;
        }
    }

    // Stop and Dispose hold the same project session lock as GetModbusClient.
    private void StopModbusClient(string id)
    {
        if (_modbusClients.Remove(id, out var session))
        {
            StopPolledHeartbeat(id);
            session.Dispose();
        }
    }

    // Station, register address and timeout are request parameters. Only the endpoint
    // and device identity determine whether an existing TCP connection still applies.
    private void RetainConfiguredModbusClients(IReadOnlyList<DeviceProfile> profiles)
    {
        foreach (var (id, session) in _modbusClients.ToArray())
        {
            if (!profiles.Any(p => p.Id == id && p.Enabled && p.Protocol == "Modbus TCP" && session.Matches(p.Host, p.Port)))
                StopModbusClient(id);
        }
    }
}
