using MeshCore.Simulator;

namespace MeshCore.Api.Tests;

/// <summary>B-01: the simulator is a plain library, so the radio bridge can run it without ASP.NET.</summary>
public class SimulatorLibraryTests
{
    [Fact]
    public void The_simulator_needs_only_the_client_and_the_protocol()
    {
        var references = typeof(SimulatedRadio).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(references, r => r.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
        Assert.DoesNotContain(references, r => r is "MeshCore.Api" or "MeshCore.Data" or "MeshCore.Contracts" or "MeshCore.Hosting");
        Assert.Contains("MeshCore.Client", references);
    }
}
