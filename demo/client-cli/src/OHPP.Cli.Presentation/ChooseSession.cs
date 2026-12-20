using System.Net.Mail;
using OHPP.Cli.Domain;
using OHPP.Cli.Services;
using OHPP.Protocol;

namespace OHPP.Cli.Presentation;

/// <summary>
/// Each turn links one service and asks for an explicit select response.
/// Ordinary --choose enrolls afresh. World keeps one signed-in device per
/// configured origin for one participant, only for the duration of RunAsync.
/// </summary>
public sealed class ChooseSession
{
    internal sealed class Device(string email, string accessToken, string token, Guid id)
    {
        public string Email { get; } = email;
        public string? AccessToken { get; set; } = accessToken;
        public string Token { get; } = token;
        public Guid Id { get; } = id;
        public (IResolverClient Client, string PrivateKey)? Signing { get; set; }
    }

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
        CancellationToken cancellationToken = default,
        bool world = false)
    {
        Dictionary<Uri, Device>? devices = world ? new() : null;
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
                if (!await RunTurnAsync(providers[index - 1], devices, input, output, passwordReader, cancellationToken))
                    return;
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
            {
                await output.WriteLineAsync("Provider unavailable or invalid response. Returning to provider choice.");
            }
        }
    }

    private static async Task<string?> PromptPasswordAsync(TextWriter output, Func<Task<string?>> passwordReader)
    {
        await output.WriteAsync("Password: ");
        await output.FlushAsync();
        var password = await passwordReader();
        if (!string.IsNullOrEmpty(password)) return password;
        await output.WriteLineAsync("Password is required.");
        return null;
    }

    private async Task<string?> ReauthenticateAsync(
        Uri origin, string email, TextWriter output,
        Func<Task<string?>> passwordReader, CancellationToken cancellationToken)
    {
        await output.WriteLineAsync($"Sign in again as {email} at {origin}");
        var password = await PromptPasswordAsync(output, passwordReader);
        if (password is null) return null;

        var token = await _transport.LoginAsync(origin, email, password, cancellationToken);
        if (!string.IsNullOrWhiteSpace(token)) return token;
        await output.WriteLineAsync("Sign-in failed. Returning to provider choice.");
        return null;
    }

    internal static async Task<(Device? Device, bool Eof)> SignInAsync(
        IChooseTransport transport, Uri origin, TextReader input, TextWriter output,
        Func<Task<string?>> passwordReader, CancellationToken cancellationToken, string? deviceName = null)
    {
        await output.WriteAsync("Email: ");
        await output.FlushAsync();
        var email = (await input.ReadLineAsync(cancellationToken))?.Trim();
        if (email is null) return (null, true);
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email)
        {
            await output.WriteLineAsync("Enter a valid email address.");
            return (null, false);
        }

        var password = await PromptPasswordAsync(output, passwordReader);
        if (password is null) return (null, false);

        if (deviceName is null)
        {
            await output.WriteAsync("Device name [cli]: ");
            await output.FlushAsync();
            deviceName = (await input.ReadLineAsync(cancellationToken))?.Trim();
            if (deviceName is null) return (null, true);
            if (deviceName.Length == 0) deviceName = "cli";
        }

        var accessToken = await transport.LoginAsync(origin, email, password, cancellationToken);
        if (string.IsNullOrWhiteSpace(accessToken)
            || !await transport.EnsureUserAsync(origin, accessToken, cancellationToken))
        {
            await output.WriteLineAsync("Sign-in failed.");
            return (null, false);
        }

        var (deviceToken, enrolledDeviceId) = await transport.CreateDeviceAsync(origin, accessToken, deviceName, cancellationToken);
        if (string.IsNullOrWhiteSpace(deviceToken) || enrolledDeviceId == Guid.Empty)
        {
            await output.WriteLineAsync("Device enrollment failed.");
            return (null, false);
        }

        return (new Device(email, accessToken, deviceToken, enrolledDeviceId), false);
    }

    /// <returns>false only on EOF (exit); true to return to provider choice.</returns>
    private async Task<bool> RunTurnAsync(
        Uri origin, Dictionary<Uri, Device>? devices, TextReader input, TextWriter output,
        Func<Task<string?>> passwordReader, CancellationToken cancellationToken)
    {
        var device = devices?.GetValueOrDefault(origin);
        if (device is null)
        {
            (device, var eof) = await SignInAsync(_transport, origin, input, output, passwordReader, cancellationToken);
            if (device is null) return !eof;
            devices?.Add(origin, device);
        }
        device.AccessToken ??= await ReauthenticateAsync(origin, device.Email, output, passwordReader, cancellationToken);
        if (device.AccessToken is null) return true;
        if (devices is not null)
            await output.WriteLineAsync($"Signed in as {device.Email} at {origin}");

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

        if (device.Signing is null)
        {
            var (publicKey, privateKey) = _keyPairGenerator.Generate();
            var config = new CliConfig
            {
                DeviceToken = device.Token,
                ResolverUrl = origin.ToString(),
                PublicKeyPem = publicKey,
                PrivateKeyPem = privateKey
            };
            var client = _deviceClientFactory(config);
            if (!await client.RegisterPublicKeyAsync(publicKey, "ES256", cancellationToken))
            {
                await output.WriteLineAsync("Key enrollment failed. Returning to provider choice.");
                return true;
            }

            device.Signing = (client, privateKey);
        }

        var (deviceClient, signingKey) = device.Signing.Value;
        var existing = await deviceClient.GetPendingRequestsAsync(cancellationToken);
        if (existing is null)
        {
            await output.WriteLineAsync("Device token rejected. Returning to provider choice.");
            return true;
        }
        var previous = existing.Select(r => r.RequestId).ToHashSet();
        var payload = uri[(uri.IndexOf($"{ProtocolConstants.ChallengeParam}=", StringComparison.OrdinalIgnoreCase)
            + $"{ProtocolConstants.ChallengeParam}=".Length)..];
        var result = await _transport.ProcessChallengeAsync(origin, device.AccessToken, payload, cancellationToken);
        if (devices is not null && result == IdentityOperationResult.Unauthorized)
        {
            // Invalidate before prompting so a failed or interrupted login cannot reuse the rejected token.
            device.AccessToken = null;
            await output.WriteLineAsync("Provider rejected the login. The link will not be retried automatically.");
            device.AccessToken = await ReauthenticateAsync(origin, device.Email, output, passwordReader, cancellationToken);
            if (device.AccessToken is not null)
                await output.WriteLineAsync("Signed in. Check the service, then choose this provider and paste a registration URI to link.");
            return true;
        }
        if (result != IdentityOperationResult.Succeeded)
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
            request.RequestId, device.Id, decision, signingKey);
        var submitted = await deviceClient.SubmitAttestationAsync(request.RequestId, attestationPayload, signature, cancellationToken);
        await output.WriteLineAsync(submitted ? "Attestation submitted." : "Submission failed.");
        return true;
    }
}
