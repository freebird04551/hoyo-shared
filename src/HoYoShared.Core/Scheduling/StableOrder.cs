namespace HoYoShared.Core;

internal static class StableOrder
{
    // Manifests and SQL results usually arrive in order. Keep the original list in that case.
    public static IReadOnlyList<T> By<T, TKey>(IEnumerable<T> items, Func<T, TKey> key,
        CancellationToken token, IComparer<TKey>? comparer = null)
    {
        token.ThrowIfCancellationRequested();
        var list = items as IReadOnlyList<T> ?? items.ToArray();
        if (list.Count < 2) return list;
        comparer ??= Comparer<TKey>.Default;
        var previous = key(list[0]);
        for (int i = 1; i < list.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var current = key(list[i]);
            if (comparer.Compare(previous, current) > 0)
            {
                if (token.CanBeCanceled) comparer = WithCancellation(comparer, token);
                try { return list.OrderBy(key, comparer).ToArray(); }
                // Array.Sort wraps exceptions thrown by its comparer.
                catch (InvalidOperationException e) when (e.InnerException is OperationCanceledException && token.IsCancellationRequested)
                { throw new OperationCanceledException(token); }
            }
            previous = current;
        }
        return list;
    }

    static IComparer<T> WithCancellation<T>(IComparer<T> order, CancellationToken token) =>
        Comparer<T>.Create((a, b) =>
        {
            token.ThrowIfCancellationRequested();
            return order.Compare(a, b);
        });
}
