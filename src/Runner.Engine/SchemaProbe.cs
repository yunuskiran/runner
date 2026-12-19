using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>Schema probes read at most one row to prove a table and its mapped columns exist.</summary>
public static class SchemaProbe
{
    /// <summary>The entity's rows ordered by primary key, so a following Take(1) is a deterministic, warning-free row limit.</summary>
    public static IQueryable<T> Ordered<T>(DbContext db) where T : class
    {
        var key = db.Model.FindEntityType(typeof(T))?.FindPrimaryKey()?.Properties
            ?? throw new InvalidOperationException($"{typeof(T).Name} has no primary key");
        var row = Expression.Parameter(typeof(T), "x");
        var property = typeof(EF).GetMethod(nameof(EF.Property))!.MakeGenericMethod(typeof(object));
        IQueryable<T> query = db.Set<T>().AsNoTracking();
        for (var i = 0; i < key.Count; i++)
        {
            var selector = Expression.Lambda<Func<T, object>>(Expression.Call(property, row, Expression.Constant(key[i].Name)), row);
            query = i == 0 ? query.OrderBy(selector) : ((IOrderedQueryable<T>)query).ThenBy(selector);
        }
        return query;
    }

    /// <summary><see cref="Ordered{T}"/> for a DbSet, keeping call sites short.</summary>
    public static IQueryable<T> Probe<T>(this DbSet<T> set, DbContext db) where T : class => Ordered<T>(db);
}
