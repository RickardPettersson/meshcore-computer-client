using System.Runtime.InteropServices;
using MeshCore.Client.Discovery;
using MeshCore.Link;
using MeshCore.Protocol;
using MeshCore.Simulator;

namespace MeshCore.Bridge;

/// <summary>
/// <c>MeshCore.Bridge --self-check</c>: checks what a published bridge build depends on (listing serial ports, the link
/// codec, the simulator answering), without settings or a network. Used by the release build and the install tests.
/// </summary>
public static class BridgeSelfCheck
{
    public const string Argument = "--self-check";

    public static async Task<int> RunAsync(TextWriter output)
    {
        output.WriteLine($"MeshCore.Bridge {BridgeVersion.Current} on {RuntimeInformation.RuntimeIdentifier} ({RuntimeInformation.OSDescription})");
        var ok = Check(output, "Serial ports", () => $"{SerialPortDiscovery.GetPorts().Count} found");
        ok &= Check(output, "Link messages", () =>
        {
            var bytes = LinkCodec.Encode(new FrameMessage(new byte[] { 1, 2, 3 }, DateTimeOffset.UtcNow));
            return LinkCodec.TryDecode(bytes, out _, out _, out var detail) ? $"version {LinkCodec.Version}" : throw new InvalidOperationException(detail);
        });
        ok &= await CheckAsync(output, "Simulator", async () =>
        {
            await using var sim = new SimulatorEndpoint(TimeSpan.FromHours(1)).CreateTransport();
            await sim.OpenAsync();
            await sim.SendAsync(new byte[] { (byte)CommandCode.DeviceQuery, 3 });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var reply = await sim.Frames.ReadAsync(timeout.Token);
            return $"answered ({reply.Length} bytes)";
        });
        output.WriteLine(ok ? "Self-check passed." : "Self-check FAILED.");
        return ok ? 0 : 1;
    }

    private static bool Check(TextWriter output, string name, Func<string> check) =>
        CheckAsync(output, name, () => Task.FromResult(check())).GetAwaiter().GetResult();

    private static async Task<bool> CheckAsync(TextWriter output, string name, Func<Task<string>> check)
    {
        try
        {
            output.WriteLine($"  {name}: {await check()}");
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            output.WriteLine($"  {name}: FAILED: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
