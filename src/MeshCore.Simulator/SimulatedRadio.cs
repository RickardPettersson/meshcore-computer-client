using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using MeshCore.Client.Transport;
using MeshCore.Protocol;
using MeshCore.Protocol.Models;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace MeshCore.Simulator;

/// <summary>
/// <c>MeshCore:Connection = "simulator"</c>: a pretend companion radio for demos and UI work without
/// hardware (and without transmitting anything). It speaks the real protocol, has a few contacts and
/// channels, receives a message now and then, ACKs direct messages, and sometimes replies.
/// Like a real radio it also pushes every packet it "hears" (<c>PUSH_CODE_LOG_RX_DATA</c>), so received messages arrive
/// with routes through its repeaters, for the route map.
/// </summary>
public sealed record SimulatorEndpoint(TimeSpan MessageInterval) : MeshCoreEndpoint
{
    public const string Name = "simulator";

    public override ITransport CreateTransport(ILoggerFactory? loggerFactory = null) => new SimulatedRadio(MessageInterval, TimeProvider.System);

    public override string ToString() => Name;
}

public sealed class SimulatedRadio(TimeSpan messageInterval, TimeProvider time) : ITransport
{
    /// <param name="HashByte">Replaces the key's first byte, to give two repeaters the same 1-byte path hash.</param>
    /// <param name="Position">Latitude and longitude in micro-degrees; (0, 0) means none. Default: a few km apart, by seed.</param>
    /// <param name="Signing">A real Ed25519 key, for a node whose adverts are signed (Valley); others have made-up keys.</param>
    private sealed record Node(string Name, byte Seed, AdvertType Type, byte? HashByte = null, (int Lat, int Lon)? Position = null,
        Ed25519PrivateKeyParameters? Signing = null)
    {
        public byte[] PublicKey
        {
            get
            {
                if (Signing is not null)
                {
                    return Signing.GeneratePublicKey().GetEncoded();
                }
                var key = Key(Seed);
                if (HashByte is { } first)
                {
                    key[0] = first;
                }
                return key;
            }
        }

        public (int Lat, int Lon) Location => Position ?? (59_300_000 + Seed * 1_000, 18_000_000 + Seed * 1_500); // around Stockholm
    }

    private static readonly Node Alice = new("Alice", 0x10, AdvertType.Chat);
    private static readonly Node Bob = new("Bob", 0x30, AdvertType.Chat);
    private static readonly Node Hilltop = new("Hilltop RPT", 0x50, AdvertType.Repeater);
    private static readonly Node Ridge = new("Ridge RPT", 0x60, AdvertType.Repeater, Position: (59_362_000, 17_948_000));
    private static readonly Node Harbour = new("Harbour RPT", 0x70, AdvertType.Repeater, HashByte: 0x50, Position: (59_306_000, 18_160_000)); // same 1-byte hash as Hilltop
    private static readonly Node Tower = new("Tower RPT", 0x90, AdvertType.Repeater, Position: (59_402_000, 18_020_000));
    private static readonly Node Island = new("Island RPT", 0xA0, AdvertType.Repeater, Position: (0, 0)); // shares no position

    /// <summary>A repeater that isn't a contact, so its hash resolves to nothing.</summary>
    private static readonly Node Stranger = new("(not a contact)", 0x3F, AdvertType.Repeater);

    /// <summary>
    /// A repeater that isn't a contact either, but advertises with a real signature, so the app learns its name and place
    /// from the overheard adverts (R-12). Its key starts with <c>b0</c>.
    /// </summary>
    private static readonly Node Valley = new("Valley RPT", 0xB0, AdvertType.Repeater, Position: (59_372_000, 17_985_000), Signing: SigningKeyStartingWith(0xB0));

    private static readonly Node[] Nodes = [Alice, Bob, Hilltop, Ridge, Harbour, Tower, Island];

    /// <summary>
    /// The copies of a flood each sender's messages reach us by, each a path in order (the repeater next to the sender
    /// first, the one we hear last). Bob's private messages come by a direct route instead, which arrives with an empty path.
    /// </summary>
    private static readonly Dictionary<byte, Node[][]> Routes = new()
    {
        [Alice.Seed] = [[Ridge, Hilltop], [Harbour], [Stranger, Tower]],
        [Bob.Seed] = [[Hilltop], [Tower, Island], [Valley, Tower]],
    };

