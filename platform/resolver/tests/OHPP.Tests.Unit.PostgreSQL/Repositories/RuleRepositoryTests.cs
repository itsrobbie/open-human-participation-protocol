using Microsoft.EntityFrameworkCore;
using Npgsql;
using OHPP.Domain.Participation;
using OHPP.Infrastructure.PostgreSQL.Repositories;

namespace OHPP.Tests.Unit.PostgreSQL.Repositories;

public sealed class RuleRepositoryTests
{
    [Fact]
    public async Task ConcurrentSave_RecoversThePersistedChoiceOnPrimaryKeyConflict()
    {
        using var db = TestDbContextFactory.Create();
        var repository = new RuleRepository(db);
        var id = Guid.NewGuid();
        var user = Guid.NewGuid();
        ParticipationRule Choice() => new()
        {
            Id = id, UserId = user, Name = "Answer", AppId = "app.test",
            Priority = 1, AuthLevel = "none", AutoRespondEnabled = true, AutoRespondOption = "yes",
            Conditions = [new RuleCondition { Id = Guid.NewGuid(), Field = "category", Operator = "equals", Value = "orders" }]
        };

        var winner = await repository.CreateAsync(Choice());
        db.ChangeTracker.Clear();
        db.SavingChanges += (_, _) => throw new DbUpdateException("Duplicate key",
            new PostgresException("Duplicate", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation,
                constraintName: "PK_participation_rules"));

        var replay = await repository.CreateAsync(Choice());

        Assert.Equal(Assert.Single(winner.Conditions).Id, Assert.Single(replay.Conditions).Id);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task Disable_DoesNotCommitAnIntermediateRuleWithoutItsCategory()
    {
        using var db = TestDbContextFactory.Create();
        var repository = new RuleRepository(db);
        var rule = new ParticipationRule
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Answer", AppId = "app.test",
            Priority = 1, AuthLevel = "none", AutoRespondEnabled = true, AutoRespondOption = "yes",
            Conditions = [Category()]
        };
        await repository.CreateAsync(rule);
        var commits = 0;
        db.SavedChanges += (_, _) => commits++;
        rule.Enabled = false;
        rule.Conditions = [Category()];
        await repository.UpdateAsync(rule);

        Assert.Equal(1, commits);
        db.ChangeTracker.Clear();
        var saved = await repository.GetByIdAsync(rule.Id);
        Assert.NotNull(saved);
        Assert.False(saved.Enabled);
        Assert.Equal("changes", Assert.Single(saved.Conditions).Value);

        static RuleCondition Category() => new()
        {
            Id = Guid.NewGuid(), Field = "category", Operator = "equals", Value = "changes"
        };
    }
}
