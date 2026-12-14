using OHPP.Cli.Domain;
using OHPP.Cli.Services;
using OHPP.Protocol;

namespace OHPP.Cli.Presentation;

/// <summary>
/// Interactive --choose mode: repeatedly pick one configured provider origin,
/// sign in afresh, enroll a fresh device and key, paste and validate a
/// challenge, poll for one select request, answer it by number with an
/// explicitly entered choice, sign the direct-device form, submit, and
/// return to provider choice. Nothing is persisted across turns or sessions.
/// </summary>
public sealed class ChooseSession
{
    private readonly IChooseTransport _transport;
    private readonly Func<CliConfig, IResolverClient> _deviceClientFactory;
    private readonly IKeyPairGenerator _keyPairGenerator;
    private readonly DirectSelectAttestationBuilder _directBuilder;
    private readonly ChallengeProcessor _challengeProcessor;
    private readonly int _maxPolls;
    private readonly TimeSpan _pollDelay;

    public ChooseSession(
        IChooseTransport transport,
        Func<CliConfig, IResolverClient> deviceClientFactory,
        IKeyPairGenerator keyPairGenerator,
        DirectSelectAttestationBuilder directBuilder,
        ChallengeProcessor challengeProcessor,
        int maxPolls = 30,
        TimeSpan? pollDelay = null)
    {
        _transport = transport;
        _deviceClientFactory = deviceClientFactory;
        _keyPairGenerator = keyPairGenerator;
        _directBuilder = directBuilder;
        _challengeProcessor = challengeProcessor;
        _maxPolls = maxPolls;
        _pollDelay = pollDelay ?? TimeSpan.FromSeconds(2);
    }

    public async Task RunAsync(
        IReadOnlyList<Uri> providers,
        TextReader input,
        TextWriter output,
        Func<Task<string?>> passwordReader,
        CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            for (var i = 0; i < providers.Count; i++)
                await output.WriteLineAsync($"{i + 1}. {providers[i]}");

            await output.WriteAsync("Choose provider (number, or q to quit): ");
            await output.FlushAsync();
            var choice = await input.ReadLineAsync(cancellationToken);
            if (choice is null) return;
            choice = choice.Trim();
            if (choice.Equals("q", StringComparison.OrdinalIgnoreCase)
                || choice.Equals("quit", StringComparison.OrdinalIgnoreCase))
                return;
            if (!int.TryParse(choice, out var index) || index < 1 || index > providers.Count)
            {
                await output.WriteLineAsync("Invalid provider choice. Try again.");
                continue;
            }

            try
            {
                if (!await RunTurnAsync(providers[index - 1], input, output, passwordReader, cancellationToken))
                    return;
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
            {
                await output.WriteLineAsync("Provider unavailable or invalid response. Returning to provider choice.");
            }
        }
    }

