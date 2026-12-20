using System.ComponentModel.DataAnnotations;
using MeshCore.Data;
using MeshCore.Protocol;

// Shared between MeshCore.Api and MeshCore.Web (Phase 9, task S-01): plain records, no behaviour.
// Mapping from storage and radio types (From methods) lives in the API: MeshCore.Api/Endpoints/ContractMappings.cs.

namespace MeshCore.Contracts;

// ---- Auth & users -------------------------------------------------------------

/// <param name="SetupRequired">No users yet: the first one becomes the Admin.</param>
/// <param name="SetupCodeRequired">Setup asks for the setup code (<c>MeshCore:SetupCode</c>), as in a cluster (K-03).</param>
/// <param name="SetupClosed">Container mode without a setup code: nobody can make the first Admin until one is set.</param>
public sealed record SetupStatusResponse(bool SetupRequired, bool SetupCodeRequired = false, bool SetupClosed = false);

/// <summary>The first Admin. <paramref name="SetupCode"/> only when the API asks for one.</summary>
public sealed record SetupRequest(
    [Required, StringLength(CredentialRules.MaxUsernameLength)] string Username,
    [Required, StringLength(CredentialRules.MaxPasswordLength)] string Password,
    [StringLength(CredentialRules.MaxPasswordLength)] string? SetupCode = null);

/// <summary>
/// Signing in. With <paramref name="RememberMe"/> the token lasts <c>Auth:RememberedTokenLifetime</c> (30 days) instead of
/// <c>Auth:TokenLifetime</c> (8 hours); either way <c>POST /api/v1/auth/renew</c> gives a fresh one of the same kind.
/// </summary>
public sealed record CredentialsRequest(
    [Required, StringLength(CredentialRules.MaxUsernameLength)] string Username,
    [Required, StringLength(CredentialRules.MaxPasswordLength)] string Password,
    bool RememberMe = false);

public sealed record ChangePasswordRequest(
    [Required] string CurrentPassword,
    [Required, StringLength(CredentialRules.MaxPasswordLength)] string NewPassword);

public sealed record CreateUserRequest(
    [Required, StringLength(CredentialRules.MaxUsernameLength)] string Username,
    [Required, StringLength(CredentialRules.MaxPasswordLength)] string TemporaryPassword,
    UserRole Role = UserRole.User);

public sealed record UpdateUserRequest(UserRole? Role, bool? Enabled);

public sealed record ResetPasswordRequest([Required, StringLength(CredentialRules.MaxPasswordLength)] string TemporaryPassword);

public sealed record UserResponse(
    string Id, string Username, UserRole Role, bool Enabled, bool MustChangePassword,
    DateTimeOffset CreatedUtc, DateTimeOffset? LastLoginUtc, bool LockedOut);

public sealed record TokenResponse(string AccessToken, string TokenType, DateTimeOffset ExpiresAt, UserResponse User);

// ---- Device -------------------------------------------------------------------

public sealed record RadioSettingsResponse(double FrequencyMhz, double BandwidthKhz, int SpreadingFactor, int CodingRate, int TxPowerDbm, int MaxTxPowerDbm);

public sealed record NodeResponse(
    string Name, string PublicKey, AdvertType Type, double Latitude, double Longitude, RadioSettingsResponse Radio, PreferencesResponse Preferences);

/// <param name="AdvertLocationPolicy">0 = don't include location in adverts, 1 = include it.</param>
/// <param name="TelemetryModes">Packed base/location/environment telemetry permissions: (env &lt;&lt; 4) | (loc &lt;&lt; 2) | base.</param>
public sealed record PreferencesResponse(bool ManualAddContacts, int AdvertLocationPolicy, int TelemetryModes, int MultiAcks);

public sealed record HardwareResponse(
    string? Model, string? FirmwareVersion, string? FirmwareBuildDate, int FirmwareVersionCode, int? MaxContacts, int? MaxChannels);

/// <param name="Bridge">With <c>MeshCore:Connection = bridge</c>: the radio bridge; null otherwise.</param>
public sealed record DeviceResponse(
    RadioState State, string Endpoint, DateTimeOffset? ConnectedSince, string? LastError, DateTimeOffset? NextAttempt,
    NodeResponse? Node, HardwareResponse? Hardware, BridgeResponse? Bridge = null, DatabaseResponse? Database = null);

/// <summary>The API's database (Phase 12), for Admins only: the location names the server and user.</summary>
/// <param name="Name"><c>SQLite</c> or <c>MySQL</c>.</param>
/// <param name="Version">The database software's version, e.g. <c>8.4.3</c>; null until the database is ready.</param>
/// <param name="Location">The file, or the server, database and user; never the password.</param>
public sealed record DatabaseResponse(string Name, string? Version, string Location);