    /// <summary>
    /// How our own channel messages come back: repeated by Tower, by Hilltop (which shares its 1-byte hash with Harbour),
    /// and by Ridge after Tower. Each path starts with the repeater next to us; the last one is the repeater we hear.
    /// </summary>
    private static readonly Node[][] OwnRepeats = [[Tower], [Hilltop], [Tower, Ridge]];

    /// <summary>A channel we don't have: its packets are heard but can't be read.</summary>
    private static readonly byte[] ForeignChannelSecret = Convert.FromHexString("d1ce5ec2e7d1ce5ec2e7d1ce5ec2e7d1");

    private static readonly string[] Chatter =
    [
        "Anyone on frequency tonight?", "Testing from the hill, 3 hops", "Good morning mesh!", "Battery at 80%, all good",
        "Heading out on the trail, will check in later", "Signal looks great here", "Who's running the new repeater?",
    ];

    private readonly Channel<byte[]> _toApp = Channel.CreateUnbounded<byte[]>();
    private readonly ConcurrentQueue<byte[]> _queue = new();
    private readonly ConcurrentDictionary<byte, (string Name, byte[] Secret)> _channels = new()
    {
        [0] = ("Public", Convert.FromHexString("8b3387e9c5cdea6ac9e5edbaa115cd72")),
        [1] = ("Simulator test", Enumerable.Repeat((byte)0x42, 16).ToArray()),
    };
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<byte, (string Name, byte Flags)> _contactEdits = new();
    private uint _ack = 0x1000;
    private int _tick;

    // The simulated node's own settings, changeable through the protocol like a real radio's.
    private string _name = "Simulator";
    private int _lat = 59_329_323, _lon = 18_068_581;
    private sbyte _txPower = 14;
    private uint _freqKhz = 869_618, _bwHz = 62_500;
    private byte _sf = 8, _cr = 5;
    private byte _manualAdd, _telemetryModes, _locPolicy, _multiAcks;
    private uint _rxDelay, _airtime = 1000;
    private readonly HashSet<byte> _adminLogins = [];
    private readonly HashSet<byte> _routeReset = []; // routes forgotten with Reset path; learned again when the node answers

    public string Description => SimulatorEndpoint.Name;

    public ChannelReader<byte[]> Frames => _toApp.Reader;

