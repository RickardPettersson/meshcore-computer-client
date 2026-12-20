// Shared between MeshCore.Api and MeshCore.Web (Phase 9, task S-01): plain records, no behaviour.
// Mapping from storage and radio types (From methods) lives in the API: MeshCore.Api/Endpoints/ContractMappings.cs.

namespace MeshCore.Contracts;

/// <param name="Url">Short, unlisted link to send in a chat.</param>
/// <param name="ExpiresAt">When the image disappears; null when kept on Catbox.</param>
public sealed record ImageUploadResponse(string Url, string Expiry, DateTimeOffset? ExpiresAt, int Bytes, int Width, int Height);

/// <param name="Enabled">False when an admin turned image upload off.</param>
/// <param name="DefaultExpiry">How long a shared photo stays online: the platform's setting, chosen by an Admin.</param>
public sealed record ImageSettingsResponse(bool Enabled, string DefaultExpiry, IReadOnlyList<string> Expiries, long MaxUploadBytes);

/// <param name="DefaultExpiry">How long shared photos stay online: <c>1h</c>, <c>12h</c>, <c>24h</c>, <c>72h</c> or <c>keep</c>.</param>
public sealed record SetImageSettingsRequest([System.ComponentModel.DataAnnotations.Required] string DefaultExpiry);