/// <summary>The radio bridge the API reaches the radio through (Phase 11).</summary>
/// <param name="Linked">False while no bridge is connected; the other fields are then empty.</param>
/// <param name="Radio">How the bridge reaches the radio, e.g. <c>192.168.1.212:5000</c> or <c>COM11</c>.</param>
/// <param name="RoundTripMs">The link's last measured round trip.</param>
public sealed record BridgeResponse(bool Linked, string? Name, string? Version, string? Radio, string? Address,
    DateTimeOffset? LinkedSince, double? RoundTripMs);

/// <summary>Problem titles the website recognises.</summary>
public static class ProblemTitles
{
    /// <summary>403: the radio bridge refused the command (factory reset, private key export/import); the detail says how to allow it.</summary>
    public const string TurnedOffAtBridge = "Turned off at the radio bridge";
}

/// <param name="Percent">Estimated charge from the voltage (3.0 V = 0%, 4.2 V = 100%, as in the MeshCore apps), 0–100; null without a reading.</param>
public sealed record BatteryResponse(int Millivolts, double Volts, uint? StorageUsedKb, uint? StorageTotalKb, int? Percent = null);

public sealed record DeviceTimeResponse(DateTimeOffset DeviceTime, DateTimeOffset ServerTime, double DriftSeconds);

public sealed record AdvertRequest(bool Flood = false);

// ---- Contacts & channels ------------------------------------------------------

public sealed record ContactResponse(
    string PublicKey, string KeyPrefix, string Name, AdvertType Type, bool Favourite,
    int? Hops, double Latitude, double Longitude, DateTimeOffset LastAdvert, DateTimeOffset? LastHeard, bool IsOnRadio, bool IsMine = false);

public sealed record ChannelResponse(byte Index, string Name);

public sealed record ChannelSecretResponse(byte Index, string Name, string SecretHex);

/// <param name="Name">Channel name, up to 31 bytes.</param>
/// <param name="SecretHex">16-byte key as 32 hex characters. Leave out to generate a random key.</param>
public sealed record SetChannelRequest(
    [Required, StringLength(31, MinimumLength = 1)] string Name,
    [RegularExpression("^[0-9a-fA-F]{32}$", ErrorMessage = "The secret must be 32 hex characters (16 bytes).")] string? SecretHex);

// ---- Messages -----------------------------------------------------------------

public sealed record MessageResponse(
    long Id, MessageKind Kind, MessageDirection Direction, string? ContactKeyPrefix, byte? ChannelIndex,
    string? SenderName, string Text, DateTimeOffset SenderTimestamp, DateTimeOffset ReceivedAt,
    double? Snr, int? Hops, DeliveryStatus Status, int? RoundTripMs, bool? Flooded, string? SentByUserId, string? Error, TextType TextType = TextType.Plain,
    bool HasRoute = false);

/// <param name="Contact">The contact's public key, or at least its first 12 hex characters.</param>
public sealed record SendDirectRequest(
    [Required, RegularExpression("^[0-9a-fA-F]{12,64}$", ErrorMessage = "Use the contact's public key (at least 12 hex characters).")] string Contact,
    [Required, StringLength(ProtocolLimits.MaxTextBytes, MinimumLength = 1, ErrorMessage = "The message is too long: the limit is 160 bytes.")] string Text);

public sealed record SendChannelRequest(
    [Range(0, 255)] byte Channel,
    [Required, StringLength(ProtocolLimits.MaxTextBytes, MinimumLength = 1, ErrorMessage = "The message is too long: the limit is 160 bytes.")] string Text);

public sealed record SyncResponse(int NewMessages);

/// <summary>A chat: a channel, or a contact you've exchanged direct messages with.</summary>
/// <param name="Key">Stable id: <c>c:&lt;channel&gt;</c> or <c>d:&lt;key prefix&gt;</c>.</param>
/// <param name="Unread">Incoming messages the signed-in user hasn't read yet.</param>
/// <param name="Muted">The signed-in user muted this chat: clients leave its unread messages out of badges and notifications.</param>
public sealed record ConversationResponse(
    string Key, MessageKind Kind, string? ContactKeyPrefix, byte? ChannelIndex, string Title, MessageResponse? LastMessage, int Unread, bool Muted = false);

/// <param name="Key">Conversation key from <see cref="ConversationResponse.Key"/>.</param>
/// <param name="Muted">True to mute, false to unmute.</param>
public sealed record MuteRequest(
    [Required, RegularExpression("^(c:[0-9]{1,3}|d:[0-9a-fA-F]{12})$")] string Key,
    bool Muted);

/// <param name="Key">Conversation key from <see cref="ConversationResponse.Key"/>.</param>
/// <param name="MessageId">The newest message the user has seen.</param>
public sealed record MarkReadRequest(
    [Required, RegularExpression("^(c:[0-9]{1,3}|d:[0-9a-fA-F]{12})$")] string Key,
    [Range(0, long.MaxValue)] long MessageId);