    public Task OpenAsync(CancellationToken cancellationToken = default)
    {
        _ = ChatterLoopAsync();
        return Task.CompletedTask;
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        var cmd = payload.Span;
        switch ((CommandCode)cmd[0])
        {
            case CommandCode.AppStart:
                Reply(Concat([5, (byte)AdvertType.Chat, unchecked((byte)_txPower), 22], Key(0x01), I32(_lat), I32(_lon),
                    [_multiAcks, _locPolicy, _telemetryModes, _manualAdd], U32(_freqKhz), U32(_bwHz), [_sf, _cr], Text(_name)));
                break;
            case CommandCode.SetAdvertName:
                _name = Encoding.UTF8.GetString(cmd[1..]).TrimEnd('\0');
                Reply([0]);
                break;
            case CommandCode.SetAdvertLatLon:
                _lat = BinaryPrimitives.ReadInt32LittleEndian(cmd[1..]);
                _lon = BinaryPrimitives.ReadInt32LittleEndian(cmd[5..]);
                Reply([0]);
                break;
            case CommandCode.SetRadioTxPower:
                var power = unchecked((sbyte)cmd[1]);
                if (power is < -9 or > 22)
                {
                    Reply([1, (byte)ErrorCode.IllegalArgument]);
                    break;
                }
                _txPower = power;
                Reply([0]);
                break;
            case CommandCode.SetRadioParams:
                (_freqKhz, _bwHz, _sf, _cr) = (BinaryPrimitives.ReadUInt32LittleEndian(cmd[1..]), BinaryPrimitives.ReadUInt32LittleEndian(cmd[5..]), cmd[9], cmd[10]);
                Reply([0]);
                break;
            case CommandCode.GetTuningParams:
                Reply(Concat([23], U32(_rxDelay), U32(_airtime)));
                break;
            case CommandCode.SetTuningParams:
                (_rxDelay, _airtime) = (BinaryPrimitives.ReadUInt32LittleEndian(cmd[1..]), BinaryPrimitives.ReadUInt32LittleEndian(cmd[5..]));
                Reply([0]);
                break;
            case CommandCode.SetOtherParams:
                _manualAdd = cmd[1];
                if (cmd.Length >= 5)
                {
                    (_telemetryModes, _locPolicy, _multiAcks) = (cmd[2], cmd[3], cmd[4]);
                }
                Reply([0]);
                break;
            case CommandCode.GetContactByKey or CommandCode.AddUpdateContact or CommandCode.ShareContact
                or CommandCode.SendLogin or CommandCode.SendStatusRequest or CommandCode.Logout:
                HandleContactCommand(cmd);
                break;
            case CommandCode.SendTelemetryRequest:
                var telemetryNode = NodeByKey(cmd.Slice(4, 32));
                Reply(Concat([6, 0], U32(Interlocked.Increment(ref _ack)), U32(4000)));
                // Bob is on the edge of range: about one request in three gets no answer (shows up in the battery history).
                if (telemetryNode is not null && !(telemetryNode.Seed == 0x30 && Random.Shared.Next(3) == 0))
                {
                    // LPP: ch1 voltage (0.01 V units, drifting over the day), ch1 temperature 21.5 °C (big-endian values)
                    var centivolts = (ushort)(SimulatedMillivolts(telemetryNode.Seed, 3950, 180) / 10);
                    var decidegrees = (short)SimulatedMillivolts((byte)(telemetryNode.Seed + 2), 180, 60); // 12–24 °C over the day
                    _ = PushLaterAsync(Concat([0x8B, 0], telemetryNode.PublicKey[..6],
                        [1, 116, (byte)(centivolts >> 8), (byte)centivolts, 1, 103, (byte)(decidegrees >> 8), (byte)decidegrees]));
                }
                break;
            case CommandCode.SendTracePath:
                var tag = cmd.Slice(1, 4).ToArray();
                var hops = cmd[10..].ToArray();
                Reply(Concat([6, 0], tag, U32(3000)));
                var snrs = hops.Select(_ => (byte)(sbyte)Random.Shared.Next(-20, 40)).ToArray();
                _ = PushLaterAsync(Concat([0x89, 0, (byte)hops.Length, cmd[9]], tag, cmd.Slice(5, 4).ToArray(), hops, snrs, [(byte)(sbyte)24]));
                break;
            case CommandCode.ExportContact:
                // A stand-in advert: type byte, key, timestamp, 64-byte signature, then the name.
                var exported = cmd.Length > 1 ? cmd.Slice(1, 32).ToArray() : Key(0x01);
                Reply(Concat([11, 0x11], exported, U32(Now), new byte[64], Text(cmd.Length > 1 ? "contact" : _name)));
                break;
            case CommandCode.ImportContact:
                Reply(cmd.Length > 99 ? [0] : [1, (byte)ErrorCode.IllegalArgument]);
                break;
            case CommandCode.ExportPrivateKey or CommandCode.ImportPrivateKey:
                Reply([15]); // RESP_CODE_DISABLED, like most release builds
                break;
            case CommandCode.DeviceQuery:
                Reply(Concat([13, 14, 175, 8], U32(0), Fixed("04 Nov 2026", 12), Fixed("Simulated radio", 40), Fixed("v1.18.0-sim", 20), [0, 0]));
                break;
            case CommandCode.GetContacts:
                Reply(Concat([2], U32((uint)Nodes.Length)));
                foreach (var n in Nodes)
                {
                    Reply(ContactFrame(3, n));
                }
                Reply(Concat([4], U32(Now)));
                break;
            case CommandCode.GetChannel:
                var idx = cmd[1];
                if (idx >= 8)
                {
                    Reply([1, (byte)ErrorCode.NotFound]);
                }
                else
                {
                    var (name, secret) = _channels.TryGetValue(idx, out var ch) ? ch : ("", new byte[16]);
                    Reply(Concat([18, idx], Fixed(name, 32), secret));
                }
                break;
            case CommandCode.SetChannel:
                var name2 = Encoding.UTF8.GetString(cmd.Slice(2, 32)).TrimEnd('\0');
                if (name2.Length == 0)
                {
                    _channels.TryRemove(cmd[1], out _);
                }
                else
                {
                    _channels[cmd[1]] = (name2, cmd.Slice(34, 16).ToArray());
                }
                Reply([0]);
                break;
            case CommandCode.SyncNextMessage:
                Reply(_queue.TryDequeue(out var next) ? next : [10]);
                break;
            case CommandCode.SendTextMessage:
                var recipient = cmd.Slice(7, 6).ToArray();
                var to = Nodes.FirstOrDefault(n => n.PublicKey.AsSpan(0, 6).SequenceEqual(recipient));
                var text = Encoding.UTF8.GetString(cmd[13..]);
                if (cmd[1] == (byte)TextType.CliData)
                {
                    Reply(Concat([6, 0], U32(0), U32(4000))); // CLI: no ACK, like the firmware
                    _ = CliReplyAsync(to, text);
                    break;
                }
                var ack = Interlocked.Increment(ref _ack);
                Reply(Concat([6, 0], U32(ack), U32(6000)));
                _ = DeliverAsync(ack, to, text);
                break;
            case CommandCode.GetBatteryAndStorage:
                Reply(Concat([12], U16((ushort)SimulatedMillivolts(0x01, 4050, 40)), U32(24), U32(3169)));
                break;
            case CommandCode.GetDeviceTime:
                Reply(Concat([9], U32(Now)));
                break;
            case CommandCode.ResetPath when NodeByKey(cmd.Slice(1, 32)) is { } resetNode:
                _routeReset.Add(resetNode.Seed);
                Reply([0]);
                break;
            case CommandCode.SendChannelTextMessage when cmd.Length > 7:
                Reply([0]);
                EchoOwnChannelMessage(cmd[2], BinaryPrimitives.ReadUInt32LittleEndian(cmd.Slice(3, 4)), Encoding.UTF8.GetString(cmd[7..]));
                break;
            case CommandCode.SendChannelTextMessage or CommandCode.SetDeviceTime or CommandCode.SendSelfAdvert
                or CommandCode.RemoveContact or CommandCode.ResetPath:
                Reply([0]);
                break;
            case CommandCode.Reboot:
                _toApp.Writer.TryComplete(new EndOfStreamException("simulator rebooted"));
                break;
            default:
                Reply([1, (byte)ErrorCode.UnsupportedCommand]);
                break;
        }
        return ValueTask.CompletedTask;
    }

