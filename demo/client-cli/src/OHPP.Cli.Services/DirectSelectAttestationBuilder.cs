using System.Globalization;
using System.Text.Json;

namespace OHPP.Cli.Services;

public sealed class DirectSelectAttestationBuilder
{
    public (string AttestationPayload, string DeviceSignature) Build(
        Guid requestId,
        Guid enrolledDeviceId,
        string selectedOption,
        string privateKeyPem,
        Guid? attestationId = null,
        DateTimeOffset? now = null)
    {
        if (string.IsNullOrEmpty(selectedOption))
            throw new ArgumentException("selectedOption is required for select.", nameof(selectedOption));

        var timestamp = (now ?? DateTimeOffset.UtcNow).UtcDateTime
            .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var payload = JsonSerializer.Serialize(new
        {
            id = attestationId ?? Guid.NewGuid(),
            requestId,
            version = OHPP.Protocol.ProtocolConstants.Version,
            decision = new { selectedOption, timestamp },
            resolution = new { method = "direct", endpoint = new { type = "device", id = enrolledDeviceId } },
            issuedAt = timestamp
        });
        return (payload, new AttestationBuilder().Sign(payload, privateKeyPem));
    }
}
