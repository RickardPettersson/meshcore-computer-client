using MeshCore.Data;
using MeshCore.Api.Auth;
using MeshCore.Api.Radio;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;

namespace MeshCore.Api.Endpoints;

/// <summary>
/// Builds the shared contract records (MeshCore.Contracts) from storage and radio types. Static extension members,
/// so callers still write <c>ContactResponse.From(entity)</c>.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1708", Justification = "False positive: compares the compiler-generated names of C# 14 extension blocks.")]
public static class ContractMappings
{
    extension(UserResponse)
    {
        public static UserResponse From(UserAccount u, DateTimeOffset now) =>
            new(u.Id, u.Username, u.Role, u.Enabled, u.MustChangePassword, u.CreatedUtc, u.LastLoginUtc, u.LockoutEndUtc > now);
    }

    extension(DeviceResponse)
    {
        public static DeviceResponse From(RadioStatus s) => new(
            s.State, s.Endpoint, s.Since, s.LastError, s.NextAttempt,
            s.Self is { } n ? new NodeResponse(n.Name, n.PublicKey.Hex, n.Type, n.Latitude, n.Longitude,
                new RadioSettingsResponse(n.FrequencyMhz, n.BandwidthKhz, n.SpreadingFactor, n.CodingRate, n.TxPowerDbm, n.MaxTxPowerDbm),
                new PreferencesResponse(n.ManualAddContacts, n.AdvertLocationPolicy, n.TelemetryModes, n.MultiAcks)) : null,
            s.Device is { } d ? new HardwareResponse(d.Model, d.FirmwareVersion, d.FirmwareBuildDate, d.FirmwareVersionCode, d.MaxContacts, d.MaxChannels) : null);
    }

    extension(BridgeResponse)
    {
        public static BridgeResponse From(Bridge.BridgeConnection? c) => c is null
            ? new BridgeResponse(false, null, null, null, null, null, null)
            : new BridgeResponse(true, c.Hello.BridgeName, c.Hello.BridgeVersion, c.Hello.Radio, c.RemoteAddress.ToString(), c.ConnectedAt,
                c.Link.RoundTrip?.TotalMilliseconds);
    }

    extension(ContactResponse)
    {
        public static ContactResponse From(ContactEntity c)
        {
            var path = new PathLength(c.OutPathLength);
            return new(c.PublicKey, c.KeyPrefix, c.Name, c.Type, c.Flags.HasFlag(ContactFlags.Favourite),
                path.IsNone ? null : path.HopCount, c.Latitude, c.Longitude, c.LastAdvert, c.LastHeard, c.IsOnRadio, c.IsMine);
        }
    }

    extension(ChannelResponse)
    {
        public static ChannelResponse From(ChannelEntity c) => new(c.Index, c.Name);
    }

    extension(MessageResponse)
    {
        public static MessageResponse From(MessageEntity m) => From(m, hasRoute: false);

        /// <param name="hasRoute">At least one heard copy is stored, so the route map can show it.</param>
        public static MessageResponse From(MessageEntity m, bool hasRoute) => new(
            m.Id, m.Kind, m.Direction, m.ContactKeyPrefix, m.ChannelIndex, m.SenderName, m.Text, m.SenderTimestamp, m.ReceivedAt,
            m.Snr, m.Hops, m.Status, m.RoundTripMs, m.Flooded, m.SentByUserId, m.Error, m.TextType, hasRoute);
    }

    extension(DiscoveredNodeResponse)
    {
        public static DiscoveredNodeResponse From(Contact c, DateTimeOffset heardAt) =>
            new(c.PublicKey.Hex, c.Name, c.Type, c.OutPathLength.IsNone ? null : c.OutPathLength.HopCount, heardAt);
    }

    extension(LoginResponse)
    {
        public static LoginResponse From(LoginResultPush p) => new(p.Success, p.IsAdmin, p.ServerTime);
    }

    extension(RepeaterStatsResponse)
    {
        public static RepeaterStatsResponse From(RepeaterStats s) => new(
            s.BatteryMillivolts / 1000.0, s.TxQueueLength, s.NoiseFloor, s.LastRssi, s.LastSnr,
            s.PacketsReceived, s.PacketsSent, s.SentFlood, s.SentDirect, s.ReceivedFlood, s.ReceivedDirect,
            s.DirectDuplicates, s.FloodDuplicates, s.ErrorEvents, Math.Round(s.Uptime.TotalHours, 2), Math.Round(s.AirTime.TotalMinutes, 1),
            s.RxAirTime is { } rx ? Math.Round(rx.TotalMinutes, 1) : null, s.ReceiveErrors, BatteryLevel.Percent(s.BatteryMillivolts));
    }

    extension(TelemetryReadingResponse)
    {
        public static TelemetryReadingResponse From(LppReading r) => new(r.Channel, r.Name, r.Values, r.Unit, r.ToString(),
            r is { Type: 116, Channel: 1, Values: [> 0 and var volts, ..] } ? BatteryLevel.Percent((int)Math.Round(volts * 1000)) : null);
    }

    extension(TraceResponse)
    {
        public static TraceResponse From(TraceResult t) => new(
            [.. t.HopHashes.Select((h, i) => new TraceHopResponse(h, i < t.HopSnrs.Count ? t.HopSnrs[i] : null))],
            t.FinalSnr, Math.Round(t.RoundTrip.TotalMilliseconds));
    }

    extension(BatteryReadingResponse)
    {
        public static BatteryReadingResponse From(BatteryReadingEntity r) =>
            new(r.At, r.Millivolts, r.Millivolts / 1000.0, r.Millivolts is { } mv ? BatteryLevel.Percent(mv) : null, r.Note, r.TemperatureC);
    }
}