    private void HandleContactCommand(ReadOnlySpan<byte> cmd)
    {
        var node = NodeByKey(cmd.Slice(1, 32));
        if (node is null)
        {
            Reply([1, (byte)ErrorCode.NotFound]);
            return;
        }

        switch ((CommandCode)cmd[0])
        {
            case CommandCode.GetContactByKey:
                Reply(ContactFrame(3, node));
                break;
            case CommandCode.AddUpdateContact:
                // [34] flags, [100..131] name: same layout as a contact frame.
                _contactEdits[node.Seed] = (Encoding.UTF8.GetString(cmd.Slice(100, 32)).TrimEnd('\0'), cmd[34]);
                Reply([0]);
                break;
            case CommandCode.ShareContact or CommandCode.Logout:
                Reply([0]);
                break;
            case CommandCode.SendLogin:
                var password = Encoding.UTF8.GetString(cmd[33..]);
                Reply(Concat([6, 0], node.PublicKey[..4], U32(3000)));
                // Any password gets admin; blank gets guest; "wrong" is refused.
                var login = password == "wrong"
                    ? Concat([0x86, 0], node.PublicKey[..6])
                    : Concat([0x85, password.Length > 0 ? (byte)1 : (byte)0], node.PublicKey[..6], U32(Now), [0, 1]);
                if (password.Length > 0 && password != "wrong")
                {
                    _adminLogins.Add(node.Seed);
                }
                if (password != "wrong" && _routeReset.Remove(node.Seed))
                {
                    // The login flooded and the answer brought a route back: the radio says so with PATH_UPDATED.
                    _ = PushLaterAsync(Concat([0x81], node.PublicKey));
                }
                _ = PushLaterAsync(login);
                break;
            case CommandCode.SendStatusRequest:
                Reply(Concat([6, 0], U32(Interlocked.Increment(ref _ack)), U32(3000)));
                _ = PushLaterAsync(Concat([0x87, 0], node.PublicKey[..6],
                    U16(4120), U16(0), U16(unchecked((ushort)-118)), U16(unchecked((ushort)-92)), U32(15_234), U32(8_120), U32(1_820), U32(372_000),
                    U32(5_000), U32(3_120), U32(11_000), U32(4_234), U16(2), U16(unchecked((ushort)(sbyte)26)), U16(17), U16(410), U32(9_000), U32(3)));
                break;
        }
    }

