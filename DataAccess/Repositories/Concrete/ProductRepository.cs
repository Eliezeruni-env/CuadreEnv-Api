using Microsoft.EntityFrameworkCore;
using Onion.DataAccess.Models;
using Onion.DataAccess.Repositories.Abstract;
using Onion.Common.Models.Pagination;
using Onion.Domain.Products;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Onion.DataAccess.Repositories.Concrete
{
    public class ProductRepository : GenericRepository<Product>, IProductRepository
    {
        public ProductRepository(OnionDbContext context) : base(context)
        {
        }

        public Task<Product?> GetByBarcodeAsync(string barcode)
        {
            if (string.IsNullOrWhiteSpace(barcode))
                return Task.FromResult<Product?>(null);

            var normalizedBarcode = barcode.Trim();
            return _context.Products.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Barcode == normalizedBarcode);
        }

        public async Task<bool> TryIncreaseStockAsync(int productId, decimal quantity)
        {
            if (!_context.TenantCompanyId.HasValue) throw new InvalidOperationException("Tenant company id missing for multi-tenant operation.");
            var companyId = _context.TenantCompanyId.Value;

            var affected = await _context.Products
                .Where(p => p.Id == productId && EF.Property<int>(p, "CompanyId") == companyId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Stock, p => p.Stock + quantity));

            return affected > 0;
        }

        public async Task<bool> TryCommitReservedStockAsync(int productId, decimal quantity)
        {
            if (!_context.TenantCompanyId.HasValue) throw new InvalidOperationException("Tenant company id missing for multi-tenant operation.");
            var companyId = _context.TenantCompanyId.Value;
            var affected = await _context.Products
                .Where(p => p.Id == productId && EF.Property<int>(p, "CompanyId") == companyId
                    && p.Stock >= quantity && p.ReservedStock >= quantity)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Stock, p => p.Stock - quantity)
                    .SetProperty(p => p.ReservedStock, p => p.ReservedStock - quantity));
            return affected > 0;
        }

        public async Task<IEnumerable<Product>> SearchByNameAsync(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return Enumerable.Empty<Product>();
            var q = _dbSet.AsNoTracking().AsQueryable();
            q = q.Where(p => EF.Functions.Like(p.Description, $"%{name}%"));
            return await q.ToListAsync();
        }

        public async Task<IEnumerable<Product>> GetByCategoryAsync(int categoryId)
        {
            return await _dbSet.AsNoTracking().Where(p => p.CategoryId == categoryId).ToListAsync();
        }

        public async Task<Product?> GetWithCategoryAsync(int id)
        {
            // Product entity does not have navigation property for Category in current domain model.
            // Return product; category can be retrieved via CategoryRepository when needed.
            return await _dbSet.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
        }

        public async Task<bool> ExistsByNameAsync(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var n = name.Trim();
            return await _dbSet.AnyAsync(p => p.Description == n);
        }

        public async Task<IEnumerable<Product>> GetLowStockAsync(int threshold)
        {
            // Domain model does not track current stock; use MinimumQuantity as a proxy for low-stock alert.
            return await _dbSet.AsNoTracking().Where(p => p.MinimumQuantity <= threshold).ToListAsync();
        }

        public Task<bool> ExistsByBarcodeAsync(string barcode, int id)
        {
            if (string.IsNullOrWhiteSpace(barcode))
                return Task.FromResult(false);

            barcode = barcode.Trim();

            var query = _context.Products.AsQueryable()
                .Where(x => x.Barcode == barcode);

            if (id > 0)
                query = query.Where(x => x.Id != id);

            return query.AnyAsync();
        }

        public async Task<IEnumerable<Product>> SearchByDescriptionAsync(string description)
        {
            var query = _context.Products.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(description))
            {
                var term = description.Trim();
                query = query.Where(x =>
                    (x.Description != null && EF.Functions.Like(x.Description, $"%{term}%")) ||
                    (x.Barcode != null && EF.Functions.Like(x.Barcode, $"%{term}%")) ||
                    (x.Reference != null && EF.Functions.Like(x.Reference, $"%{term}%")));
            }

            return await query
                .OrderBy(x => x.Description)
                .Take(25)
                .ToListAsync();
        }

        public async Task<PagedList<ProductRow>> GetPagedProductsAsync(FilterPayload filterPayload, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(filterPayload);

            var pageNumber = Math.Max(1, filterPayload.PageNumber);
            var pageSize = Math.Clamp(filterPayload.PageSize, 1, 100);
            var query = from p in _context.Products
                        join c in _context.Categories on p.CategoryId equals c.Id into catGroup
                        from c in catGroup.DefaultIfEmpty()
                        select new ProductRow
                        {
                            Id = p.Id,
                            Description = p.Description,
                            Barcode = p.Barcode,
                            Brand = p.Brand,
                            Cost = p.Cost,
                            Price = p.Price,
                            Stock = p.Stock,
                            Reference = p.Reference,
                            ShortDescription = p.ShortDescription,
                            CategoryId = p.CategoryId,
                            CategoryName = c != null ? c.Description : null,
                            ProductTypeId = p.ProductTypeId,
                            CompanyId = p.CompanyId,
                            ImageUrl = p.ImageUrl,
                            IsService = p.IsService,
                            InvoiceWithoutStock = p.InvoiceWithoutStock,
                            UnitOfMeasurementId = p.UnitOfMeasurementId
                        };

            if (filterPayload.CategoryId.HasValue && filterPayload.CategoryId.Value > 0)
            {
                query = query.Where(p => p.CategoryId == filterPayload.CategoryId.Value);
            }

            if (!string.IsNullOrWhiteSpace(filterPayload.Description))
            {
                var description = filterPayload.Description.Trim();
                query = query.Where(p =>
                    (p.Description != null && EF.Functions.Like(p.Description, $"%{description}%")) ||
                    (p.Barcode != null && EF.Functions.Like(p.Barcode, $"%{description}%")) ||
                    (p.Reference != null && EF.Functions.Like(p.Reference, $"%{description}%")));
            }

            if (filterPayload.MinCost.HasValue)
                query = query.Where(p => p.Cost >= filterPayload.MinCost.Value);

            if (filterPayload.MaxCost.HasValue)
                query = query.Where(p => p.Cost <= filterPayload.MaxCost.Value);

            var totalItemCount = await query.CountAsync(ct);
            var pageCount = (int)Math.Ceiling(totalItemCount / (double)pageSize);

            var items = await query
                .OrderByDescending(p => p.Id)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            return new PagedList<ProductRow>(items, pageSize, pageCount, totalItemCount);
            }

        public async Task<IEnumerable<Product>> GetProductsBySqlAsync(decimal minCost)
        {
            // Ensure tenant scoping: avoid raw SQL that could bypass query filters.
            if (!_context.TenantCompanyId.HasValue) throw new InvalidOperationException("Tenant company id missing for multi-tenant operation.");
            var companyId = _context.TenantCompanyId.Value;
            return await _context.Products
                .Where(p => p.Cost >= minCost && EF.Property<int>(p, "CompanyId") == companyId)
                .ToListAsync();
        }

        public async Task<Product?> GetByIdSqlAsync(int id)
        {
            if (!_context.TenantCompanyId.HasValue) throw new InvalidOperationException("Tenant company id missing for multi-tenant operation.");
            var companyId = _context.TenantCompanyId.Value;
            return await _context.Products.FirstOrDefaultAsync(p => p.Id == id && EF.Property<int>(p, "CompanyId") == companyId);
        }

        public async Task<int> UpdateCostBySqlAsync(int id, decimal newCost)
        {
            if (!_context.TenantCompanyId.HasValue) throw new InvalidOperationException("Tenant company id missing for multi-tenant operation.");
            var companyId = _context.TenantCompanyId.Value;
            // Use LINQ update pattern: load, validate company, update field
            var entity = await _context.Products.FirstOrDefaultAsync(p => p.Id == id && EF.Property<int>(p, "CompanyId") == companyId);
            if (entity == null) return 0;
            entity.Cost = newCost;
            _context.Products.Update(entity);
            await _context.SaveChangesAsync();
            return 1;
        }

        public async Task UpdateAsync(Product entity, CancellationToken ct = default)
        {
            if (_context.Entry(entity).State == EntityState.Detached)
            {
                _dbSet.Update(entity);
            }
            await _context.SaveChangesAsync(ct);
        }

        public async Task DeleteAsync(int id, CancellationToken ct = default)
        {
            // Use query that respects global filters to ensure tenant scoping
            var entity = await _dbSet.AsQueryable().FirstOrDefaultAsync(p => p.Id == id, ct);
            if (entity != null)
            {
                _dbSet.Remove(entity);
                await _context.SaveChangesAsync(ct);
            }
        }

        public async Task<bool> TryReduceStockAsync(int productId, decimal quantity, bool allowNegativeStock = false)
        {
            // Keep the stock check and decrement atomic. Global administrators may operate
            // on the company selected by the product, while regular users remain tenant-scoped.
            var query = _context.Products.Where(p => p.Id == productId);
            if (!allowNegativeStock)
            {
                query = query.Where(p => p.Stock >= quantity);
            }

            if (!_context.IsGlobalTenantAccess)
            {
                if (!_context.TenantCompanyId.HasValue)
                    throw new InvalidOperationException("Tenant company id missing for multi-tenant operation.");

                var companyId = _context.TenantCompanyId.Value;
                query = query.Where(p => EF.Property<int>(p, "CompanyId") == companyId);
            }

            if (!_context.Database.IsRelational())
            {
                var prod = await query.FirstOrDefaultAsync();
                if (prod == null) return false;
                prod.Stock -= quantity;
                await _context.SaveChangesAsync();
                return true;
            }

            var affected = await query
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Stock, p => p.Stock - quantity));

            return affected > 0;
        }

        public async Task<bool> TryReserveStockAsync(int productId, decimal quantity)
        {
            // Increase ReservedStock only if Stock - ReservedStock >= quantity
            if (!_context.TenantCompanyId.HasValue) throw new InvalidOperationException("Tenant company id missing for multi-tenant operation.");
            var companyId = _context.TenantCompanyId.Value;

            var affected = await _context.Products
                .Where(p => p.Id == productId && EF.Property<int>(p, "CompanyId") == companyId && (p.Stock - p.ReservedStock) >= quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.ReservedStock, p => p.ReservedStock + quantity));

            return affected > 0;
        }

        public async Task ReleaseReservedStockAsync(int productId, decimal quantity)
        {
            if (!_context.TenantCompanyId.HasValue) throw new InvalidOperationException("Tenant company id missing for multi-tenant operation.");
            var companyId = _context.TenantCompanyId.Value;

            await _context.Products
                .Where(p => p.Id == productId && EF.Property<int>(p, "CompanyId") == companyId && p.ReservedStock >= quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.ReservedStock, p => p.ReservedStock - quantity));
        }

        // CRUD operations (Add/Update/Remove/GetById/List) are provided by GenericRepository
    }
}