    /// <returns>false only on EOF (exit); true to return to provider choice.</returns>
    private async Task<bool> RunTurnAsync(
        Uri origin, TextReader input, TextWriter output,
        Func<Task<string?>> passwordReader, CancellationToken cancellationToken)
    {
        await output.WriteAsync("Username: ");
        await output.FlushAsync();
        var username = (await input.ReadLineAsync(cancellationToken))?.Trim();
        if (username is null) return false;
        if (string.IsNullOrEmpty(username))
        {
            await output.WriteLineAsync("Username is required.");
            return true;
        }

        await output.WriteAsync("Password: ");
        await output.FlushAsync();
        var password = await passwordReader();
        if (string.IsNullOrEmpty(password))
        {
            await output.WriteLineAsync("Password is required.");
            return true;
        }

        await output.WriteAsync("Device name [cli]: ");
        await output.FlushAsync();
        var deviceName = (await input.ReadLineAsync(cancellationToken))?.Trim();
        if (deviceName is null) return false;
        if (string.IsNullOrEmpty(deviceName)) deviceName = "cli";

        var accessToken = await _transport.LoginAsync(origin, username, password, cancellationToken);
        if (string.IsNullOrEmpty(accessToken)
            || !await _transport.EnsureUserAsync(origin, accessToken, cancellationToken))
        {
            await output.WriteLineAsync("Sign-in failed. Returning to provider choice.");
            return true;
        }

        var (deviceToken, enrolledDeviceId) = await _transport.CreateDeviceAsync(origin, accessToken, deviceName, cancellationToken);
        if (string.IsNullOrEmpty(deviceToken) || enrolledDeviceId == Guid.Empty)
        {
            await output.WriteLineAsync("Device enrollment failed. Returning to provider choice.");
            return true;
        }

        await output.WriteAsync("Paste registration URI: ");
        await output.FlushAsync();
        var pasted = (await input.ReadLineAsync(cancellationToken))?.Trim();
        if (pasted is null) return false;

        var uri = pasted.Contains("://", StringComparison.Ordinal)
            ? pasted
            : $"{ProtocolConstants.UriScheme}://{ProtocolConstants.RegisterAction}?{ProtocolConstants.ChallengeParam}={pasted}";
        var validated = _challengeProcessor.Process(uri);
        if (!validated.Success)
        {
            await output.WriteLineAsync($"Challenge not accepted: {validated.Error}. Returning to provider choice.");
            return true;
        }

        var (publicKey, privateKey) = _keyPairGenerator.Generate();
        var config = new CliConfig
        {
            DeviceToken = deviceToken,
            ResolverUrl = origin.ToString(),
            PublicKeyPem = publicKey,
            PrivateKeyPem = privateKey
        };
        var deviceClient = _deviceClientFactory(config);
        if (!await deviceClient.RegisterPublicKeyAsync(publicKey, "ES256", cancellationToken))
        {
            await output.WriteLineAsync("Key enrollment failed. Returning to provider choice.");
            return true;
        }

        var existing = await deviceClient.GetPendingRequestsAsync(cancellationToken);
        if (existing is null)
        {
            await output.WriteLineAsync("Device token rejected. Returning to provider choice.");
            return true;
        }
        var previous = existing.Select(r => r.RequestId).ToHashSet();
        var payload = uri[(uri.IndexOf($"{ProtocolConstants.ChallengeParam}=", StringComparison.OrdinalIgnoreCase)
            + $"{ProtocolConstants.ChallengeParam}=".Length)..];
        if (!await _transport.ProcessChallengeAsync(origin, accessToken, payload, cancellationToken))
        {
            await output.WriteLineAsync("Challenge processing failed. Returning to provider choice.");
            return true;
        }

        IncomingRequest? request = null;
        for (var poll = 0; poll < _maxPolls && request is null; poll++)
        {
            var pending = await deviceClient.GetPendingRequestsAsync(cancellationToken);
            if (pending is null)
            {
                await output.WriteLineAsync("Device token rejected. Returning to provider choice.");
                return true;
            }
            var matches = pending.Where(r =>
                !previous.Contains(r.RequestId) &&
                string.Equals(r.AppId, validated.Challenge!.RequesterAppId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Type, "select", StringComparison.OrdinalIgnoreCase) &&
                r.Options is { Count: > 0 } && r.Options.All(o => !o.FreeText)).Take(2).ToArray();
            if (matches.Length > 1)
            {
                await output.WriteLineAsync("Multiple new select requests. No response submitted.");
                return true;
            }
            request = matches.SingleOrDefault();
            if (request is null && poll < _maxPolls - 1 && _pollDelay > TimeSpan.Zero)
                await Task.Delay(_pollDelay, cancellationToken);
        }

        if (request is null)
        {
            await output.WriteLineAsync("No select request arrived. Returning to provider choice.");
            return true;
        }

        await output.WriteLineAsync($"Request from: {request.AppId}");
        await output.WriteLineAsync(request.Summary);
        if (request.Description is not null) await output.WriteLineAsync(request.Description);
        if (request.Rationale is not null) await output.WriteLineAsync($"Reason: {request.Rationale}");
        for (var i = 0; i < request.Options!.Count; i++)
            await output.WriteLineAsync($"[{i + 1}] {request.Options[i].Label}");

        await output.WriteAsync("Select option (number): ");
        await output.FlushAsync();
        var selected = (await input.ReadLineAsync(cancellationToken))?.Trim();
        if (selected is null) return false;
        if (!int.TryParse(selected, out var optionIndex) || optionIndex < 1 || optionIndex > request.Options.Count)
        {
            await output.WriteLineAsync("Invalid choice. Skipping.");
            return true;
        }

        var decision = request.Options[optionIndex - 1].Key;
        var (attestationPayload, signature) = _directBuilder.Build(
            request.RequestId, enrolledDeviceId, decision, privateKey);
        var submitted = await deviceClient.SubmitAttestationAsync(request.RequestId, attestationPayload, signature, cancellationToken);
        await output.WriteLineAsync(submitted ? "Attestation submitted." : "Submission failed.");
        return true;
    }
}
