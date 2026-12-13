using MeshCore.Protocol;

namespace MeshCore.Client.Transport;

/// <summary>A transport with a network link in front of the radio: its delay is added to every command's timeout.</summary>
public interface ITransportLatency
{
    /// <summary>The link's measured round trip (zero when not known yet).</summary>
    TimeSpan ExtraDelay { get; }
}

/// <summary>A transport where something in front of the radio may refuse a command (the radio bridge).</summary>
public interface ICommandRefusingTransport
{
    /// <summary>A command was refused and never reached the radio.</summary>
    event EventHandler<CommandRefusedEventArgs>? CommandRefused;
}

public sealed class CommandRefusedEventArgs(CommandCode command, string name) : EventArgs
{
    public CommandCode Command { get; } = command;

    /// <summary>The command's name, e.g. <c>FactoryReset</c>.</summary>
    public string Name { get; } = name;
}
