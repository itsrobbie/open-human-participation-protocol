using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using OHPP.Domain.Attestation;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Registration;
using OHPP.Domain.Shared;
using OHPP.Infrastructure.Protocol.Local;
using OHPP.Presentation.Api.Auth;
using OHPP.Presentation.Api.Controllers;
using OHPP.Services.Participation;
using Xunit;

namespace OHPP.Tests.Integration.Api.Tests;

public sealed class ChoiceControllerTests
{
    [Theory]
    [InlineData("example.test", "category", "equals", "payment", false, true)]
    [InlineData(null, "category", "equals", "payment", false, false)]
    [InlineData("example.test", "summary", "equals", "payment", false, false)]
    [InlineData("example.test", "category", "contains", "payment", false, false)]
    [InlineData("example.test", "category", "equals", "payment", true, false)]
    [InlineData("example.test", "category", "equals", "", false, false)]
    public async Task RuleSetup_RequiresAnExactAppAndCategoryWithNoAutomaticAnswer(
        string? appId, string field, string comparison, string category, bool autoRespond, bool valid)
    {
        var rules = Substitute.For<IRuleRepository>();
        var controller = new RulesController(rules, Substitute.For<IClock>());
        var userId = Guid.NewGuid();
        SetUser(controller, userId);
        rules.CreateAsync(Arg.Any<ParticipationRule>()).Returns(call => call.Arg<ParticipationRule>());
        var conditions = new[] { new ConditionDto(field, comparison, category) };
        var create = await controller.CreateRule(new CreateRuleRequest("Device required", appId,
            "requiredDevice", autoRespond, null, null, true, conditions));

        Assert.Equal(valid, create is CreatedAtRouteResult);
        var existing = new ParticipationRule
        {
            Id = Guid.NewGuid(), UserId = userId, Name = "Ordinary rule", AuthLevel = "none", Priority = 1
        };
        rules.GetByIdAsync(existing.Id).Returns(existing);
        var update = await controller.UpdateRule(existing.Id, new UpdateRuleRequest("Device required", appId,
            "requiredDevice", autoRespond, null, null, false, conditions));
        Assert.Equal(valid, update is OkObjectResult);
        Assert.Equal(valid ? "requiredDevice" : "none", existing.AuthLevel);
        if (valid)
            Assert.False(existing.Enabled);
    }

    [Fact]
    public async Task RetryAfterLostResponse_DoesNotLeaveAnotherEnabledChoiceAfterDisable()
    {
        var rules = Substitute.For<IRuleRepository>();
        var stored = new List<ParticipationRule>();
        var controller = new RulesController(rules, Substitute.For<IClock>());
        var user = Guid.NewGuid();
        SetUser(controller, user);
        controller.Request.Headers["Idempotency-Key"] = Guid.NewGuid().ToString();
        rules.GetByUserIdAsync(user).Returns(stored);
        rules.CreateAsync(Arg.Any<ParticipationRule>()).Returns(call =>
        {
            var rule = call.Arg<ParticipationRule>();
            stored.Add(rule);
            return rule;
        });
        var conditions = new[] { new ConditionDto("category", "equals", "changes"),
            new ConditionDto("autoRespondOptionLabel", "equals", "Yes") };
        var choice = new CreateRuleRequest("Choose yes", "app.test", "none", true, "yes", null, true, conditions);
        Assert.IsType<BadRequestObjectResult>(await controller.CreateRule(choice with { Conditions = [conditions[0]] }));
        await controller.CreateRule(choice); // The caller never received the first response.
        var retry = Assert.IsType<CreatedAtRouteResult>(await controller.CreateRule(choice));
        var id = Assert.IsType<RuleResponse>(retry.Value).Id;
        rules.GetByIdAsync(id).Returns(stored.Single(rule => rule.Id == id));
        await controller.UpdateRule(id, new UpdateRuleRequest(choice.Name, choice.AppId, choice.AuthLevel,
            true, choice.AutoRespondOption, null, false, conditions));

        Assert.False(Assert.Single(stored).Enabled);
        Assert.IsType<ConflictObjectResult>(await controller.CreateRule(choice));
        Assert.False(Assert.Single(stored).Enabled);
    }

