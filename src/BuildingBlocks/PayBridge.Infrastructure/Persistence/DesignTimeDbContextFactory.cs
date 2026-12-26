using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace PayBridge.Infrastructure.Persistence;

/// <summary>Used only by <c>dotnet ef migrations</c>.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<PayBridgeDbContext>
{
    public PayBridgeDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PayBridgeDbContext>();
        PersistenceExtensions.ConfigureNpgsql(options,
            "Host=localhost;Port=5434;Database=paybridge;Username=paybridge;Password=paybridge");
        return new PayBridgeDbContext(options.Options);
    }
}
