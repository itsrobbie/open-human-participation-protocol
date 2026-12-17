using FluentAssertions;
using NSubstitute;
using OHPP.Domain.Attestation;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Shared;
using OHPP.Protocol.Models;
using OHPP.Services.Participation;
using Xunit;

namespace OHPP.Tests.Unit.Participation;

public sealed class ProviderParticipationServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
    private readonly IPendingRequestRepository _requests = Substitute.For<IPendingRequestRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly ICounterSigningService _signer = Substitute.For<ICounterSigningService>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IDeviceTokenRepository _devices;
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _delegate = Guid.NewGuid();
    private readonly PendingRequest _request;
    private readonly ProviderParticipationService _service;

    public ProviderParticipationServiceTests()
    {
        _request = new PendingRequest
        {
            Id = Guid.NewGuid(), UserId = _owner, AppRegistrationId = Guid.NewGuid(), Status = "Pending",
            AppId = "requester.example", ActionSummary = "Choose an option", Type = "Select",
            CreatedAt = Now.AddMinutes(-1), ExpiresAt = Now.AddMinutes(5),
            RequestPayload = """
                {"id":"demo","version":"0.1","requester":{"appId":"requester.example"},
                 "validation":{"userId":"owner"},"action":{"summary":"Choose an option"},"type":"select",
                 "options":[{"key":"yes","label":"Yes"},{"key":"no","label":"No"}],"createdAt":"2026-12-15T23:59:00Z"}
                """
        };
        _clock.UtcNow.Returns(Now);
        _requests.GetByIdAsync(_request.Id, Arg.Any<CancellationToken>()).Returns(_request);
        _users.GetByIdAsync(_delegate, Arg.Any<CancellationToken>()).Returns(new User
        {
            Id = _delegate, ExternalId = "delegate-test", DisplayName = "Demo delegate", Email = "delegate@example.test", CreatedAt = Now
        });
        _devices = DevicesFor(_delegate, withKey: false);
        _service = new ProviderParticipationService(_requests, Substitute.For<IRuleRepository>(), _users, _signer, _clock, _devices);
    }

    [Theory]
    [InlineData("default", false, null)]
    [InlineData("overlap", false, null)]
    [InlineData("owner", false, null)]
    [InlineData("owner", true, "ios")]
    [InlineData("opt-in", true, null)]
    [InlineData("other-category", false, "cli")]
    [InlineData("other-app", false, "cli")]
    public async Task DeviceRequirement_StrictestMatchingScopeWinsBeforeCountingEnrollments(
        string policy, bool includeIos, string? expectedType)
    {
        Device Enrolled(string type) => new()
        {
            Id = Guid.NewGuid(), UserId = _owner, Name = type, DeviceType = type, DeviceToken = type,
            IsActive = true, KeyAlgorithm = "ES256", PublicKey = type + "-key"
        };
        var devices = new List<Device> { Enrolled("cli") };
        if (includeIos)
            devices.Add(Enrolled("ios"));
        _devices.GetActiveByUserIdAsync(_owner, Arg.Any<CancellationToken>()).Returns(devices);

        var scopes = new List<DeviceRequiredScope>();
        if (policy != "default")
            scopes.Add(new() { AppId = _request.AppId, Category = "selected", AllowCli = true });
        if (policy is "default" or "overlap" or "other-category" or "other-app")
            scopes.Add(new()
            {
                AppId = policy == "other-app" ? "other.example" : _request.AppId,
                Category = policy == "other-category" ? "Selected" : "selected"
            });
        var rules = Substitute.For<IRuleRepository>();
        if (policy == "owner")
            rules.GetByUserIdAsync(_owner, Arg.Any<CancellationToken>()).Returns(new[]
            {
                new ParticipationRule
                {
                    UserId = _owner, AppId = _request.AppId, Name = "Require iOS", Priority = 1,
                    AuthLevel = ParticipationRule.RequiredDeviceAuthLevel,
                    Conditions = [new RuleCondition { Field = "category", Operator = "equals", Value = "selected" }]
                }
            });
        var service = new ProviderParticipationService(_requests, rules, _users, _signer, _clock, _devices, scopes);

        var (required, device) = await service.GetDeviceRequirementAsync(_owner, _request.AppId, "selected", default);

        Assert.True(required);
        Assert.Equal(expectedType, device?.DeviceType);
    }

    [Fact]
    public async Task Delegate_RejectsTargetWithActiveKeyedDevice_WithoutDisclosingDeviceDetailsOrPersisting()
    {
        var keyed = new ProviderParticipationService(_requests, Substitute.For<IRuleRepository>(), _users, _signer, _clock,
            DevicesFor(_delegate));
        _requests.TryDelegateAsync(_request.Id, _owner, _delegate, Now, Arg.Any<CancellationToken>()).Returns(true);

        var result = await keyed.DelegateAsync(_request.Id, _owner, _delegate);

        result.IsFailure.Should().BeTrue();
        result.Error!.Message.Should().NotContain("device", because: "the rejection must not disclose device details to the caller");
        await _requests.DidNotReceiveWithAnyArgs().TryDelegateAsync(default, default, default, default, default);
    }

    [Fact]
    public async Task Delegate_AllowsTargetWithActiveDeviceWithoutKey()
    {
        var keyless = new ProviderParticipationService(_requests, Substitute.For<IRuleRepository>(), _users, _signer, _clock,
            DevicesFor(_delegate, withKey: false));
        _requests.TryDelegateAsync(_request.Id, _owner, _delegate, Now, Arg.Any<CancellationToken>()).Returns(true);

        var result = await keyless.DelegateAsync(_request.Id, _owner, _delegate);

        result.IsSuccess.Should().BeTrue();
        await _requests.Received(1).TryDelegateAsync(_request.Id, _owner, _delegate, Now, Arg.Any<CancellationToken>());
    }

    private static IDeviceTokenRepository DevicesFor(Guid userId, bool withKey = true)
    {
        var devices = Substitute.For<IDeviceTokenRepository>();
        devices.GetActiveByUserIdAsync(userId, Arg.Any<CancellationToken>()).Returns(new List<Device>
        {
            new()
            {
                Id = Guid.NewGuid(), UserId = userId, Name = "Delegate phone", DeviceType = "mobile",
                DeviceToken = "ohpp_dev_test", IsActive = true, RegisteredAt = Now,
                PublicKey = withKey ? "key-material" : null
            }
        });
        devices.GetActiveByUserIdAsync(Arg.Is<Guid>(id => id != userId), Arg.Any<CancellationToken>())
            .Returns(new List<Device>());
        return devices;
    }

    [Theory]
    [InlineData("owner", "delegate", true)]
    [InlineData("owner", "owner", false)]
    [InlineData("owner", "missing", false)]
    [InlineData("delegate", "missing", false)]
    [InlineData("assigned", "delegate", false)]
    public async Task Grant_RequiresOwnerAndExistingDifferentUserOnUnassignedRequest(string actor, string target, bool granted)
    {
        var actorId = actor == "delegate" ? _delegate : _owner;
        var targetId = target switch { "owner" => _owner, "delegate" => _delegate, _ => Guid.NewGuid() };
        if (actor == "assigned")
            _request.DelegatedToUserId = Guid.NewGuid();
        _users.GetByIdAsync(_delegate, Arg.Any<CancellationToken>()).Returns(new User
        {
            Id = _delegate, ExternalId = "delegate-test", DisplayName = "Demo delegate", Email = "delegate@example.test", CreatedAt = Now
        });
        _requests.TryDelegateAsync(_request.Id, _owner, _delegate, Now, Arg.Any<CancellationToken>()).Returns(true);

        var result = await _service.DelegateAsync(_request.Id, actorId, targetId);

        result.IsSuccess.Should().Be(granted);
        await _requests.ReceivedWithAnyArgs(granted ? 1 : 0).TryDelegateAsync(default, default, default, default, default);
    }

    [Theory]
    [InlineData("delegate", "Pending", 5, "yes", true, true)]
    [InlineData("different", "Pending", 5, "yes", true, false)]
    [InlineData("delegate", "Cancelled", 5, "yes", true, false)]
    [InlineData("delegate", "Pending", 0, "yes", true, false)]
    [InlineData("delegate", "Pending", 5, "unknown", true, false)]
    [InlineData("delegate", "Pending", 5, "yes", false, false)]
    public async Task Decision_RequiresBoundDelegateAndLiveSelectAndAtomicCompletion(
        string actor, string status, int expiryMinutes, string option, bool completionWon, bool accepted)
    {
        var actorId = actor == "delegate" ? _delegate : Guid.NewGuid();
        _request.DelegatedToUserId = _delegate;
        _request.Status = status;
        _request.ExpiresAt = Now.AddMinutes(expiryMinutes);
        _signer.SignDelegatedAsync(_request.Id, Arg.Any<DecisionInfo>(), _delegate, Arg.Any<CancellationToken>())
            .Returns(Result<string>.Success("signed-delegate-envelope"));
        _requests.TryCompleteAsync(Arg.Any<ParticipationRecord>(), _delegate, Now, Arg.Any<CancellationToken>())
            .Returns(completionWon);

        var result = await _service.ResolveDelegatedAsync(_request, actorId, option);

        result.IsSuccess.Should().Be(accepted);
        var eligible = actor == "delegate" && status == "Pending" && expiryMinutes > 0 && option == "yes";
        await _signer.Received(eligible ? 1 : 0).SignDelegatedAsync(_request.Id,
            Arg.Is<DecisionInfo>(d => d.SelectedOption == option && d.Timestamp == Now), _delegate, Arg.Any<CancellationToken>());
        await _requests.Received(eligible ? 1 : 0).TryCompleteAsync(Arg.Is<ParticipationRecord>(r =>
            r.RequestId == _request.Id && r.UserId == _owner && r.AppRegistrationId == _request.AppRegistrationId &&
            r.AttestationPayload == "signed-delegate-envelope" && r.ResolutionMethod == "Delegated"),
            _delegate, Now, Arg.Any<CancellationToken>());
    }
}
