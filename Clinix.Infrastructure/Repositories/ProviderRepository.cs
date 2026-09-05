using Clinix.Domain.Entities;
using Clinix.Domain.Interfaces;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Repositories;

public sealed class ProviderRepository : IProviderRepository
    {
    private readonly ClinixDbContext _db;
    public ProviderRepository(ClinixDbContext db) => _db = db;

    public Task<Provider?> GetByIdAsync(long id, CancellationToken ct = default) =>
        _db.Providers.FirstOrDefaultAsync(p => p.Id == id, ct);

    /// <summary>
    /// Keyword search over provider name, specialty and symptom tags.
    /// Filtering runs in SQL rather than pulling the whole provider table into
    /// memory, so it stays usable as the directory grows.
    /// </summary>
    public async Task<List<Provider>> SearchAsync(string[] keywords, CancellationToken ct = default)
        {
        var terms = (keywords ?? Array.Empty<string>())
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

        var query = _db.Providers.AsNoTracking();

        if (terms.Count > 0)
            {
            // Built as an OR chain so EF translates it to a single SQL statement.
            var predicate = terms.Aggregate(
                (System.Linq.Expressions.Expression<Func<Provider, bool>>)(p => false),
                (acc, term) =>
                {
                    System.Linq.Expressions.Expression<Func<Provider, bool>> match = p =>
                        EF.Functions.Like(p.Name, $"%{term}%")
                        || EF.Functions.Like(p.Specialty, $"%{term}%")
                        || (p.Tags != null && EF.Functions.Like(p.Tags, $"%{term}%"));

                    return Or(acc, match);
                });

            query = query.Where(predicate);
            }

        return await query.OrderBy(p => p.Name).ToListAsync(ct);
        }

    private static System.Linq.Expressions.Expression<Func<Provider, bool>> Or(
        System.Linq.Expressions.Expression<Func<Provider, bool>> left,
        System.Linq.Expressions.Expression<Func<Provider, bool>> right)
        {
        var parameter = System.Linq.Expressions.Expression.Parameter(typeof(Provider), "p");
        var body = System.Linq.Expressions.Expression.OrElse(
            new ReplaceParameter(parameter).Visit(left.Body)!,
            new ReplaceParameter(parameter).Visit(right.Body)!);

        return System.Linq.Expressions.Expression.Lambda<Func<Provider, bool>>(body, parameter);
        }

    private sealed class ReplaceParameter : System.Linq.Expressions.ExpressionVisitor
        {
        private readonly System.Linq.Expressions.ParameterExpression _parameter;
        public ReplaceParameter(System.Linq.Expressions.ParameterExpression parameter) => _parameter = parameter;

        protected override System.Linq.Expressions.Expression VisitParameter(
            System.Linq.Expressions.ParameterExpression node) => _parameter;
        }

    public Task UpdateAsync(Provider provider, CancellationToken ct = default)
        {
        if (_db.Entry(provider).State == EntityState.Detached)
            _db.Providers.Update(provider);

        return Task.CompletedTask;
        }

    public async Task AddAsync(Provider provider, CancellationToken ct = default)
        => await _db.Providers.AddAsync(provider, ct);
    }
