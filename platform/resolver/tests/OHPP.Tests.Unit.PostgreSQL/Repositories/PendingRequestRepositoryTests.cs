using FluentAssertions;
using OHPP.Domain.Auth;
using OHPP.Domain.Participation;
using OHPP.Infrastructure.PostgreSQL.Repositories;

namespace OHPP.Tests.Unit.PostgreSQL.Repositories;

public sealed class PendingRequestRepositoryTests
{
    private static PendingRequest CreateRequest(
        Guid? id = null,
        Guid? userId = null,
        Guid? appRegId = null,
        string status = "Pending",
        DateTimeOffset? expiresAt = null,
        Device? requiredDevice = null,
        string? requiredDeviceType = null)
    {
        return new PendingRequest
        {
            Id = id ?? Guid.NewGuid(),
            AppRegistrationId = appRegId ?? Guid.NewGuid(),
            UserId = userId ?? Guid.NewGuid(),
            Status = status,
            RequestPayload = """{"type":"select","options":[]}""",
            AppId = "bank.example.com",
            ActionSummary = "Approve transfer",
            Type = "select",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt,
            RequiresDevice = requiredDevice is not null,
            RequiredDeviceId = requiredDevice?.Id,
            RequiredDeviceType = requiredDeviceType,
            RequiredDevicePublicKey = requiredDevice?.PublicKey
        };
    }

    [Fact]
    public async Task CreateAsync_ValidRequest_PersistsAndReturns()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var request = CreateRequest();
        var result = await sut.CreateAsync(request);

        result.Should().NotBeNull();
        result.Id.Should().Be(request.Id);

