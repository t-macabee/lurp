using Microsoft.EntityFrameworkCore;

namespace ExtractorGate.App;

public class IncludeOrder
{
    public int Id { get; set; }
    public IncludeCustomer Customer { get; set; } = null!;
}

public class IncludeCustomer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public class IncludeInvoice
{
    public int Id { get; set; }
    public string Customer { get; set; } = "";
}

public static class IncludeShapes
{
    public static IQueryable<IncludeOrder> ByExtension(IQueryable<IncludeOrder> source) =>
        source.Include("Customer");

    public static IQueryable<IncludeOrder> ByStatic(IQueryable<IncludeOrder> source) =>
        EntityFrameworkQueryableExtensions.Include(source, "Customer");
}
