// Shared between MeshCore.Api and MeshCore.Web (Phase 9, task S-01): plain records, no behaviour.
// Mapping from storage and radio types (From methods) lives in the API: MeshCore.Api/Endpoints/ContractMappings.cs.

namespace MeshCore.Contracts;

/// <param name="Url">Short, unlisted link to send in a chat.</param>
/// <param name="ExpiresAt">When the image disappears; null when kept on Catbox.</param>
public sealed record ImageUploadResponse(string Url, string Expiry, DateTimeOffset? ExpiresAt, int Bytes, int Width, int Height);

/// <param name="Enabled">False when an admin turned image upload off.</param>
/// <param name="DefaultExpiry">What the picker starts on.</param>
public sealed record ImageSettingsResponse(bool Enabled, string DefaultExpiry, IReadOnlyList<string> Expiries, long MaxUploadBytes);
