using OHPP.Protocol.Models;

namespace OHPP.Protocol.Validation;

/// <summary>
/// Shared resolution-method shape check. This validates only the signed
/// method shape carried by a <see cref="ResolutionInfo"/> (plus, when an
/// outer attestation is supplied, the nested delegate binding to that
/// outer attestation). It does not verify signatures, trust, or any
/// device evidence; callers must not treat a clean shape as proof.
/// The method-shape rules are:
/// <list type="bullet">
/// <item><c>direct</c>: no rule, delegate, nested attestation, or delegated signature.</item>
/// <item><c>auto-approved</c> (and the historical <c>autoApproved</c> spelling):
/// a nonblank <c>autoApproveRule</c> and no delegation fields.</item>
/// <item><c>delegated</c>: a nonblank <c>delegatedTo</c>, a nested direct
/// browser attestation for that delegate, and a delegated signature; no rule.
/// When an outer attestation is supplied the nested attestation must also
/// bind to it (same request ID, version, and decision including timestamp).</item>
/// </list>
/// Every method requires a nonblank <c>endpoint.type</c> and <c>endpoint.id</c>.
/// </summary>
public static class ResolutionInfoValidator
{
    public static IReadOnlyList<string> Validate(ResolutionInfo? resolution)
    {
        var errors = new List<string>();
        if (resolution is null)
        {
            errors.Add("resolution is required");
            return errors;
        }

        ValidateEndpoint(resolution.Endpoint, "endpoint", errors);

        switch (resolution.Method)
        {
            case ResolutionMethod.Direct:
                RejectRule(resolution, errors);
                RejectDelegation(resolution, errors);
                break;
            case ResolutionMethod.AutoApproved:
            case ResolutionMethod.LegacyAutoApproved:
                if (string.IsNullOrWhiteSpace(resolution.AutoApproveRule))
                    errors.Add("resolution.autoApproveRule is required for auto-approved");
                RejectDelegation(resolution, errors);
                break;
            case ResolutionMethod.Delegated:
                RejectRule(resolution, errors);
                ValidateDelegated(resolution, errors);
                break;
            default:
                errors.Add($"resolution.method '{resolution.Method}' is not supported");
                break;
        }

        return errors;
    }

    public static IReadOnlyList<string> Validate(ParticipationAttestation? attestation)
    {
        var errors = new List<string>();
        if (attestation is null)
        {
            errors.Add("attestation is required");
            return errors;
        }

        // Reuse the resolution-only shape, then add the outer-to-nested
        // binding that only an outer attestation context can check.
        errors.AddRange(Validate(attestation.Resolution));
        if (attestation.Resolution is { Method: ResolutionMethod.Delegated }
            && attestation.Resolution.DelegatedAttestation is { } nested)
        {
            ValidateNestedBinding(attestation, nested, errors);
        }
        return errors;
    }

    private static void ValidateDelegated(ResolutionInfo resolution, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(resolution.DelegatedTo))
            errors.Add("resolution.delegatedTo is required for delegated");

        var nested = resolution.DelegatedAttestation;
        if (nested is null)
        {
            errors.Add("resolution.delegatedAttestation is required for delegated");
        }
        else
        {
            // The nested delegate answer must itself be a clean direct
            // browser result for the named delegate on the same request.
            if (nested.Resolution is not null && nested.Resolution.Method != ResolutionMethod.Direct)
                errors.Add("resolution.delegatedAttestation.method must be direct");
            errors.AddRange(Prefix("resolution.delegatedAttestation", Validate(nested.Resolution)));
            if (!string.IsNullOrWhiteSpace(resolution.DelegatedTo)
                && nested.Resolution is not null
                && nested.Resolution.Endpoint is not null
                && !string.Equals(nested.Resolution.Endpoint.Id, "web:" + resolution.DelegatedTo, StringComparison.Ordinal))
            {
                errors.Add("resolution.delegatedAttestation.endpoint.id must be web:<delegatedTo>");
            }
            if (nested.Resolution is not null && nested.Resolution.Endpoint is not null
                && !string.Equals(nested.Resolution.Endpoint.Type, "browser", StringComparison.Ordinal))
            {
                errors.Add("resolution.delegatedAttestation.endpoint.type must be browser");
            }
        }

        ValidateDelegatedSignature(resolution.DelegatedSignature, errors);
    }

    private static void ValidateNestedBinding(
        ParticipationAttestation outer,
        ParticipationAttestation nested,
        List<string> errors)
    {
        if (!string.Equals(nested.RequestId, outer.RequestId, StringComparison.Ordinal))
            errors.Add("resolution.delegatedAttestation.requestId must match the outer requestId");
        if (!string.Equals(nested.Version, outer.Version, StringComparison.Ordinal))
            errors.Add("resolution.delegatedAttestation.version must match the outer version");
        if (!DecisionsEqual(outer.Decision, nested.Decision))
            errors.Add("resolution.delegatedAttestation.decision must match the outer decision");
    }

    internal static bool DecisionsEqual(DecisionInfo? left, DecisionInfo? right)
    {
        if (left is null || right is null)
            return left is null && right is null;
        return string.Equals(left.SelectedOption, right.SelectedOption, StringComparison.Ordinal)
            && left.Timestamp == right.Timestamp
            && string.Equals(left.Value, right.Value, StringComparison.Ordinal)
            && StringListsEqual(left.SelectedOptions, right.SelectedOptions);
    }

    private static bool StringListsEqual(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
    {
        if (left is null || right is null)
            return left is null && right is null;
        if (left.Count != right.Count)
            return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static void RejectRule(ResolutionInfo resolution, List<string> errors)
    {
        if (resolution.AutoApproveRule is not null)
            errors.Add("resolution.autoApproveRule must be null for this method");
    }

    private static void RejectDelegation(ResolutionInfo resolution, List<string> errors)
    {
        if (resolution.DelegatedTo is not null)
            errors.Add("resolution.delegatedTo must be null for this method");
        if (resolution.DelegatedAttestation is not null)
            errors.Add("resolution.delegatedAttestation must be null for this method");
        if (resolution.DelegatedSignature is not null)
            errors.Add("resolution.delegatedSignature must be null for this method");
    }

    private static void ValidateDelegatedSignature(SignatureInfo? signature, List<string> errors)
    {
        if (signature is null)
        {
            errors.Add("resolution.delegatedSignature is required for delegated");
            return;
        }
        if (signature.Algorithm != SignatureAlgorithm.ES256)
            errors.Add("resolution.delegatedSignature.algorithm must be ES256");
        if (string.IsNullOrWhiteSpace(signature.Value))
            errors.Add("resolution.delegatedSignature.value is required");
        if (string.IsNullOrWhiteSpace(signature.KeyId))
            errors.Add("resolution.delegatedSignature.keyId is required");
    }

    private static void ValidateEndpoint(EndpointInfo? endpoint, string prefix, List<string> errors)
    {
        if (endpoint is null)
        {
            errors.Add($"{prefix} is required");
            return;
        }
        if (string.IsNullOrWhiteSpace(endpoint.Type))
            errors.Add($"{prefix}.type is required");
        if (string.IsNullOrWhiteSpace(endpoint.Id))
            errors.Add($"{prefix}.id is required");
    }

    private static IEnumerable<string> Prefix(string prefix, IReadOnlyList<string> errors)
    {
        foreach (var error in errors)
            yield return error.StartsWith("resolution.", StringComparison.Ordinal)
                ? prefix + error["resolution".Length..]
                : prefix + "." + error;
    }
}
