using Microsoft.Extensions.Configuration;

namespace MeshCore.Hosting;

/// <summary>
/// Container mode (KUBERNETES-PLAN K-03), <c>MeshCore:Container = true</c>, set by the container images
/// (<c>MeshCore__Container=true</c>). The program then logs only to the console, writes no settings file and no log file,
/// takes passwords as they are from the environment (Kubernetes Secrets), and listens on the pod's network on port 8080
/// with plain HTTP: the cluster's ingress has the certificate, and a NetworkPolicy decides who may connect.
/// </summary>
public static class ContainerMode
{
    public const string Key = "MeshCore:Container";

    /// <summary>The port both programs listen on inside the pod.</summary>
    public const int Port = 8080;

    /// <summary>The API's port for the radio bridge inside the pod (the ingress sends <c>/bridge/v1/link</c> there).</summary>
    public const int BridgePort = 8083;

    public static bool IsOn(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return bool.TryParse(configuration[Key], out var on) && on;
    }

    /// <summary>
    /// Settings for container mode, placed right after the settings files: they replace what the files say (addresses on
    /// this computer, HTTPS on the LAN), and the environment can still change each one.
    /// </summary>
    public static void AddDefaults(IConfigurationBuilder configuration, IReadOnlyDictionary<string, string?> defaults)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(defaults);
        var lastFile = -1;
        for (var i = 0; i < configuration.Sources.Count; i++)
        {
            if (configuration.Sources[i] is FileConfigurationSource)
            {
                lastFile = i;
            }
        }
        configuration.Sources.Insert(lastFile + 1, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = defaults });
        if (configuration is IConfigurationRoot root)
        {
            root.Reload();
        }
    }
}
