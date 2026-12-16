using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using OHPP.Domain.Attestation;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Domain.Registration;
using OHPP.Domain.Shared;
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
        var conditions = new[] { new ConditionDto("category", "equals", "changes") };
        var choice = new CreateRuleRequest("Choose yes", "app.test", "none", true, "yes", null, true, conditions);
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
            Status = "Pending", AppId = "example.test", ActionSummary = "Choose", Type = "Select",
            RequestPayload = """{"action":{"category":"selected"},"options":[{"key":"yes","label":"Yes"}]}""",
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

        var grant = Assert.IsType<ObjectResult>(await controller.WebDelegate(request.Id,
            new WebDelegateRequest(Guid.NewGuid())));
        var decision = Assert.IsType<ObjectResult>(await controller.WebResolve(request.Id,
            new WebResolveRequest("yes", null, null)));
        Assert.Equal(403, grant.StatusCode);
        Assert.Equal(403, decision.StatusCode);
        Assert.Empty(signer.ReceivedCalls());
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
