namespace AiReceptionist.Api.Common;

public static class Paging
{
    private const int MaxPage = 100_000;

    /// <summary>Keeps a client's page number where the OFFSET arithmetic stays valid: zero or a
    /// negative page makes the OFFSET negative, which the database rejects, and a huge one overflowed the multiplication.</summary>
    public static int Page(int page) => Math.Clamp(page, 1, MaxPage);
}
