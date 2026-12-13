using MeshCore.Data;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using Microsoft.Extensions.Options;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace MeshCore.Api.Radio;

/// <summary>
/// Reads the adverts the radio overhears (<c>PUSH_CODE_LOG_RX_DATA</c> with an advert packet) and keeps the nodes that
/// aren't contacts as heard nodes, so the route map knows the repeaters the radio never turned into contacts and where
/// they are. An advert counts only when its Ed25519 signature checks out with the key it carries, as the firmware
/// requires; one that doesn't is logged and dropped. Part of the route map: off with <c>RouteMap:Enabled</c>.
/// </summary>
public sealed partial class AdvertListener(MeshStore store, IOptions<RouteMapOptions> options, TimeProvider time, ILogger<AdvertListener> logger)
{
    /// <summary>A heard packet. True when it was an advert that added or moved a heard node.</summary>
    /// <param name="self">This radio's key: its own advert, heard back through a repeater, is skipped.</param>
    public async Task<bool> HeardAsync(RxLogDataPush push, PublicKey? self, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(push);
        if (!options.Value.Enabled || push.Packet is not { PayloadType: PayloadType.Advert } packet)
        {
            return false;
        }
        if (!AdvertPayload.TryParse(packet.Payload, out var advert) || advert is null)
        {
            LogUnreadable(logger, packet.Payload.Length);
            return false;
        }
        if (advert.PublicKey == self)
        {
            return false;
        }
        if (!SignatureHolds(advert))
        {
            LogBadSignature(logger, advert.PublicKey.Hex[..8]); // a forged or damaged advert: never trusted
            return false;
        }
        var saved = await store.SaveOverheardNodeAsync(advert.PublicKey, advert.Type, advert.Name, advert.Latitude, advert.Longitude,
            advert.Timestamp, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        if (saved)
        {
            LogOverheard(logger, advert.Type, advert.PublicKey.Hex[..8], advert.Latitude is not null);
        }
        return saved;
    }

    /// <summary>Whether the advert was signed by the key it carries (Ed25519 over the key, timestamp and app data).</summary>
    public static bool SignatureHolds(AdvertPayload advert)
    {
        ArgumentNullException.ThrowIfNull(advert);
        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(advert.PublicKey.ToBytes()));
            verifier.BlockUpdate(advert.SignedData, 0, advert.SignedData.Length);
            return verifier.VerifySignature(advert.Signature);
        }
        catch (ArgumentException)
        {
            return false; // not a valid public key
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Overheard an advert that can't be read ({Length} bytes)")]
    private static partial void LogUnreadable(ILogger logger, int length);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Overheard an advert from {Key}… whose signature doesn't check out; ignored")]
    private static partial void LogBadSignature(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Overheard advert: {Type} {Key}…, position {HasPosition}")]
    private static partial void LogOverheard(ILogger logger, AdvertType type, string key, bool hasPosition);
}
