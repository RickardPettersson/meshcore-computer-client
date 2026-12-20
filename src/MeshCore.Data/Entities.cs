using MeshCore.Protocol;

namespace MeshCore.Data;

/// <summary>
/// A contact the radio knows (or knew). Kept after removal from the radio so message history
/// still shows a name.
/// </summary>
public sealed class ContactEntity
{
    /// <summary>64 hex chars, lowercase.</summary>
    public required string PublicKey { get; set; }

    /// <summary>First 6 bytes (12 hex chars); how direct messages identify the sender.</summary>
    public required string KeyPrefix { get; set; }

    public required string Name { get; set; }

    public AdvertType Type { get; set; }

    public ContactFlags Flags { get; set; }

    /// <summary>Raw packed <c>path_len</c>; 0xFF = no known path (messages flood).</summary>
    public byte OutPathLength { get; set; }

    public byte[] OutPath { get; set; } = [];

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    /// <summary>When the contact last advertised, by its own clock.</summary>
    public DateTimeOffset LastAdvert { get; set; }

    /// <summary>When the radio last changed this contact, by the radio's clock.</summary>
    public DateTimeOffset LastModified { get; set; }

    /// <summary>When we last heard an advert from it (our clock).</summary>
    public DateTimeOffset? LastHeard { get; set; }

    /// <summary>False once the contact was removed from the radio.</summary>
    public bool IsOnRadio { get; set; } = true;

    /// <summary>"My device": set in this app only (the radio doesn't know it). Its battery is logged every hour.</summary>
    public bool IsMine { get; set; }

