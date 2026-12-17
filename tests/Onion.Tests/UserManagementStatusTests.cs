using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Onion.BussinesLogic.Services.Concrete;
using Onion.Common.Models.Pagination;
using Onion.DataAccess;
using Onion.DataAccess.Repositories.Abstract;
using Onion.Domain.Users;
using System.Linq.Expressions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Onion.Tests;

public sealed class UserManagementStatusTests
{
    [Fact]
    public async Task List_Classifies_Active_Inactive_And_Deleted_Users()
    {
        var options = new DbContextOptionsBuilder<OnionDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new OnionDbContext(options, currentUserService: new GlobalUserContext());
        db.Users.AddRange(
            CreateUser(1, "active@test.local", active: true, isDeleted: false),
            CreateUser(2, "inactive@test.local", active: false, isDeleted: false),
            CreateUser(3, "deleted@test.local", active: false, isDeleted: true));
        await db.SaveChangesAsync();

        var service = new UserManagementService(
            new TestUserRepository(),
            db,
            new GlobalUserContext(),
            NullLogger<UserManagementService>.Instance,
            config: new ConfigurationBuilder().Build(),
            httpContextAccessor: new Microsoft.AspNetCore.Http.HttpContextAccessor());

        var result = await service.GetPagedAsync(1, 20, null, null, null, null);

        Assert.Equal("active", result.Items.Single(x => x.Id == 1).Status);
        Assert.Equal("inactive", result.Items.Single(x => x.Id == 2).Status);
        Assert.Equal("deleted", result.Items.Single(x => x.Id == 3).Status);
    }

    private static User CreateUser(int id, string email, bool active, bool isDeleted) => new()
    {
        Id = id,
        Email = email,
        UserName = email,
        FirstName = "Test",
        LastName = "User",
        Gender = "M",
        PhoneNumber = string.Empty,
        Active = active,
        IsDeleted = isDeleted
    };

    private sealed class GlobalUserContext : Onion.Common.Services.ICurrentUserService
    {
        public int? CompanyId => null;
        public int? UserId => 1;
        public string? ClerkUserId => "1";
        public string? UserEmail => "admin@test.local";
        public string? UserRole => "SuperAdmin";
        public string? IpAddress => null;
        public string? UserAgent => null;
        public bool IsAuthenticated => true;
        public bool IsGlobalAdministrator => true;
    }

    private sealed class TestUserRepository : IRepository<User>
    {
        public Task<User?> GetByIdAsync(int id) => Task.FromResult<User?>(null);
        public Task<IEnumerable<User>> FindAsync(Expression<Func<User, bool>> predicate) => Task.FromResult<IEnumerable<User>>(Array.Empty<User>());
        public Task<IEnumerable<User>> ListAsync() => Task.FromResult<IEnumerable<User>>(Array.Empty<User>());
        public IQueryable<User> Query() => Array.Empty<User>().AsQueryable();
        public Task<PagedList<User>> GetPagedAsync(int pageNumber, int pageSize) => Task.FromResult(new PagedList<User>(Array.Empty<User>(), pageSize, 0, 0));
        public Task<PagedList<User>> GetPagedAsync(IQueryable<User> query, int pageNumber, int pageSize) => Task.FromResult(new PagedList<User>(query, pageSize, 0, query.Count()));
        public Task AddAsync(User entity) => Task.CompletedTask;
        public void Update(User entity) { }
        public void Remove(User entity) { }
    }
}