    [Fact]
    public async Task Portal_ProtectedRequestIsReadOnlyEvenWithoutAnActiveEnrollment()
    {
        var requests = Substitute.For<IPendingRequestRepository>();
        var users = Substitute.For<IUserRepository>();
        var devices = Substitute.For<IDeviceTokenRepository>();
        var signer = Substitute.For<ICounterSigningService>();
        var clock = Substitute.For<IClock>();
        var provider = new ProviderParticipationService(requests, Substitute.For<IRuleRepository>(),
            users, signer, clock, devices);
        var controller = new PortalController(users, devices, Substitute.For<IAppRegistrationRepository>(),
            requests, Substitute.For<IParticipationRecordRepository>(), Substitute.For<ITokenGenerator>(),
            signer, clock, provider);
        var request = new PendingRequest
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), AppRegistrationId = Guid.NewGuid(),
            Status = "Pending", AppId = "example.test", ActionSummary = "Private summary", Type = "Select",
            RequestPayload = """{"action":{"category":"selected","description":"Private description","rationale":"Private reason"},"placeholder":"Private hint","options":[{"key":"yes","label":"Private answer"}]}""",
            RequiresDevice = true
        };
        SetUser(controller, request.UserId);
        requests.GetByIdAsync(request.Id).Returns(request);
        requests.GetPendingByUserIdAsync(request.UserId).Returns(new[] { request });
        requests.GetDelegatedPendingAsync(request.UserId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<PendingRequest>());

        var pending = Assert.IsType<OkObjectResult>(await controller.GetWebPending());
        using var response = JsonDocument.Parse(JsonSerializer.Serialize(pending.Value));
        var item = Assert.Single(response.RootElement.EnumerateArray());
        Assert.True(item.GetProperty("requiresDevice").GetBoolean());
        Assert.Equal("selected", item.GetProperty("category").GetString());
        Assert.DoesNotContain("Private", item.GetRawText());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("options").ValueKind);

        var grant = Assert.IsType<ObjectResult>(await controller.WebDelegate(request.Id,
            new WebDelegateRequest(Guid.NewGuid())));
        var decision = Assert.IsType<ObjectResult>(await controller.WebResolve(request.Id,
            new WebResolveRequest("yes", null, null)));
        Assert.Equal(403, grant.StatusCode);
        Assert.Equal(403, decision.StatusCode);
        Assert.Empty(signer.ReceivedCalls());
    }

    [Fact]
    public async Task WebPending_DistinguishesFreeTextFromFixedChoices()
    {
        var requests = Substitute.For<IPendingRequestRepository>();
        var controller = new PortalController(null!, Substitute.For<IDeviceTokenRepository>(), null!,
            requests, null!, null!, null!, Substitute.For<IClock>(), null!);
        var request = new PendingRequest
        {
            UserId = Guid.NewGuid(), Status = "Pending", AppId = "example.test", Type = "Select",
            ActionSummary = "Choose a day",
            RequestPayload = """{"type":"select","options":[{"key":"fri","label":"Friday"},{"key":"other","label":"Other","freeText":true}]}"""
        };
        SetUser(controller, request.UserId);
        requests.GetPendingByUserIdAsync(request.UserId).Returns([request]);

        var item = Assert.Single(Body(await controller.GetWebPending()).EnumerateArray());
        var options = item.GetProperty("options");
        Assert.True(options[1].GetProperty("freeText").GetBoolean());
        Assert.False(options[0].GetProperty("freeText").GetBoolean());
    }

    [Fact]
    public async Task OwnerHistory_ReportsDelegationWithoutDisclosingTheAnswerOrProof()
    {
        var requests = Substitute.For<IPendingRequestRepository>();
        var records = Substitute.For<IParticipationRecordRepository>();
        var controller = new PortalController(null!, null!, null!, requests, records, null!, null!, null!, null!);
        var delegateId = Guid.NewGuid();
        var request = new PendingRequest
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), DelegatedToUserId = delegateId,
            Status = "Resolved", AppId = "example.test", Type = "Select", ActionSummary = "Choose a day",
            RequestPayload = """{"type":"select","options":[{"key":"fri","label":"Friday"},{"key":"sat","label":"Saturday"}]}"""
        };
        var resolved = DateTimeOffset.UtcNow;
        const string decision = """{"selectedOption":"fri","method":"Delegated"}""";
        var proof = await CreateSigningService().SignDelegatedAsync(request.Id,
            new OHPP.Protocol.Models.DecisionInfo { SelectedOption = "fri", Timestamp = resolved }, delegateId);
        Assert.NotNull(proof.Value);
        var record = new ParticipationRecord
        {
            RequestId = request.Id, UserId = request.UserId, Status = request.Status, AppId = request.AppId,
            AppName = "Example", ActionSummary = request.ActionSummary, Type = request.Type,
            ResolutionMethod = "Delegated", ResolvedAt = resolved, DecisionPayload = decision, AttestationPayload = proof.Value
        };
        SetUser(controller, request.UserId);
        records.GetByRequestIdAsync(request.Id).Returns(record);
        records.GetByUserIdAsync(request.UserId, 1, 20).Returns(new PagedResult<ParticipationRecord>
            { Items = [record], Page = 1, PageSize = 20, TotalCount = 1 });
        requests.GetByIdAsync(request.Id).Returns(request);
        requests.GetHistoryRequestsAsync(request.UserId, Arg.Is<Guid[]>(ids => ids.Single() == request.Id))
            .Returns(new Dictionary<Guid, PendingRequest> { [request.Id] = request });

        var item = Assert.Single(Body(await controller.GetHistory()).GetProperty("items").EnumerateArray());
        var detail = Body(await controller.GetHistoryDetail(request.Id));
        foreach (var entry in new[] { item, detail })
        {
            Assert.Equal("Delegated", entry.GetProperty("resolutionMethod").GetString());
            Assert.Equal(resolved, entry.GetProperty("resolvedAt").GetDateTimeOffset());
            Assert.False(entry.TryGetProperty("answerSummary", out _));
            Assert.False(entry.TryGetProperty("attestationPayload", out _));
            Assert.False(entry.TryGetProperty("decisionPayload", out _));
        }
        Assert.Equal(decision, record.DecisionPayload);
        Assert.Equal(proof.Value, record.AttestationPayload);
    }

    [Theory]
    [InlineData("Select", """{"selectedOption":"fri"}""", "Friday")]
    [InlineData("Select", """{"decision":"sat"}""", "Saturday")]
    [InlineData("Multiselect", """{"selectedOptions":["sat","fri"]}""", "Saturday, Friday")]
    [InlineData("Select", """{"selectedOption":"Private unknown"}""", null)]
    [InlineData("Multiselect", """{"selectedOptions":["fri","unknown"]}""", null)]
    [InlineData("Select", """{"selectedOption":"fri","value":"Private"}""", null)]
    [InlineData("Text", """{"value":"Private text"}""", null)]
    [InlineData("Select", "Private malformed", null)]
    [InlineData("Select", """{"SelectedOption":"fri"}""", null)]
    [InlineData("Select", """{"selectedOption":"sat","selectedOption":"fri"}""", null)]
    [InlineData("Select", """{"selectedOption":"sat","sensitive":true}""", null)]
    [InlineData("Select", """{"selectedOption":"fri"}""", null, "masked")]
    [InlineData("Select", """{"selectedOption":"fri"}""", null, "sensitive")]
    [InlineData("Select", """{"selectedOption":"fri"}""", null, "secret")]
    [InlineData("Select", """{"selectedOption":"fri"}""", null, "protected")]
    [InlineData("Select", """{"selectedOption":"fri"}""", null, "device")]
    [InlineData("Select", """{"selectedOption":"fri"}""", null, "missing")]
    public async Task History_UsesOnlyRetainedPublicChoices(string type, string decision, string? expected, string? restriction = null)
    {
        var requests = Substitute.For<IPendingRequestRepository>();
        var records = Substitute.For<IParticipationRecordRepository>();
        var controller = new PortalController(null!, null!, null!, requests, records, null!, null!, null!, null!);
        var request = new PendingRequest
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), AppRegistrationId = Guid.NewGuid(),
            AppId = "example.test", Status = "Resolved", Type = type, ActionSummary = "Choose",
            RequiresDevice = restriction == "device",
            RequestPayload = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["type"] = type.ToLowerInvariant(),
                ["options"] = new[] { new { key = "fri", label = "Friday" }, new { key = "sat", label = "Saturday" } },
                [restriction ?? "other"] = true
            })
        };
        var record = new ParticipationRecord
        {
            Id = Guid.NewGuid(), RequestId = request.Id, UserId = request.UserId, AppRegistrationId = request.AppRegistrationId,
            Status = request.Status, AppId = request.AppId, AppName = "Example", Type = type, ActionSummary = request.ActionSummary,
            DecisionPayload = decision, AttestationPayload = "Private raw proof", ResolutionMethod = "Device",
            ResolvedAt = DateTimeOffset.UtcNow, ResolvingDeviceId = Guid.NewGuid()
        };
        SetUser(controller, request.UserId);
        records.GetByRequestIdAsync(request.Id).Returns(record);
        records.GetByUserIdAsync(request.UserId, 1, 20).Returns(new PagedResult<ParticipationRecord>
            { Items = [record], Page = 1, PageSize = 20, TotalCount = 1 });
        if (restriction != "missing")
        {
            requests.GetByIdAsync(request.Id).Returns(request);
            requests.GetHistoryRequestsAsync(request.UserId, Arg.Is<Guid[]>(ids => ids.Single() == request.Id))
                .Returns(new Dictionary<Guid, PendingRequest> { [request.Id] = request });
        }

        var detail = Body(await controller.GetHistoryDetail(request.Id));
        var item = Assert.Single(Body(await controller.GetHistory()).GetProperty("items").EnumerateArray());
        foreach (var entry in new[] { detail, item })
        {
            Assert.DoesNotContain("Private ", entry.GetRawText());
            Assert.False(entry.TryGetProperty("attestationPayload", out _));
            Assert.False(entry.TryGetProperty("decisionPayload", out _));
            Assert.Equal(expected, entry.TryGetProperty("answerSummary", out var summary) ? summary.GetString() : null);
            Assert.Equal(record.ResolvingDeviceId, entry.GetProperty("resolvingDeviceId").GetGuid());
        }
        Assert.Equal(decision, record.DecisionPayload);
        Assert.Equal("Private raw proof", record.AttestationPayload);
    }

    private static JsonElement Body(IActionResult result) => JsonSerializer.SerializeToElement(
        Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task HistoryDetail_PreservesMatchingProviderEvidenceOnlyForPublicChoices()
    {
        var requests = Substitute.For<IPendingRequestRepository>();
        var records = Substitute.For<IParticipationRecordRepository>();
        var controller = new PortalController(null!, null!, null!, requests, records, null!, null!, null!, null!);
        var id = Guid.NewGuid();
        var service = CreateSigningService();
        const string decision = """{"decision":"deny"}""";
        var proof = await service.CounterSignAsync(decision, "device-signature", "device", boundRequestId: id);
        var record = new ParticipationRecord
        {
            UserId = Guid.NewGuid(), RequestId = id, AppId = "test", AppName = "test", ActionSummary = "Choose",
            Status = "Resolved", Type = "Select", DecisionPayload = decision, AttestationPayload = proof.Value
        };
        var request = new PendingRequest
        {
            Id = id, UserId = record.UserId, AppId = record.AppId, ActionSummary = record.ActionSummary,
            Type = record.Type, Status = record.Status,
            RequestPayload = """{"type":"select","options":[{"key":"deny","label":"Decline"}]}"""
        };
        SetUser(controller, record.UserId);
        records.GetByRequestIdAsync(id).Returns(record);
        requests.GetByIdAsync(id).Returns(request);

        var detail = Assert.IsType<OkObjectResult>(await controller.GetHistoryDetail(id));
        Assert.NotNull(proof.Value);
        Assert.Equal(proof.Value, Assert.IsType<HistoryEntry>(detail.Value).AttestationPayload);
        request.RequestPayload = request.RequestPayload.Insert(1, "\"masked\":true,");
        var hidden = Assert.IsType<OkObjectResult>(await controller.GetHistoryDetail(id));
        Assert.Null(Assert.IsType<HistoryEntry>(hidden.Value).AttestationPayload);
        Assert.Equal(proof.Value, record.AttestationPayload);
        SetUser(controller, Guid.NewGuid());
        Assert.IsType<NotFoundResult>(await controller.GetHistoryDetail(id));
    }

    private static CounterSigningService CreateSigningService()
    {
        var keys = Substitute.For<IKeyStore>();
        keys.GetActiveKeyAsync().Returns(new SigningKey
            { KeyId = "provider", Algorithm = "ES256", PublicKeyPem = "public", PrivateKeyPem = "encrypted" });
        var signer = Substitute.For<ISigner>();
        signer.Sign(Arg.Any<string>(), Arg.Any<string>()).Returns("provider-signature");
        return new CounterSigningService(keys, signer, Substitute.For<IKeyEncryptor>(), Substitute.For<IClock>());
    }

    private static void SetUser(ControllerBase controller, Guid userId)
    {
        var context = new DefaultHttpContext();
        context.SetAuthenticatedPrincipal(new AuthenticatedPrincipal
        {
            UserId = userId, TokenType = TokenType.IdentityProvider
        });
        controller.ControllerContext = new ControllerContext { HttpContext = context };
    }
}
