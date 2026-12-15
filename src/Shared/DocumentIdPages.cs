using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace FluxIndex.Storage.Shared;

/// <summary>
/// Lists the distinct document ids of a relational store a page at a time. Compiled into each EF-backed storage package.
/// </summary>
internal static class DocumentIdPages
{
    /// <summary>Ids read per query.</summary>
    internal const int PageSize = 1_000;

    /// <summary>
    /// Every page is read to its end and its context closed before an id is handed out, and the next page starts after the
    /// last id rather than at an offset: the caller may delete documents on the way without holding the store's
    /// connection or skipping ids. The comparison and the order are both the database's, so they agree.
    /// </summary>
    public static async IAsyncEnumerable<string> ReadAsync<TContext>(
        Func<CancellationToken, Task<TContext>> openAsync,
        Func<TContext, IQueryable<string>> documentIds,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TContext : DbContext
    {
        string? last = null;
        List<string> page;
        do
        {
            await using (var context = await openAsync(cancellationToken))
            {
                var ids = documentIds(context);
                if (last is { } after)
                {
#pragma warning disable CA1309 // Translated to SQL's ">": the StringComparison overloads are not translatable.
                    ids = ids.Where(id => string.Compare(id, after) > 0);
#pragma warning restore CA1309
                }

                page = await ids.Distinct().OrderBy(id => id).Take(PageSize).ToListAsync(cancellationToken);
            }

            foreach (var id in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return id;
            }

            last = page.LastOrDefault();
        }
        while (page.Count == PageSize);
    }
}