        var persisted = await ctx.PendingRequests.FindAsync(request.Id);
        persisted.Should().NotBeNull();
        persisted!.ActionSummary.Should().Be("Approve transfer");
    }

    [Fact]
    public async Task GetByIdAsync_Existing_Returns()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var request = CreateRequest();
        ctx.PendingRequests.Add(request);
        await ctx.SaveChangesAsync();

        var result = await sut.GetByIdAsync(request.Id);

        result.Should().NotBeNull();
        result!.AppId.Should().Be("bank.example.com");
    }

    [Fact]
    public async Task GetByIdAsync_NonExistent_ReturnsNull()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var result = await sut.GetByIdAsync(Guid.NewGuid());

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetByIdForAppAsync_MatchingApp_Returns()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var appRegId = Guid.NewGuid();
        var request = CreateRequest(appRegId: appRegId);
        ctx.PendingRequests.Add(request);
        await ctx.SaveChangesAsync();

        var result = await sut.GetByIdForAppAsync(request.Id, appRegId);

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task GetByIdForAppAsync_WrongApp_ReturnsNull()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var request = CreateRequest(appRegId: Guid.NewGuid());
        ctx.PendingRequests.Add(request);
        await ctx.SaveChangesAsync();

        var result = await sut.GetByIdForAppAsync(request.Id, Guid.NewGuid());

        result.Should().BeNull();
    }

    [Fact]
    public async Task HistoryLookup_OnlyReadsRequestedOrdinaryRowsForOwner()
    {
        using var ctx = TestDbContextFactory.Create();
        var row = CreateRequest(status: "Resolved");
        var other = CreateRequest(status: "Resolved");
        var outsidePage = CreateRequest(userId: row.UserId);
        var restricted = CreateRequest(userId: row.UserId, requiredDevice: new Device
        {
            Id = Guid.NewGuid(), Name = "Phone", DeviceType = "ios", DeviceToken = "test"
        });
        ctx.PendingRequests.AddRange(row, other, outsidePage, restricted);
        await ctx.SaveChangesAsync();

        var result = await new PendingRequestRepository(ctx).GetHistoryRequestsAsync(
            row.UserId, [row.Id, other.Id, restricted.Id]);

        result.Keys.Should().Equal(row.Id);
    }

    [Fact]
    public async Task GetPendingByUserIdAsync_ReturnsOnlyPendingForUser()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var userId = Guid.NewGuid();
        ctx.PendingRequests.AddRange(
            CreateRequest(userId: userId, status: "Pending"),
            CreateRequest(userId: userId, status: "Resolved"),
            CreateRequest(userId: userId, status: "Pending"),
            CreateRequest(userId: Guid.NewGuid(), status: "Pending")
        );
        await ctx.SaveChangesAsync();

        var result = await sut.GetPendingByUserIdAsync(userId);

        result.Should().HaveCount(2);
        result.Should().OnlyContain(r => r.UserId == userId && r.Status == "Pending");
    }

    [Fact]
    public async Task GetExpiredPendingAsync_ReturnsExpiredPendingRequests()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var now = DateTimeOffset.UtcNow;
        ctx.PendingRequests.AddRange(
            CreateRequest(status: "Pending", expiresAt: now.AddMinutes(-5)),
            CreateRequest(status: "Pending", expiresAt: now.AddMinutes(5)),
            CreateRequest(status: "Resolved", expiresAt: now.AddMinutes(-5)),
            CreateRequest(status: "Pending", expiresAt: null)
        );
        await ctx.SaveChangesAsync();

        var result = await sut.GetExpiredPendingAsync(now);

        result.Should().HaveCount(1);
        result[0].Status.Should().Be("Pending");
        result[0].ExpiresAt.Should().BeBefore(now);
    }

    [Fact]
    public async Task UpdateStatusAsync_ExistingRequest_UpdatesStatusAndResolvedAt()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var request = CreateRequest(status: "Pending");
        ctx.PendingRequests.Add(request);
        await ctx.SaveChangesAsync();

        var resolvedAt = DateTimeOffset.UtcNow;
        await sut.UpdateStatusAsync(request.Id, "resolved", resolvedAt);

        var persisted = await ctx.PendingRequests.FindAsync(request.Id);
        persisted!.Status.Should().Be("resolved");
        persisted.ResolvedAt.Should().Be(resolvedAt);
    }

    [Fact]
    public async Task TryResolveAsync_PendingRequest_TransitionsOnce()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);
        var request = CreateRequest(status: "Pending");
        ctx.PendingRequests.Add(request);
        await ctx.SaveChangesAsync();

        var first = await sut.TryUpdateStatusAsync(request.Id, "Pending", "Resolved", DateTimeOffset.UtcNow);
        var second = await sut.TryUpdateStatusAsync(request.Id, "Pending", "Resolved", DateTimeOffset.UtcNow);

        first.Should().BeTrue();
        second.Should().BeFalse();
    }

    [Fact]
    public async Task TryResolveAsync_ResolvedRequest_ReturnsFalseWithoutMutation()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);
        var originalResolvedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var request = CreateRequest(status: "Resolved");
        request.ResolvedAt = originalResolvedAt;
        ctx.PendingRequests.Add(request);
        await ctx.SaveChangesAsync();

        var transitioned = await sut.TryUpdateStatusAsync(
            request.Id, "Pending", "Resolved", DateTimeOffset.UtcNow);

        transitioned.Should().BeFalse();
        request.ResolvedAt.Should().Be(originalResolvedAt);
    }

    [Fact]
    public async Task Delegation_StoresOneGrantAndOneTerminalRecord()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);
        var now = DateTimeOffset.UtcNow;
        var request = await sut.CreateAsync(CreateRequest(expiresAt: now.AddMinutes(1)));
        var delegateUserId = Guid.NewGuid();
        var replacement = Guid.NewGuid();

        (await sut.TryDelegateAsync(request.Id, request.UserId, delegateUserId, now)).Should().BeTrue();
        (await sut.TryDelegateAsync(request.Id, request.UserId, replacement, now)).Should().BeFalse();
        (await sut.TryUpdateStatusAsync(request.Id, "Pending", "Resolved", now)).Should().BeFalse();
        (await sut.GetDelegatedPendingAsync(delegateUserId, now)).Should().ContainSingle(r => r.Id == request.Id);
        (await sut.GetDelegatedPendingAsync(replacement, now)).Should().BeEmpty();

        var completion = new ParticipationRecord
        {
            Id = Guid.NewGuid(), RequestId = request.Id, UserId = request.UserId,
            AppRegistrationId = request.AppRegistrationId, AppId = request.AppId, AppName = request.AppId,
            ActionSummary = request.ActionSummary, Type = request.Type, Status = "Resolved",
            CreatedAt = request.CreatedAt, ResolvedAt = now
        };

        (await sut.TryCompleteAsync(completion, replacement, now)).Should().BeFalse();
        (await sut.TryCompleteAsync(completion, delegateUserId, now.AddMinutes(1))).Should().BeFalse();
        ctx.ParticipationRecords.Should().BeEmpty();
        (await sut.TryCompleteAsync(completion, delegateUserId, now)).Should().BeTrue();
        (await sut.TryCompleteAsync(completion, delegateUserId, now)).Should().BeFalse();
        ctx.ParticipationRecords.Should().ContainSingle(r => r.Id == completion.Id);
        (await sut.GetByIdAsync(request.Id))!.Status.Should().Be("Resolved");
        (await sut.GetDelegatedPendingAsync(delegateUserId, now)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)] // Existing iOS-only binding, before device type was stored.
    [InlineData("ios")]
    [InlineData("cli")]
    public async Task RequiredDevice_CommitChecksCurrentEnrollmentAndKeepsGrantUnavailable(string? pinnedType)
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);
        var now = DateTimeOffset.UtcNow;
        var device = new Device
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Test device", DeviceType = pinnedType ?? "ios",
            DeviceToken = "test-device-token", IsActive = true, KeyAlgorithm = "ES256", PublicKey = "current-key"
        };
        ctx.Devices.Add(device);
        var request = await sut.CreateAsync(CreateRequest(userId: device.UserId, expiresAt: now.AddMinutes(1),
            requiredDevice: device, requiredDeviceType: pinnedType));

        var completion = new ParticipationRecord
        {
            Id = Guid.NewGuid(), RequestId = request.Id, UserId = request.UserId,
            AppRegistrationId = request.AppRegistrationId, AppId = request.AppId, AppName = request.AppId,
            ActionSummary = request.ActionSummary, Type = request.Type, Status = "Resolved",
            CreatedAt = request.CreatedAt, ResolvedAt = now, ResolutionMethod = "Device", ResolvingDeviceId = device.Id
        };
        (await sut.TryDelegateAsync(request.Id, request.UserId, Guid.NewGuid(), now)).Should().BeFalse();

        device.IsActive = false;
        await ctx.SaveChangesAsync();
        (await sut.TryCompleteAsync(completion, null, now)).Should().BeFalse();

        device.IsActive = true;
        device.PublicKey = "replacement-key";
        await ctx.SaveChangesAsync();
        (await sut.TryCompleteAsync(completion, null, now)).Should().BeFalse();
        ctx.ParticipationRecords.Should().BeEmpty();

        device.PublicKey = request.RequiredDevicePublicKey;
        device.DeviceType = pinnedType == "cli" ? "ios" : "cli";
        await ctx.SaveChangesAsync();
        (await sut.TryCompleteAsync(completion, null, now)).Should().BeFalse();

        device.DeviceType = pinnedType ?? "ios";
        await ctx.SaveChangesAsync();
        (await sut.TryCompleteAsync(completion, null, now)).Should().BeTrue();
        ctx.ParticipationRecords.Should().ContainSingle();
    }

    [Fact]
    public async Task CancelAllForAppRegistrationAsync_CancelsPendingOnly()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var appRegId = Guid.NewGuid();
        ctx.PendingRequests.AddRange(
            CreateRequest(appRegId: appRegId, status: "Pending"),
            CreateRequest(appRegId: appRegId, status: "Pending"),
            CreateRequest(appRegId: appRegId, status: "Resolved"),
            CreateRequest(appRegId: Guid.NewGuid(), status: "Pending")
        );
        await ctx.SaveChangesAsync();

        await sut.CancelAllForAppRegistrationAsync(appRegId);

        var remaining = ctx.PendingRequests
            .Where(r => r.AppRegistrationId == appRegId && r.Status == "Pending")
            .ToList();
        remaining.Should().BeEmpty();

        var cancelled = ctx.PendingRequests
            .Where(r => r.AppRegistrationId == appRegId && r.Status == "Cancelled")
            .ToList();
        cancelled.Should().HaveCount(2);
    }

    [Fact]
    public async Task CountPendingByUserIdAsync_ReturnsCorrectCount()
    {
        using var ctx = TestDbContextFactory.Create();
        var sut = new PendingRequestRepository(ctx);

        var userId = Guid.NewGuid();
        ctx.PendingRequests.AddRange(
            CreateRequest(userId: userId, status: "Pending"),
            CreateRequest(userId: userId, status: "Pending"),
            CreateRequest(userId: userId, status: "Resolved"),
            CreateRequest(userId: Guid.NewGuid(), status: "Pending")
        );
        await ctx.SaveChangesAsync();

        var count = await sut.CountPendingByUserIdAsync(userId);

        count.Should().Be(2);
    }
}
