using Microsoft.EntityFrameworkCore;
using Npgsql;
using OHPP.Domain.Participation;

namespace OHPP.Infrastructure.PostgreSQL.Repositories;

public sealed class RuleRepository : IRuleRepository
{
    private readonly AppDbContext _db;

    public RuleRepository(AppDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<ParticipationRule>> GetByUserIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await _db.ParticipationRules
            .Include(r => r.Conditions)
            .Where(r => r.UserId == userId)
            .OrderBy(r => r.Priority)
            .ToListAsync(cancellationToken);
    }

    public async Task<ParticipationRule?> GetByIdAsync(Guid ruleId, CancellationToken cancellationToken = default)
    {
        return await _db.ParticipationRules
            .Include(r => r.Conditions)
            .FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
    }

    public async Task<ParticipationRule> CreateAsync(ParticipationRule rule, CancellationToken cancellationToken = default)
    {
        _db.ParticipationRules.Add(rule);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return rule;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
               { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_participation_rules" })
        {
            // An overlapping retry may have committed after the initial rules read.
            _db.ChangeTracker.Clear();
            var winner = await GetByIdAsync(rule.Id, cancellationToken);
            if (winner is null || winner.UserId != rule.UserId)
                throw;
            return winner;
        }
    }

    public async Task UpdateAsync(ParticipationRule rule, CancellationToken cancellationToken = default)
    {
        // Replace the conditions and rule in one commit. An intermediate
        // enabled rule with no conditions would match every category.
        _db.ChangeTracker.Clear();
        var existingConditions = await _db.RuleConditions
            .Where(c => c.RuleId == rule.Id)
            .ToListAsync(cancellationToken);
        _db.RuleConditions.RemoveRange(existingConditions);
        _db.Entry(rule).State = EntityState.Modified;
        _db.RuleConditions.AddRange(rule.Conditions);

        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid ruleId, CancellationToken cancellationToken = default)
    {
        var rule = await _db.ParticipationRules
            .Include(r => r.Conditions)
            .FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken);

        if (rule is not null)
        {
            _db.RuleConditions.RemoveRange(rule.Conditions);
            _db.ParticipationRules.Remove(rule);
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task ReorderAsync(Guid userId, IReadOnlyList<Guid> ruleIdsInOrder, CancellationToken cancellationToken = default)
    {
        var rules = await _db.ParticipationRules
            .Where(r => r.UserId == userId)
            .ToListAsync(cancellationToken);

        for (var i = 0; i < ruleIdsInOrder.Count; i++)
        {
            var rule = rules.FirstOrDefault(r => r.Id == ruleIdsInOrder[i]);
            if (rule is not null)
            {
                rule.Priority = i + 1;
                rule.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
    }
}
