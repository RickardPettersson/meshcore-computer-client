using MeshCore.Client;
using MeshCore.Client.Discovery;
using MeshCore.Client.Transport;
using MeshCore.Simulator;
using Microsoft.Extensions.Logging;

namespace MeshCore.Bridge;

/// <summary>Opens the radio connection named by <c>Bridge:Radio:Connection</c>: WiFi/TCP, USB (named or found) or the simulator.</summary>
public class RadioConnector(BridgeOptions options, ILoggerFactory loggerFactory)
{
    /// <summary>How the radio is reached, for the logs and the hello message.</summary>
    public virtual string Description => options.IsAutoDetect ? "USB (auto-detect)" : Endpoint().ToString();

    /// <summary>A new transport, opened. Throws when the radio can't be reached.</summary>
    public virtual async Task<ITransport> OpenAsync(CancellationToken cancellationToken)
    {
        ITransport transport;
        if (options.IsAutoDetect)
        {
            // Find the port with a full handshake, then hand the API a fresh connection on it.
            var candidates = CompanionLocator.Candidates(SerialPortDiscovery.GetPorts());
            var found = await new CompanionLocator(new MeshCoreClientOptions { AppName = "MeshCore.Bridge" }, loggerFactory)
                .FindAsync(candidates, cancellationToken) ?? throw new IOException("No companion radio found on USB.");
            await found.Client.DisposeAsync();
            transport = new SerialEndpoint(found.Port.PortName).CreateTransport(loggerFactory);
        }
        else
        {
            transport = Endpoint().CreateTransport(loggerFactory);
        }

        try
        {
            await transport.OpenAsync(cancellationToken);
            return transport;
        }
        catch
        {
            await transport.DisposeAsync();
            throw;
        }
    }

    private MeshCoreEndpoint Endpoint() => options.IsSimulator
        ? new SimulatorEndpoint(options.Radio.SimulatorMessageInterval)
        : MeshCoreEndpoint.Parse(options.Radio.Connection);
}
