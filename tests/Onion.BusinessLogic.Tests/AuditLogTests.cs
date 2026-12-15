using Microsoft.EntityFrameworkCore;
using Moq;
using Onion.Common.Services;
using Onion.DataAccess;
using Onion.Domain;
using Xunit;

namespace Onion.BusinessLogic.Tests;

public sealed class AuditLogTests
{
    [Fact]
    public async Task SaveChangesAsync_StoresGeneratedEntityIdInAuditLog()
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.CompanyId).Returns(1);
        currentUser.SetupGet(user => user.UserId).Returns(7);
        var options = new DbContextOptionsBuilder<OnionDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new OnionDbContext(options, currentUserService: currentUser.Object);
        var customer = new Customer { CompanyId = 1, Name = "Pilot customer" };
        db.Customers.Add(customer);

        await db.SaveChangesAsync();

        var auditLog = await db.AuditLogs.SingleAsync(log =>
            log.CompanyId == 1 &&
            log.Entity == nameof(Customer));
        Assert.Equal(customer.Id, auditLog.EntityId);
    }
}
