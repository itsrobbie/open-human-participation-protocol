using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using OHPP.Domain.Attestation;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Registration;
using OHPP.Domain.Shared;
using OHPP.Protocol;
using OHPP.Protocol.Models;
using OHPP.Services.Participation;
using Xunit;

namespace OHPP.Tests.Unit.Participation;

public class ParticipationRequestServiceTests
{
    [Fact]
    public void DeviceDelivery_PreservesMaskedInput()
    {
        var request = new PendingRequest
        {
            Status = "Pending", ActionSummary = "Enter your answer", AppId = "service.test",
            Type = "Text", RequestPayload = """{"type":"text","masked":true}"""
        };
        var item = JsonSerializer.SerializeToElement(DeviceParticipationRequestMapper.Map(request), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        item.GetProperty("masked").GetBoolean().Should().BeTrue();
    }

    private readonly IPendingRequestRepository _pendingRequestRepo = Substitute.For<IPendingRequestRepository>();
    private readonly IDeviceTokenRepository _deviceTokenRepo = Substitute.For<IDeviceTokenRepository>();
    private readonly IAppRegistrationRepository _appRegistrationRepo = Substitute.For<IAppRegistrationRepository>();
    private readonly IRateLimitStore _rateLimitStore = Substitute.For<IRateLimitStore>();
    private readonly INotificationService _notificationService = Substitute.For<INotificationService>();
    private readonly INotificationChannel _notificationChannel = Substitute.For<INotificationChannel>();
    private readonly IRequestValidator _requestValidator = Substitute.For<IRequestValidator>();
    private readonly IRequestDeserialiser _requestDeserialiser = Substitute.For<IRequestDeserialiser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly ParticipationRequestService _sut;

    private static readonly DateTimeOffset Now = new(2026, 7, 27, 12, 0, 0, TimeSpan.Zero);
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _appRegistrationId = Guid.NewGuid();
    private const string AppId = "bank.test";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public ParticipationRequestServiceTests()
    {
        _clock.UtcNow.Returns(Now);
        _rateLimitStore.IsRateLimitedAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(false);
        _deviceTokenRepo.GetActiveByUserIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new List<Device> { CreateDevice() });
        _pendingRequestRepo.CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => callInfo.Arg<PendingRequest>());
        _notificationService.NotifyNewRequestAsync(Arg.Any<Guid>(), Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _appRegistrationRepo.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => new AppRegistration
            {
                Id = callInfo.Arg<Guid>(),
                UserId = _userId,
                AppId = AppId,
                AppName = "Bank App",
                AccessToken = "ohpp_app_test",
                ResolverBaseUrl = "http://resolver:5000",
                RegisteredAt = Now.AddDays(-10)
            });

        // Default: validator returns no errors
        _requestValidator.Validate(Arg.Any<string>(), Arg.Any<DateTimeOffset>()).Returns(Array.Empty<string>());