    /// <summary>A battery that rises and falls over the day (solar-ish), different per node, so the history graph has shape.</summary>
    private int SimulatedMillivolts(byte seed, int middle, int swing)
    {
        var hours = time.GetUtcNow().ToUnixTimeSeconds() / 3600.0;
        return (int)Math.Round(middle + swing * Math.Sin(hours / 24 * 2 * Math.PI + seed));
    }

    private async Task CliReplyAsync(Node? to, string command)
    {
        if (to is null)
        {
            return;
        }
        await Task.Delay(TimeSpan.FromMilliseconds(1200), time, _stop.Token);
        var reply = !_adminLogins.Contains(to.Seed) ? "Error: not logged in as admin"
            : command.Trim() switch
            {
                "ver" => "v1.18.0-sim (Build: 04-Nov-2026)",
                "clock" => $"{time.GetUtcNow():HH:mm} - {time.GetUtcNow():d/M/yyyy} UTC",
                "get name" => $"> {to.Name}",
                "neighbors" => "Alice:-6.5dB, Bob:3.25dB",
                _ => $"Unknown command: {command.Trim()}",
            };
        Enqueue(Concat([0x10, 0x28, 0, 0], to.PublicKey[..6], [0xFF, (byte)TextType.CliData], U32(Now), Text(reply)));
    }

