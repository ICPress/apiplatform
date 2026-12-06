namespace apiplatform.Utils;

public static class GuestQuotaPolicy
{
    public const int Limit = 5;
    // Call while holding the guest/month row lock. Return whether the listing
    // is allowed and whether the caller needs to persist the modified list.
    public static (bool Allowed, bool Added) Record(List<long> ids, long tickerId)
    {
        if (ids.Contains(tickerId)) return (true, false);
        if (ids.Count >= Limit) return (false, false);
        ids.Add(tickerId);
        return (true, true);
    }
}