    public DateTimeOffset FirstSeen { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// One heard copy of a received message (<c>PUSH_CODE_LOG_RX_DATA</c>) and the path it took: the repeaters it went
/// through, as hashes (the first 1–3 bytes of each one's public key). A flooded message is often heard several times,
/// once per route. Only the path and the signal are kept, never the packet itself.
/// </summary>
public sealed class MessageRouteEntity
{
    public long Id { get; set; }

    public long MessageId { get; set; }

    /// <summary>1 for the first copy heard, 2 for the next, …</summary>
    public int CopyNumber { get; set; }

    /// <summary>When this radio heard the copy (our clock).</summary>
    public DateTimeOffset ReceivedAt { get; set; }

    /// <summary>Signal-to-noise ratio of the last hop, in dB.</summary>
    public double Snr { get; set; }

    /// <summary>Signal strength of the last hop, in dBm.</summary>
    public int Rssi { get; set; }

    /// <summary>The packet's route type (<c>RouteType</c>: 0 transport flood, 1 flood, 2 direct, 3 transport direct).</summary>
    public byte RouteType { get; set; }

    /// <summary>Raw packed <c>path_len</c>: hop count in the low 6 bits, hash size − 1 in the top 2.</summary>
    public byte PathLength { get; set; }

    /// <summary>The hop hashes, in order from the sender's side to the repeater this radio heard.</summary>
    public byte[] Path { get; set; } = [];

    /// <summary>True when the copy was matched exactly (channel messages, decrypted); false when by sender and timing.</summary>
    public bool Exact { get; set; }
}

/// <summary>
/// A node heard advertising that isn't a contact (<c>PUSH_CODE_NEW_ADVERT</c>, sent when the radio adds contacts
/// manually). Kept across restarts so the "heard nodes" list and the route map still know it and where it is. Removed
/// when it's added as a contact, which then holds it.
/// </summary>
public sealed class HeardNodeEntity
{
    /// <summary>64 hex chars, lowercase.</summary>
    public required string PublicKey { get; set; }

    public required string Name { get; set; }

    public AdvertType Type { get; set; }

    public ContactFlags Flags { get; set; }

    /// <summary>Raw packed <c>path_len</c> from the advert; 0xFF = no known path.</summary>
    public byte OutPathLength { get; set; }

    public byte[] OutPath { get; set; } = [];

    /// <summary>0 and 0 when the node shares no position (MeshCore's "no location").</summary>
    public double Latitude { get; set; }

    public double Longitude { get; set; }

    /// <summary>When it advertised, by its own clock.</summary>
    public DateTimeOffset LastAdvert { get; set; }

    /// <summary>The advert's "last modified", by the radio's clock.</summary>
    public DateTimeOffset LastModified { get; set; }

    /// <summary>When we first heard it (our clock).</summary>
    public DateTimeOffset FirstHeard { get; set; }

    /// <summary>When we last heard it (our clock).</summary>
    public DateTimeOffset LastHeard { get; set; }
}

/// <summary>
/// One battery check of a node: our own radio (<see cref="Self"/>) or a contact marked "my device".
/// <see cref="Millivolts"/> is null when the node didn't answer, so outages show in the history too.
/// </summary>
public sealed class BatteryReadingEntity
{
    /// <summary><see cref="BatteryReadingEntity.Node"/> value for the radio this app is connected to.</summary>
    public const string Self = "self";

    public long Id { get; set; }

    /// <summary><see cref="Self"/>, or the contact's public key (64 hex chars, lowercase).</summary>
    public required string Node { get; set; }

    public DateTimeOffset At { get; set; }

    public int? Millivolts { get; set; }

    /// <summary>The node's temperature in °C, when its telemetry included one (null for this radio and for status checks).</summary>
    public double? TemperatureC { get; set; }

    /// <summary>How it was read (<c>radio</c>, <c>telemetry</c>, <c>status</c>) or why it failed (<c>no answer</c>, …).</summary>
    public string? Note { get; set; }
}

/// <summary>A channel slot name. The shared secret stays on the radio and is never stored here.</summary>
public sealed class ChannelEntity
{
    public byte Index { get; set; }

    public required string Name { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>How far a user has read in one conversation. Unread = incoming messages with a higher Id.</summary>
public sealed class ReadMarkerEntity
{
    public required string UserId { get; set; }

    /// <summary>See <see cref="ConversationKey"/>.</summary>
    public required string ConversationKey { get; set; }

    public long LastReadMessageId { get; set; }

    /// <summary>The user muted this chat: its new messages don't count in the unread badges and show no pop-up.</summary>
    public bool IsMuted { get; set; }
}

public sealed class MessageEntity
{
    public long Id { get; set; }

    public MessageKind Kind { get; set; }

    public MessageDirection Direction { get; set; }

    /// <summary>Direct messages: the conversation's key prefix (12 hex chars).</summary>
    public string? ContactKeyPrefix { get; set; }

    /// <summary>Channel messages: the channel slot.</summary>
    public byte? ChannelIndex { get; set; }

    /// <summary>Display name at the time: the contact's name, the channel's <c>"name: "</c> prefix, or ours for outgoing.</summary>
    public string? SenderName { get; set; }

    /// <summary>Message body (for channel messages, without the <c>"name: "</c> prefix).</summary>
    public required string Text { get; set; }

    public TextType TextType { get; set; }

    /// <summary>Room servers: key prefix of the original author.</summary>
    public string? SignerPrefix { get; set; }

    /// <summary>When the sender says it was sent (sender's clock).</summary>
    public DateTimeOffset SenderTimestamp { get; set; }

    /// <summary>When we received it, or created it for outgoing.</summary>
    public DateTimeOffset ReceivedAt { get; set; }

    public double? Snr { get; set; }

    /// <summary>Hop count for flood-routed messages; null when it came direct.</summary>
    public int? Hops { get; set; }

    public DeliveryStatus Status { get; set; }

    /// <summary>Outgoing direct: the ACK code to match against <c>PUSH_CODE_SEND_CONFIRMED</c>.</summary>
    public uint? ExpectedAck { get; set; }

    /// <summary>Outgoing direct: give up waiting for the ACK after this.</summary>
    public DateTimeOffset? AckDeadline { get; set; }

    public int? RoundTripMs { get; set; }

    public bool? Flooded { get; set; }

    /// <summary>Which signed-in user sent it (filled in from Phase 4).</summary>
    public string? SentByUserId { get; set; }

    public string? Error { get; set; }
}

/// <summary>
/// A login to the website and the API (KUBERNETES-PLAN K-01; before 2.4 in <c>appsettings.auth.json</c>). The password
/// is only an ASP.NET Identity hash.
/// </summary>
public sealed class UserEntity
{
    public required string Id { get; set; }

    public required string Username { get; set; }

    /// <summary><see cref="Username"/> upper-cased (invariant): unique, so two users can't differ only in case.</summary>
    public required string NormalizedUsername { get; set; }

    public required string PasswordHash { get; set; }

    public MeshCore.Contracts.UserRole Role { get; set; }

    public bool Enabled { get; set; }

    public bool MustChangePassword { get; set; }

    /// <summary>Changes whenever access should be revoked; access tokens carry it.</summary>
    public required string SecurityStamp { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset? LastLoginUtc { get; set; }

    public int FailedLogins { get; set; }

    public DateTimeOffset? LockoutEndUtc { get; set; }
}

/// <summary>
/// A named value the sign-in system keeps (KUBERNETES-PLAN K-01), such as the access-token signing key, which is stored
/// encrypted with the API's Data Protection keys.
/// </summary>
public sealed class AuthValueEntity
{
    public required string Name { get; set; }

    public required string Value { get; set; }
}

/// <summary>
/// A setting for the whole platform that an Admin changes on the website, such as how long shared photos stay online
/// (<see cref="PlatformSettingNames"/>). Kept in the database, so every API on it, in a cluster too, has the same.
/// </summary>
public sealed class PlatformSettingEntity
{
    public required string Name { get; set; }

    public required string Value { get; set; }
}

/// <summary>The rows of the <c>PlatformSettings</c> table.</summary>
public static class PlatformSettingNames
{
    /// <summary>How long a shared photo stays online: <c>1h</c>, <c>12h</c>, <c>24h</c>, <c>72h</c> or <c>keep</c>.</summary>
    public const string ImageExpiry = "Images.Expiry";
}

/// <summary>
/// One Data Protection key (or revocation) as ASP.NET Core writes it, an XML element (KUBERNETES-PLAN K-02). Each program
/// has its own key ring: <see cref="KeyRingNames.Api"/> and <see cref="KeyRingNames.Website"/>. On Windows the secret part
/// is encrypted with DPAPI, with <c>MeshCore:KeyCertificate</c> with that certificate, before it is stored.
/// </summary>
public sealed class KeyRingEntity
{
    public required string Ring { get; set; }

    public required string Name { get; set; }

    public required string Xml { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>The key rings in the <c>KeyRings</c> table.</summary>
public static class KeyRingNames
{
    public const string Api = "api";

    public const string Website = "web";
}