    private async Task PushLaterAsync(byte[] frame)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(800), time, _stop.Token);
        Reply(frame);
    }

    private static Node? NodeByKey(ReadOnlySpan<byte> key)
    {
        foreach (var n in Nodes)
        {
            if (n.PublicKey.AsSpan().SequenceEqual(key))
            {
                return n;
            }
        }
        return null;
    }

    private byte[] ContactFrame(byte code, Node n)
    {
        var (name, flags) = _contactEdits.TryGetValue(n.Seed, out var e) ? e : (n.Name, (byte)0);
        // The repeater is a direct neighbour (0 hops), so it can be traced; the others flood.
        var pathLen = n.Type == AdvertType.Repeater && !_routeReset.Contains(n.Seed) ? (byte)0 : (byte)0xFF;
        return Concat([code], n.PublicKey, [(byte)n.Type, flags, pathLen], new byte[64],
            Fixed(name, 32), U32(Now), I32(n.Location.Lat), I32(n.Location.Lon), U32(Now));
    }

    private async Task DeliverAsync(uint ack, Node? to, string text)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(1500), time, _stop.Token);
        Reply(Concat([0x82], U32(ack), U32(1500)));
        if (to is { Type: AdvertType.Chat } && Random.Shared.Next(2) == 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), time, _stop.Token);
            ReceiveDirect(to, $"Got it: \"{(text.Length > 40 ? text[..40] + "…" : text)}\"");
        }
    }

    private async Task ChatterLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(messageInterval, time);
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                var from = Nodes[Random.Shared.Next(2)];
                var line = Chatter[_tick++ % Chatter.Length];
                if (_tick % 4 == 0)
                {
                    ReceiveDirect(from, line);
                }
                else
                {
                    ReceiveChannel(from, line);
                }
                if (_tick % 3 == 0)
                {
                    HearForeignChannel();
                }
                if (_tick % 3 == 1)
                {
                    HearValleyAdvert(forged: false);
                }
                if (_tick % 7 == 5)
                {
                    HearValleyAdvert(forged: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Enqueue(byte[] message)
    {
        _queue.Enqueue(message);
        Reply([0x83]); // PUSH_CODE_MSG_WAITING
    }

    /// <summary>
    /// A channel message from <paramref name="from"/> on channel 0, heard as several flood copies like a real radio hears
    /// it: the first copy is pushed (0x88), then the radio queues the message with that copy's path length and SNR,
    /// then the later copies arrive. Every fifth message uses 2-byte path hashes.
    /// </summary>
    private void ReceiveChannel(Node from, string line)
    {
        var text = $"{from.Name}: {line}";
        var hashSize = _tick % 5 == 0 ? 2 : 1;
        var sent = Now; // one timestamp for the packet and the message, as on a real radio
        byte[]? payload = _channels.TryGetValue(0, out var channel) ? GroupText.Encrypt(channel.Secret, DateTimeOffset.FromUnixTimeSeconds(sent), text) : null;
        var (snr, pathLen) = HearCopies(PayloadType.GroupText, Routes[from.Seed], hashSize, payload);
        Enqueue(Concat([0x11, snr, 0, 0, 0, pathLen, 0], U32(sent), Text(text)));
    }

    /// <summary>
    /// A private message. Alice's flood (her route to us isn't known), heard as several copies; Bob's comes by a direct
    /// route, so its one copy arrives with the path used up and the message has no path length (0xFF), as on a real radio.
    /// Its data is random: it's encrypted with a key only the two radios have.
    /// </summary>
    private void ReceiveDirect(Node from, string text)
    {
        var macAndData = new byte[2 + 32];
        Random.Shared.NextBytes(macAndData);
        var payload = Concat([Key(0x01)[0], from.PublicKey[0]], macAndData); // dest hash (us) · src hash · MAC · data
        byte snr, pathLen;
        if (from == Bob)
        {
            snr = (byte)(sbyte)Random.Shared.Next(-20, 40);
            HearPacket(Header(PayloadType.TextMessage, RouteType.Direct), [], 0, payload, snr);
            pathLen = PathLength.NoneValue;
        }
        else
        {
            (snr, pathLen) = HearCopies(PayloadType.TextMessage, Routes[from.Seed], 1, payload);
        }
        Enqueue(Concat([0x10, snr, 0, 0], from.PublicKey[..6], [pathLen, 0], U32(Now), Text(text)));
    }

    /// <summary>
    /// Our own channel message, heard again as repeaters flood it on ("heard repeats"): the same packet the radio sent,
    /// "name: text" with the app's timestamp, with each repeater's path. The radio drops them as already seen, so only
    /// the 0x88 pushes reach the app, a moment after the send.
    /// </summary>
    private void EchoOwnChannelMessage(byte channelIndex, uint timestamp, string text)
    {
        if (_channels.TryGetValue(channelIndex, out var channel))
        {
            var payload = GroupText.Encrypt(channel.Secret, DateTimeOffset.FromUnixTimeSeconds(timestamp), $"{_name}: {text}");
            _ = EchoLaterAsync(payload);
        }
    }

    private async Task EchoLaterAsync(byte[] payload)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), time, _stop.Token);
            HearCopies(PayloadType.GroupText, OwnRepeats, 1, payload);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Valley's advert, flooded through Tower: its name and position, signed with its key. Forged: the same key, a newer
    /// time and a position far away, but a signature that doesn't match, which the app must ignore.
    /// </summary>
    private void HearValleyAdvert(bool forged)
    {
        var key = new MeshCore.Protocol.Models.PublicKey(Valley.PublicKey);
        var at = DateTimeOffset.FromUnixTimeSeconds(Now + (forged ? 1 : 0));
        var place = forged ? (51.5, -0.12) : (Valley.Location.Lat / 1e6, Valley.Location.Lon / 1e6);
        var payload = AdvertPayload.Build(key, at, Valley.Type, place, Valley.Name, data =>
        {
            if (forged)
            {
                var junk = new byte[AdvertPayload.SignatureSize];
                Random.Shared.NextBytes(junk);
                return junk;
            }
            var signer = new Ed25519Signer();
            signer.Init(true, Valley.Signing);
            signer.BlockUpdate(data, 0, data.Length);
            return signer.GenerateSignature();
        });
        var path = Tower.PublicKey[..1];
        HearPacket(Header(PayloadType.Advert, RouteType.Flood), path, 1, payload, (byte)(sbyte)Random.Shared.Next(-20, 30));
    }

    /// <summary>A fixed Ed25519 key whose public key starts with <paramref name="first"/>, so the node's path hash is known.</summary>
    private static Ed25519PrivateKeyParameters SigningKeyStartingWith(byte first)
    {
        for (var i = 0; ; i++)
        {
            var key = new Ed25519PrivateKeyParameters(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"meshcore-simulator-{first:x2}-{i}")));
            if (key.GeneratePublicKey().GetEncoded()[0] == first)
            {
                return key;
            }
        }
    }

    /// <summary>A message on a channel we don't have, heard through Tower: a copy no message will match.</summary>
    private void HearForeignChannel() =>
        HearCopies(PayloadType.GroupText, [[Tower]], 1, GroupText.Encrypt(ForeignChannelSecret, time.GetUtcNow(), "Someone: not for us"));

    /// <summary>
    /// Pushes the first copy now and the others over the next second or so. Returns the first copy's SNR byte and
    /// <c>path_len</c>, which the radio puts on the message it queues.
    /// </summary>
    private (byte Snr, byte PathLen) HearCopies(PayloadType type, Node[][] copies, int hashSize, byte[]? payload)
    {
        var header = Header(type, RouteType.Flood);
        byte firstSnr = 0, firstPathLen = 0;
        for (var i = 0; i < copies.Length; i++)
        {
            var path = copies[i].SelectMany(hop => hop.PublicKey[..hashSize]).ToArray();
            var pathLen = (byte)(((hashSize - 1) << 6) | copies[i].Length);
            var snr = (byte)(sbyte)Random.Shared.Next(-40, 40);
            if (i == 0)
            {
                (firstSnr, firstPathLen) = (snr, pathLen);
                if (payload is not null)
                {
                    HearPacket(header, path, pathLen, payload, snr);
                }
            }
            else if (payload is not null)
            {
                _ = HearLaterAsync(TimeSpan.FromMilliseconds(250 * i), header, path, pathLen, payload, snr);
            }
        }
        return (firstSnr, firstPathLen);
    }

    private async Task HearLaterAsync(TimeSpan delay, byte header, byte[] path, byte pathLen, byte[] payload, byte snr)
    {
        try
        {
            await Task.Delay(delay, time, _stop.Token);
            HearPacket(header, path, pathLen, payload, snr);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary><c>PUSH_CODE_LOG_RX_DATA</c>: SNR×4 · RSSI · the raw packet. Like the firmware, only packets that fit in a frame.</summary>
    private void HearPacket(byte header, byte[] path, byte pathLen, byte[] payload, byte snr)
    {
        var raw = Concat([header, pathLen], path, payload);
        if (raw.Length + 3 <= ProtocolLimits.MaxFrameSize)
        {
            Reply(Concat([(byte)PushCode.LogRxData, snr, (byte)(sbyte)Random.Shared.Next(-120, -60)], raw));
        }
    }

    private static byte Header(PayloadType type, RouteType route) => (byte)(((byte)type << 2) | (byte)route);

    private void Reply(byte[] frame) => _toApp.Writer.TryWrite(frame);

    private uint Now => (uint)time.GetUtcNow().ToUnixTimeSeconds();

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _toApp.Writer.TryComplete();
        _stop.Dispose();
        return ValueTask.CompletedTask;
    }

    private static byte[] Key(byte seed) => [.. Enumerable.Range(0, 32).Select(i => (byte)(seed + i))];

    private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s);

    private static byte[] Fixed(string s, int size)
    {
        var b = new byte[size];
        Encoding.UTF8.GetBytes(s).CopyTo(b, 0);
        return b;
    }

    private static byte[] U16(ushort v)
    {
        var b = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        return b;
    }

    private static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }

    private static byte[] I32(int v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        return b;
    }

    private static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];
}
