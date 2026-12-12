using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Onion.DataAccess.Repositories.Abstract;
using Onion.Domain.Warehouses;

namespace Onion.DataAccess.Repositories.Concrete
{
    public class InventoryRepository : GenericRepository<Inventory>, IInventoryRepository
    {
        public InventoryRepository(OnionDbContext context) : base(context) { }

        public async Task<Inventory?> GetByProductAndWarehouseAsync(int productId, int warehouseId)
        {
            return await _context.Set<Inventory>().AsNoTracking().FirstOrDefaultAsync(i => i.ProductId == productId && i.WarehouseId == warehouseId);
        }

        public async Task<bool> TryIncreaseStockAsync(int productId, int warehouseId, int companyId, decimal quantity, string performedBy)
        {
            if (productId <= 0 || warehouseId <= 0 || companyId <= 0 || quantity <= 0)
                return false;

            var productExists = await _context.Products.AnyAsync(p => p.Id == productId && p.CompanyId == companyId);
            var warehouseExists = await _context.Warehouses.AnyAsync(w =>
                w.Id == warehouseId && w.CompanyId == companyId && w.Active && !w.IsDeleted);
            if (!productExists || !warehouseExists)
                return false;

            await _context.Database.ExecuteSqlInterpolatedAsync($@"
                INSERT INTO ""Inventories""
                    (""ProductId"", ""WarehouseId"", ""Quantity"", ""CompanyId"", ""CreationDate"", ""Active"", ""IsDeleted"", ""CreateBy"", ""ModifiedBy"")
                VALUES ({productId}, {warehouseId}, {quantity}, {companyId}, CURRENT_TIMESTAMP, TRUE, FALSE, {performedBy}, {performedBy})
                ON CONFLICT (""CompanyId"", ""ProductId"", ""WarehouseId"")
                DO UPDATE SET
                    ""Quantity"" = ""Inventories"".""Quantity"" + EXCLUDED.""Quantity"",
                    ""ModificationDate"" = CURRENT_TIMESTAMP,
                    ""ModifiedBy"" = EXCLUDED.""ModifiedBy"";");

            return true;
        }

        public async Task<bool> TryReduceStockAsync(int productId, int warehouseId, decimal quantity, bool allowNegativeStock = false)
        {
            if (productId <= 0 || warehouseId <= 0 || quantity <= 0)
                return false;

            var query = _context.Set<Inventory>()
                .Where(i => i.ProductId == productId && i.WarehouseId == warehouseId)
                .Where(i => _context.Products.Any(p => p.Id == i.ProductId && p.CompanyId == i.CompanyId && !p.IsDeleted))
                .Where(i => _context.Warehouses.Any(w => w.Id == i.WarehouseId && w.CompanyId == i.CompanyId && w.Active && !w.IsDeleted))
                .AsQueryable();

            if (!allowNegativeStock)
            {
                query = query.Where(i => i.Quantity >= quantity);
            }

            if (!_context.IsGlobalTenantAccess)
            {
                if (!_context.TenantCompanyId.HasValue)
                    throw new System.InvalidOperationException("Tenant company id missing for multi-tenant operation.");

                var companyId = _context.TenantCompanyId.Value;
                query = query.Where(i => i.CompanyId == companyId);
            }

            if (!_context.Database.IsRelational())
            {
                var inv = await query.FirstOrDefaultAsync();
                if (inv == null) return false;
                inv.Quantity -= quantity;
                await _context.SaveChangesAsync();
                return true;
            }

            var affected = await query
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Quantity, i => i.Quantity - quantity));

            return affected > 0;
        }
    }
}
