namespace Lurp.Storage;

/// <summary>
///     Why a page of a paged read ended before the last item: the values of
///     <c>page.page_end</c> on every paged response. The last page carries null instead.
/// </summary>
public static class PageEnds
{
    /// <summary>The item limit of the request ended the page.</summary>
    public const string Limit = "limit";

    /// <summary>The byte cap of the page ended it (see <c>PageByteCap</c>).</summary>
    public const string Size = "size";

    public const string SourceCap = "source_cap";

    public const string Truncated = "truncated";
}
