namespace PayBridge.PaymentApi.Application.Common;

/// <summary>One page of a list response.</summary>
public sealed class PagedResult<T>
{
    public IReadOnlyList<T> Items { get; set; } = [];
    public int Page { get; set; }
    public int PageSize { get; set; }
    public long TotalCount { get; set; }
    public int TotalPages { get; set; }
    public bool HasNextPage { get; set; }
}

/// <summary>Builds <see cref="PagedResult{T}"/> and fills in the page counts.</summary>
public static class PagedResults
{
    public static PagedResult<T> Create<T>(IReadOnlyList<T> items, int page, int pageSize, long totalCount)
    {
        var totalPages = pageSize == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)pageSize);
        return new PagedResult<T>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
            TotalPages = totalPages,
            HasNextPage = page < totalPages
        };
    }
}
