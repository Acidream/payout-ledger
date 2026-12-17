namespace PayoutLedger.Domain;

/// <summary>The one rule every status change follows: a retry is a no-op, any other change is refused.</summary>
internal static class StatusChange
{
    /// <summary>
    /// True if <paramref name="current"/> may become <paramref name="target"/>, false if it already
    /// is (a retry). Throws if it is neither <paramref name="target"/> nor <paramref name="from"/>.
    /// </summary>
    public static bool IsDue<T>(T current, T from, T target, string what) where T : struct, Enum
    {
        if (EqualityComparer<T>.Default.Equals(current, target))
            return false;
        if (!EqualityComparer<T>.Default.Equals(current, from))
            throw new DomainException($"{what} is {current} and cannot become {target}.");
        return true;
    }
}