        _sut = new ParticipationRequestService(
            _pendingRequestRepo, _deviceTokenRepo, _appRegistrationRepo,
            _rateLimitStore, _notificationService, _notificationChannel,
            _requestValidator, _requestDeserialiser, _clock);
    }

    [Fact]
    public async Task SubmitRequest_ValidRequest_StoresAndNotifies()
    {
        var json = SerialiseValidRequest();
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "legacy-opaque", UserId = _userId.ToString(), AppId = AppId, Summary = "Approve payment", Type = "Select", Expiry = Now.AddMinutes(30)
        });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be("Pending");
        result.Value.AppId.Should().Be(AppId);
        result.Value.ActionSummary.Should().Be("Approve payment");
        await _pendingRequestRepo.Received(1).CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
        await _notificationService.Received(1).NotifyNewRequestAsync(_userId, Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("unknown", false)]
    [InlineData("nonmatching", true)]
    [InlineData("strongAuth", false)]
    [InlineData("requiredDevice", false)]
    [InlineData("requiredDifferentCategory", true)]
    [InlineData("requiredDifferentApp", true)]
    [InlineData("requiredDisabled", true)]
    [InlineData("scope", false)]
    [InlineData("invalidAnswer", false)]
    [InlineData("missingLabel", false)]
    [InlineData("legacyLabel", false)]
    [InlineData("renamed", false)]
    [InlineData("duplicateKey", false)]
    [InlineData("disabled", false)]
    public async Task SubmitRequest_OnlyAnEligibleWinningRuleSignsAndCompletes(string? restriction, bool autoApproved)
    {
        var rules = Substitute.For<IRuleRepository>();
        var signer = Substitute.For<ICounterSigningService>();
        var users = Substitute.For<IUserRepository>();
        var provider = new ProviderParticipationService(_pendingRequestRepo, rules, users, signer, _clock, Substitute.For<IDeviceTokenRepository>());
        var service = new ParticipationRequestService(
            _pendingRequestRepo, _deviceTokenRepo, _appRegistrationRepo,
            _rateLimitStore, _notificationService, _notificationChannel,
            _requestValidator, _requestDeserialiser, _clock, provider);
        var json = SerialiseValidRequest(options: new[]
        {
            new RequestOption { Key = "yes", Label = "Yes" },
            new RequestOption { Key = restriction == "duplicateKey" ? "yes" : "no", Label = "No" }
        }, overrideDefaultOptions: true, category: "selected");
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "legacy-opaque", UserId = _userId.ToString(), AppId = AppId, Summary = "Approve payment",
            Type = "Select", Category = "selected", Expiry = Now.AddMinutes(30)
        });
        var rule = CreateWinningRule();
        var ruleList = new List<ParticipationRule> { rule };

        switch (restriction)
        {
            case "unknown":
            case "nonmatching":
            case "strongAuth":
                ruleList.Add(new ParticipationRule
                {
                    Id = Guid.NewGuid(), UserId = _userId, Name = "Higher priority",
                    Priority = 0, AppId = AppId, AuthLevel = "biometric",
                    Conditions = restriction == "strongAuth" ? new List<RuleCondition>() : new List<RuleCondition>
                    {
                        new() { Field = restriction == "unknown" ? "numericValue" : "type", Operator = "equals", Value = "text" }
                    }
                });
                break;
            case "requiredDevice":
            case "requiredDifferentCategory":
            case "requiredDifferentApp":
            case "requiredDisabled":
                ruleList.Add(new ParticipationRule
                {
                    Id = Guid.NewGuid(), UserId = _userId, Name = "Device requirement",
                    Priority = 99, AppId = restriction == "requiredDifferentApp" ? "other.test" : AppId,
                    AuthLevel = "requiredDevice", Enabled = restriction != "requiredDisabled",
                    Conditions = new List<RuleCondition>
                    {
                        new() { Field = "category", Operator = "equals", Value = restriction == "requiredDifferentCategory" ? "other" : "selected" }
                    }
                });
                break;
            case "scope":
                rule.AppId = null;
                break;
            case "legacyLabel":
                rule.Conditions.Single(c => c.Field == "autoRespondOptionLabel").Field = "optionLabel";
                break;
            case "missingLabel":
                rule.Conditions.Remove(rule.Conditions.Single(c => c.Field == "autoRespondOptionLabel"));
                break;
            case "renamed":
                rule.Conditions.Single(c => c.Field == "autoRespondOptionLabel").Value = "No";
                // A change to the winning option must not release a lower priority rule.
                var fallback = CreateWinningRule();
                fallback.Priority++;
                ruleList.Add(fallback);
                break;
            case "invalidAnswer":
                rule.AutoRespondOption = "unavailable";
                break;
            case "disabled":
                rule.Enabled = false;
                break;
        }

        rules.GetByUserIdAsync(_userId, Arg.Any<CancellationToken>()).Returns(ruleList);
        signer.SignRuleAsync(Arg.Any<Guid>(), Arg.Any<DecisionInfo>(), rule.Id, rule.Name, Arg.Any<CancellationToken>())
            .Returns(Result<string>.Success("signed-rule-envelope"));
        _pendingRequestRepo.TryCompleteAsync(Arg.Any<ParticipationRecord>(), null, Now, Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await service.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        var request = result.Value!;
        if (autoApproved)
        {
            Received.InOrder(() =>
            {
                _pendingRequestRepo.CreateAsync(Arg.Is<PendingRequest>(p => p.Id == request.Id), Arg.Any<CancellationToken>());
                signer.SignRuleAsync(request.Id, Arg.Is<DecisionInfo>(d => d.SelectedOption == "yes" && d.Timestamp == Now),
                    rule.Id, rule.Name, Arg.Any<CancellationToken>());
                _pendingRequestRepo.TryCompleteAsync(Arg.Is<ParticipationRecord>(r =>
                    r.RequestId == request.Id && r.UserId == _userId && r.AppRegistrationId == _appRegistrationId &&
                    r.AttestationPayload == "signed-rule-envelope" && r.ResolutionMethod == "AutoApproved"),
                    null, Now, Arg.Any<CancellationToken>());
            });
            await _notificationService.DidNotReceiveWithAnyArgs().NotifyNewRequestAsync(default, default!, default);
        }
        else
        {
            await signer.DidNotReceiveWithAnyArgs().SignRuleAsync(default, default!, default, default!, default);
            await _notificationService.Received(1).NotifyNewRequestAsync(_userId, request, Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task SubmitRequest_RuleLookupFailsAfterCreate_PreservesIdNotifiesAndDoesNotDuplicate()
    {
        var (service, rules, _) = CreateServiceWithProvider();
        var json = SerialiseValidRequest(options: new[]
        {
            new RequestOption { Key = "yes", Label = "Yes" },
            new RequestOption { Key = "no", Label = "No" }
        }, overrideDefaultOptions: true);
        SetupDefaultDeserialiser(json);
        rules.GetByUserIdAsync(_userId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("rule store unavailable"));
        _pendingRequestRepo.GetByIdForAppAsync(Arg.Any<Guid>(), _appRegistrationId, Arg.Any<CancellationToken>())
            .Returns(ReloadedRow("Pending"));

        var result = await service.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Id.Should().NotBe(Guid.Empty);
        await _pendingRequestRepo.Received(1).CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
        await _notificationService.Received(1).NotifyNewRequestAsync(_userId,
            Arg.Is<PendingRequest>(r => r.Id == result.Value!.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitRequest_RuleCompletionFailsAfterCommit_DoesNotNotify()
    {
        var (service, rules, signer) = CreateServiceWithProvider();
        var json = SerialiseValidRequest(options: new[]
        {
            new RequestOption { Key = "yes", Label = "Yes" },
            new RequestOption { Key = "no", Label = "No" }
        }, overrideDefaultOptions: true);
        SetupDefaultDeserialiser(json);
        var rule = CreateWinningRule();
        rules.GetByUserIdAsync(_userId, Arg.Any<CancellationToken>())
            .Returns(new List<ParticipationRule> { rule });
        signer.SignRuleAsync(Arg.Any<Guid>(), Arg.Any<DecisionInfo>(), rule.Id, rule.Name, Arg.Any<CancellationToken>())
            .Returns(Result<string>.Success("signed-rule-envelope"));
        _pendingRequestRepo.TryCompleteAsync(Arg.Any<ParticipationRecord>(), Arg.Any<Guid?>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("connection lost after commit"));
        _pendingRequestRepo.GetByIdForAppAsync(Arg.Any<Guid>(), _appRegistrationId, Arg.Any<CancellationToken>())
            .Returns(ReloadedRow("Resolved"));

        var result = await service.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Id.Should().NotBe(Guid.Empty);
        await _pendingRequestRepo.Received(1).CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
        await _notificationService.DidNotReceiveWithAnyArgs().NotifyNewRequestAsync(default, default!, default);
    }

    [Fact]
    public async Task SubmitRequest_RuleCompletionFailsWhileStillPending_Notifies()
    {
        var (service, rules, signer) = CreateServiceWithProvider();
        var json = SerialiseValidRequest(options: new[]
        {
            new RequestOption { Key = "yes", Label = "Yes" },
            new RequestOption { Key = "no", Label = "No" }
        }, overrideDefaultOptions: true);
        SetupDefaultDeserialiser(json);
        var rule = CreateWinningRule();
        rules.GetByUserIdAsync(_userId, Arg.Any<CancellationToken>())
            .Returns(new List<ParticipationRule> { rule });
        signer.SignRuleAsync(Arg.Any<Guid>(), Arg.Any<DecisionInfo>(), rule.Id, rule.Name, Arg.Any<CancellationToken>())
            .Returns(Result<string>.Success("signed-rule-envelope"));
        _pendingRequestRepo.TryCompleteAsync(Arg.Any<ParticipationRecord>(), Arg.Any<Guid?>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("completion write failed"));
        _pendingRequestRepo.GetByIdForAppAsync(Arg.Any<Guid>(), _appRegistrationId, Arg.Any<CancellationToken>())
            .Returns(ReloadedRow("Pending"));

        var result = await service.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Id.Should().NotBe(Guid.Empty);
        await _pendingRequestRepo.Received(1).CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
        await _notificationService.Received(1).NotifyNewRequestAsync(_userId,
            Arg.Is<PendingRequest>(r => r.Id == result.Value!.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitRequest_RuleReloadInconclusive_PreservesIdAndNotifies()
    {
        var (service, rules, signer) = CreateServiceWithProvider();
        var json = SerialiseValidRequest(options: new[]
        {
            new RequestOption { Key = "yes", Label = "Yes" },
            new RequestOption { Key = "no", Label = "No" }
        }, overrideDefaultOptions: true);
        SetupDefaultDeserialiser(json);
        var rule = CreateWinningRule();
        rules.GetByUserIdAsync(_userId, Arg.Any<CancellationToken>())
            .Returns(new List<ParticipationRule> { rule });
        signer.SignRuleAsync(Arg.Any<Guid>(), Arg.Any<DecisionInfo>(), rule.Id, rule.Name, Arg.Any<CancellationToken>())
            .Returns(Result<string>.Success("signed-rule-envelope"));
        _pendingRequestRepo.TryCompleteAsync(Arg.Any<ParticipationRecord>(), Arg.Any<Guid?>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("completion write failed"));
        _pendingRequestRepo.GetByIdForAppAsync(Arg.Any<Guid>(), _appRegistrationId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("read unavailable"));

        var result = await service.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Id.Should().NotBe(Guid.Empty);
        await _pendingRequestRepo.Received(1).CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
        await _notificationService.Received(1).NotifyNewRequestAsync(_userId,
            Arg.Is<PendingRequest>(r => r.Id == result.Value!.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitRequest_RuleEvaluationCancelled_PropagatesCancellationWithoutNotify()
    {
        var (service, rules, _) = CreateServiceWithProvider();
        var json = SerialiseValidRequest(options: new[]
        {
            new RequestOption { Key = "yes", Label = "Yes" },
            new RequestOption { Key = "no", Label = "No" }
        }, overrideDefaultOptions: true);
        SetupDefaultDeserialiser(json);
        rules.GetByUserIdAsync(_userId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => service.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json));

        await _pendingRequestRepo.Received(1).CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
        await _notificationService.DidNotReceiveWithAnyArgs().NotifyNewRequestAsync(default, default!, default);
    }

    [Fact]
    public async Task SubmitRequest_UserIdMismatch_ReturnsError()
    {
        var json = SerialiseValidRequest(userId: Guid.NewGuid().ToString());
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "legacy-opaque", UserId = Guid.NewGuid().ToString(), AppId = AppId, Summary = "Approve payment", Type = "Select", Expiry = Now.AddMinutes(30)
        });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
        result.Error.Message.Should().Contain("User ID mismatch");
    }

    [Fact]
    public async Task SubmitRequest_NoActiveDevices_StillAcceptsRequest()
    {
        _deviceTokenRepo.GetActiveByUserIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new List<Device>());
        var json = SerialiseValidRequest();
        SetupDefaultDeserialiser(json);

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task SubmitRequest_ExpiredExpiry_ReturnsError()
    {
        var json = SerialiseValidRequest(expiry: Now.AddMinutes(-5));
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "legacy-opaque", UserId = _userId.ToString(), AppId = AppId, Summary = "Approve payment", Type = "Select", Expiry = Now.AddMinutes(-5)
        });
        _requestValidator.Validate(json, Arg.Any<DateTimeOffset>()).Returns(new[] { "expiry must be in the future" });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task SubmitRequest_NullExpiry_StoresPendingIndefinitely()
    {
        var json = SerialiseValidRequest(expiry: null, useDefaultExpiry: false);
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "legacy-opaque", UserId = _userId.ToString(), AppId = AppId, Summary = "Approve payment", Type = "Select", Expiry = null
        });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        result.Value!.ExpiresAt.Should().BeNull();
        result.Value.Status.Should().Be("Pending");
    }

    [Fact]
    public async Task SubmitRequest_SelectTypeNoOptions_ReturnsValidationError()
    {
        var json = SerialiseValidRequest(type: RequestType.Select, options: Array.Empty<RequestOption>(), overrideDefaultOptions: true);
        SetupDefaultDeserialiser(json);
        _requestValidator.Validate(json, Arg.Any<DateTimeOffset>()).Returns(new[] { "options must contain at least 2 entries for Select type" });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task SubmitRequest_SelectTypeSingleOption_ReturnsValidationError()
    {
        var json = SerialiseValidRequest(type: RequestType.Select, options: new[]
        {
            new RequestOption { Key = "a", Label = "Option A" }
        });
        SetupDefaultDeserialiser(json);
        _requestValidator.Validate(json, Arg.Any<DateTimeOffset>()).Returns(new[] { "options must contain at least 2 entries for Select type" });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task SubmitRequest_TextTypeWithOptions_ReturnsValidationError()
    {
        var json = SerialiseValidRequest(type: RequestType.Text, options: new[]
        {
            new RequestOption { Key = "a", Label = "Option A" },
            new RequestOption { Key = "b", Label = "Option B" }
        });
        SetupDefaultDeserialiser(json);
        _requestValidator.Validate(json, Arg.Any<DateTimeOffset>()).Returns(new[] { "options must be null or empty for Text type" });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task SubmitRequest_SummaryTooLong_ReturnsValidationError()
    {
        var longSummary = new string('x', ProtocolConstants.MaxLengths.Summary + 1);
        var json = SerialiseValidRequest(summary: longSummary);
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "legacy-opaque", UserId = _userId.ToString(), AppId = AppId, Summary = longSummary, Type = "Select", Expiry = Now.AddMinutes(30)
        });
        _requestValidator.Validate(json, Arg.Any<DateTimeOffset>()).Returns(new[] { $"action.summary must not exceed {ProtocolConstants.MaxLengths.Summary} characters" });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task SubmitRequest_DescriptionTooLong_ReturnsValidationError()
    {
        var longDescription = new string('x', ProtocolConstants.MaxLengths.Description + 1);
        var json = SerialiseValidRequest(description: longDescription);
        SetupDefaultDeserialiser(json);
        _requestValidator.Validate(json, Arg.Any<DateTimeOffset>()).Returns(new[] { $"action.description must not exceed {ProtocolConstants.MaxLengths.Description} characters" });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task SubmitRequest_DuplicateOptionKeys_ReturnsValidationError()
    {
        var json = SerialiseValidRequest(type: RequestType.Select, options: new[]
        {
            new RequestOption { Key = "dup", Label = "First" },
            new RequestOption { Key = "dup", Label = "Second" }
        });
        SetupDefaultDeserialiser(json);
        _requestValidator.Validate(json, Arg.Any<DateTimeOffset>()).Returns(new[] { "options[].key must be unique within a request (duplicate: 'dup')" });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task SubmitRequest_MultiselectMinMaxViolation_ReturnsValidationError()
    {
        var json = SerialiseValidRequest(type: RequestType.Multiselect, options: new[]
        {
            new RequestOption { Key = "only", Label = "Only One" }
        });
        SetupDefaultDeserialiser(json);
        _requestValidator.Validate(json, Arg.Any<DateTimeOffset>()).Returns(new[] { "options must contain at least 2 entries for Multiselect type" });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    [Fact]
    public async Task SubmitRequest_RateLimitExceeded_Returns429()
    {
        _rateLimitStore.IsRateLimitedAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        var json = SerialiseValidRequest();
        SetupDefaultDeserialiser(json);

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("RATE_LIMITED");
    }

    [Fact]
    public async Task SubmitRequest_RevokedApp_ReturnsAuthError()
    {
        _appRegistrationRepo.GetByIdAsync(_appRegistrationId, Arg.Any<CancellationToken>())
            .Returns(new AppRegistration
            {
                Id = _appRegistrationId,
                UserId = _userId,
                AppId = AppId,
                AppName = "Bank App",
                AccessToken = "ohpp_app_test",
                ResolverBaseUrl = "http://resolver:5000",
                RegisteredAt = Now.AddDays(-10),
                RevokedAt = Now.AddDays(-1)
            });
        var json = SerialiseValidRequest();
        SetupDefaultDeserialiser(json);

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("UNAUTHORIZED");
    }

    [Fact]
    public async Task SubmitRequest_NotificationFails_StillStoresRequest()
    {
        _notificationService.NotifyNewRequestAsync(Arg.Any<Guid>(), Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Push failed"));
        var json = SerialiseValidRequest();
        SetupDefaultDeserialiser(json);

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        await _pendingRequestRepo.Received(1).CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitRequest_MultipleDevices_AllReceiveNotification()
    {
        _deviceTokenRepo.GetActiveByUserIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new List<Device> { CreateDevice(), CreateDevice(), CreateDevice() });
        var json = SerialiseValidRequest();
        SetupDefaultDeserialiser(json);

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        await _notificationService.Received(1).NotifyNewRequestAsync(_userId, Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitRequest_UuidId_UsesCallerUuidAsRequestId()
    {
        var clientId = Guid.NewGuid();
        var json = SerialiseValidRequest(id: clientId.ToString("N"));
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = clientId.ToString("N"), UserId = _userId.ToString(), AppId = AppId,
            Summary = "Approve payment", Type = "Select", Expiry = Now.AddMinutes(30)
        });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Id.Should().Be(clientId);
        result.Value.Id.ToString("D").Should().Be(clientId.ToString("D"));
        await _pendingRequestRepo.Received(1).CreateAsync(
            Arg.Is<PendingRequest>(r => r.Id == clientId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitRequest_DuplicateUuid_ReturnsConflictWithoutSecondCreate()
    {
        var clientId = Guid.NewGuid();
        var json = SerialiseValidRequest(id: clientId.ToString("D"));
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = clientId.ToString("D"), UserId = _userId.ToString(), AppId = AppId,
            Summary = "Approve payment", Type = "Select", Expiry = Now.AddMinutes(30)
        });
        _pendingRequestRepo.GetByIdAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(new PendingRequest
            {
                Id = clientId, AppRegistrationId = _appRegistrationId, UserId = _userId, Status = "Pending",
                RequestPayload = json, AppId = AppId, ActionSummary = "Approve payment", Type = "Select", CreatedAt = Now
            });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("CONFLICT");
        await _pendingRequestRepo.DidNotReceive().CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitRequest_ConcurrentDuplicate_TranslatesRepositoryRaceToConflict()
    {
        var clientId = Guid.NewGuid();
        var json = SerialiseValidRequest(id: clientId.ToString("D"));
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = clientId.ToString("D"), UserId = _userId.ToString(), AppId = AppId,
            Summary = "Approve payment", Type = "Select", Expiry = Now.AddMinutes(30)
        });
        _pendingRequestRepo.CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new DuplicateRequestException(clientId));

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("CONFLICT");
    }

    [Fact]
    public async Task SubmitRequest_OpaqueLegacyId_KeepsResolverAllocatedId()
    {
        var json = SerialiseValidRequest(id: "order-42");
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "order-42", UserId = _userId.ToString(), AppId = AppId,
            Summary = "Approve payment", Type = "Select", Expiry = Now.AddMinutes(30)
        });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Id.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task SubmitRequest_AppIdMismatch_ReturnsForbidden()
    {
        var json = SerialiseValidRequest();
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "legacy-opaque", UserId = _userId.ToString(), AppId = "other.app",
            Summary = "Approve payment", Type = "Select", Expiry = Now.AddMinutes(30)
        });

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("FORBIDDEN");
        await _pendingRequestRepo.DidNotReceive().CreateAsync(Arg.Any<PendingRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitRequest_InvalidJson_ReturnsError()
    {
        var json = "not valid json";
        _requestDeserialiser.Deserialise(json).Returns((DeserialisedRequest?)null);

        var result = await _sut.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("VALIDATION_ERROR");
    }

    private (ParticipationRequestService Service, IRuleRepository Rules, ICounterSigningService Signer) CreateServiceWithProvider()
    {
        var rules = Substitute.For<IRuleRepository>();
        var signer = Substitute.For<ICounterSigningService>();
        var users = Substitute.For<IUserRepository>();
        var provider = new ProviderParticipationService(_pendingRequestRepo, rules, users, signer, _clock, Substitute.For<IDeviceTokenRepository>());
        var service = new ParticipationRequestService(
            _pendingRequestRepo, _deviceTokenRepo, _appRegistrationRepo,
            _rateLimitStore, _notificationService, _notificationChannel,
            _requestValidator, _requestDeserialiser, _clock, provider);
        return (service, rules, signer);
    }

    [Theory]
    [InlineData("owned", true)]
    [InlineData("cli", true)]
    [InlineData("missing", true)]
    [InlineData("ambiguous", true)]
    [InlineData("different-category", false)]
    [InlineData("different-app", false)]
    public async Task SubmitRequest_StoresConfiguredDeviceBindingBeforeDelivery(string scenario, bool required)
    {
        var rules = Substitute.For<IRuleRepository>();
        var signer = Substitute.For<ICounterSigningService>();
        var enrolled = new Device
        {
            Id = Guid.NewGuid(), UserId = _userId, Name = "Enrolled test device",
            DeviceType = scenario == "cli" ? "cli" : "ios",
            DeviceToken = "unit-test-token", IsActive = true, KeyAlgorithm = "ES256", PublicKey = "enrolled-public-key"
        };
        IReadOnlyList<Device> devices = scenario switch
        {
            "missing" => [],
            "ambiguous" => [enrolled, new Device
            {
                Id = Guid.NewGuid(), UserId = _userId, Name = "Other test device", DeviceType = "ios",
                DeviceToken = "other-unit-test-token", IsActive = true, KeyAlgorithm = "ES256", PublicKey = "other-public-key"
            }],
            _ => [enrolled]
        };
        _deviceTokenRepo.GetActiveByUserIdAsync(_userId, Arg.Any<CancellationToken>()).Returns(devices);
        var provider = new ProviderParticipationService(_pendingRequestRepo, rules, Substitute.For<IUserRepository>(),
            signer, _clock, _deviceTokenRepo, [
                new DeviceRequiredScope
                {
                    AppId = scenario == "different-app" ? "other.test" : AppId,
                    Category = scenario == "different-category" ? "other" : "selected",
                    AllowCli = scenario == "cli"
                }
            ]);
        var service = new ParticipationRequestService(
            _pendingRequestRepo, _deviceTokenRepo, _appRegistrationRepo,
            _rateLimitStore, _notificationService, _notificationChannel,
            _requestValidator, _requestDeserialiser, _clock, provider);
        var json = SerialiseValidRequest(category: "selected");
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "legacy-opaque", UserId = _userId.ToString(), AppId = AppId, Summary = "Approve payment",
            Type = "Select", Category = "selected", Expiry = Now.AddMinutes(30)
        });
        rules.GetByUserIdAsync(_userId, Arg.Any<CancellationToken>()).Returns(new[] { CreateWinningRule() });

        var result = await service.SubmitRequestAsync(_appRegistrationId, _userId, AppId, json);

        var saved = result.Value!;
        Assert.True(result.IsSuccess);
        Assert.Equal(required, saved.RequiresDevice);
        var expected = scenario is "owned" or "cli" ? enrolled : null;
        Assert.Equal(expected?.Id, saved.RequiredDeviceId);
        Assert.Equal(expected?.PublicKey, saved.RequiredDevicePublicKey);
        Assert.Equal(expected?.DeviceType, saved.RequiredDeviceType);
        await _pendingRequestRepo.Received(1).CreateAsync(Arg.Is<PendingRequest>(p =>
            p.RequiresDevice == required && p.RequiredDeviceId == saved.RequiredDeviceId), Arg.Any<CancellationToken>());
        var delivery = DeviceParticipationRequestMapper.Map(saved);
        Assert.Equal(required, delivery.RequiresDevice);
        Assert.Equal("selected", delivery.Category);
        await signer.ReceivedWithAnyArgs(required ? 0 : 1).SignRuleAsync(default, default!, default, default!, default);
    }

    private ParticipationRule CreateWinningRule() => new()
    {
        Id = Guid.NewGuid(), UserId = _userId, Name = "Always choose yes",
        Priority = 1, AppId = AppId, AuthLevel = "none", AutoRespondEnabled = true, AutoRespondOption = "yes",
        Conditions =
        [
            new() { Field = "type", Operator = "equals", Value = "select" },
            new() { Field = "autoRespondOptionLabel", Operator = "equals", Value = "Yes" }
        ]
    };

    private PendingRequest ReloadedRow(string status) => new()
    {
        Id = Guid.NewGuid(), AppRegistrationId = _appRegistrationId, UserId = _userId, Status = status,
        RequestPayload = "{}", AppId = AppId, ActionSummary = "Approve payment", Type = "Select",
        CreatedAt = Now, ExpiresAt = Now.AddMinutes(5)
    };

    private string SerialiseValidRequest(
        string? userId = null,
        RequestType type = RequestType.Select,
        IReadOnlyList<RequestOption>? options = null,
        DateTimeOffset? expiry = null,
        string? id = null,
        string summary = "Approve payment",
        string? description = null,
        bool useDefaultExpiry = true,
        bool overrideDefaultOptions = false,
        string? category = null)
    {
        IReadOnlyList<RequestOption>? effectiveOptions;
        if (overrideDefaultOptions)
        {
            effectiveOptions = options;
        }
        else
        {
            effectiveOptions = options ?? (type is RequestType.Select or RequestType.Multiselect
                ? new[] { new RequestOption { Key = "yes", Label = "Yes" }, new RequestOption { Key = "no", Label = "No" } }
                : null);
        }

        var effectiveExpiry = useDefaultExpiry && expiry is null ? Now.AddMinutes(30) : expiry;

        var request = new ParticipationRequest
        {
            Id = id ?? Guid.NewGuid().ToString("D"),
            Version = ProtocolConstants.Version,
            Requester = new RequesterInfo { AppId = AppId },
            Validation = new ValidationInfo { UserId = userId ?? _userId.ToString() },
            Action = new ActionInfo { Summary = summary, Description = description, Category = category },
            Type = type,
            Options = effectiveOptions,
            Expiry = effectiveExpiry,
            CreatedAt = Now
        };

        return JsonSerializer.Serialize(request, JsonOptions);
    }

    private void SetupDefaultDeserialiser(string json)
    {
        SetupDeserialiserReturns(json, new DeserialisedRequest
        {
            Id = "legacy-opaque", UserId = _userId.ToString(), AppId = AppId, Summary = "Approve payment", Type = "Select", Expiry = Now.AddMinutes(30)
        });
    }

    private void SetupDeserialiserReturns(string json, DeserialisedRequest result)
    {
        _requestDeserialiser.Deserialise(json).Returns(result);
    }

    private static Device CreateDevice() => new()
    {
        Id = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Name = "Test Device",
        DeviceType = "mobile",
        DeviceToken = "ohpp_dev_test123",
        IsActive = true,
        RegisteredAt = DateTimeOffset.UtcNow
    };
}
