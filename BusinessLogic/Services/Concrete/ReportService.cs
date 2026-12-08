using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Onion.BussinesLogic.Services.Abstract;
using Onion.DataAccess.Repositories.Concrete;

namespace Onion.BussinesLogic.Services.Concrete
{
    public class ReportService : IReportService
    {
        private readonly IUnitOfWork _uow;

        public ReportService(IUnitOfWork uow)
        {
            _uow = uow;
        }

        public async Task<object> GetSalesByPeriodAsync(DateTime? from, DateTime? to, string period)
        {
            var q = _uow.Sales.Query().AsNoTracking()
                .Where(s => !s.IsDeleted && s.Status != Onion.Domain.SaleStatus.CANCELLED && s.Status != Onion.Domain.SaleStatus.CREDITED);
            if (from.HasValue) q = q.Where(s => s.Date >= from.Value);
            if (to.HasValue) q = q.Where(s => s.Date <= to.Value);

            var normalizedPeriod = period?.ToLowerInvariant();
            if (normalizedPeriod == "month")
            {
                var monthly = await q.GroupBy(s => new { s.Date.Year, Month = s.Date.Month })
                    .Select(g => new { g.Key.Year, g.Key.Month, Total = g.Sum(x => x.Total), Count = g.Count() })
                    .OrderBy(x => x.Year).ThenBy(x => x.Month)
                    .ToListAsync();
                return monthly.Select(x => new
                {
                    Period = $"{x.Year:D4}-{x.Month:D2}",
                    Total = decimal.Round(x.Total, 2),
                    x.Count,
                    AvgTicket = x.Count > 0 ? decimal.Round(x.Total / x.Count, 2) : 0m
                }).ToList();
            }

            if (normalizedPeriod == "week")
            {
                var dailyForWeeks = await q.GroupBy(s => new { s.Date.Year, Day = s.Date.DayOfYear })
                    .Select(g => new { g.Key.Year, g.Key.Day, Total = g.Sum(x => x.Total), Count = g.Count() })
                    .ToListAsync();

                return dailyForWeeks
                    .GroupBy(x =>
                    {
                        var date = new DateTime(x.Year, 1, 1).AddDays(x.Day - 1);
                        return new { date.Year, Week = System.Globalization.ISOWeek.GetWeekOfYear(date) };
                    })
                    .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Week)
                    .Select(g =>
                    {
                        var sumTotal = decimal.Round(g.Sum(x => x.Total), 2);
                        var sumCount = g.Sum(x => x.Count);
                        return new
                        {
                            Period = $"{g.Key.Year}-W{g.Key.Week:D2}",
                            Total = sumTotal,
                            Count = sumCount,
                            AvgTicket = sumCount > 0 ? decimal.Round(sumTotal / sumCount, 2) : 0m
                        };
                    })
                    .ToList();
            }

            var daily = await q.GroupBy(s => new { s.Date.Year, Day = s.Date.DayOfYear })
                .Select(g => new { g.Key.Year, g.Key.Day, Total = g.Sum(x => x.Total), Count = g.Count() })
                .OrderBy(x => x.Year).ThenBy(x => x.Day)
                .ToListAsync();
            return daily.Select(x =>
            {
                var date = new DateTime(x.Year, 1, 1).AddDays(x.Day - 1);
                var total = decimal.Round(x.Total, 2);
                return new
                {
                    Period = date.ToString("yyyy-MM-dd"),
                    Total = total,
                    x.Count,
                    AvgTicket = x.Count > 0 ? decimal.Round(total / x.Count, 2) : 0m
                };
            }).ToList();
        }

        public async Task<object> GetTopProductsAsync(DateTime? from, DateTime? to)
        {
            var salesQuery = _uow.Sales.Query().AsNoTracking()
                .Where(s => !s.IsDeleted && s.Status != Onion.Domain.SaleStatus.CANCELLED && s.Status != Onion.Domain.SaleStatus.CREDITED);
            if (from.HasValue) salesQuery = salesQuery.Where(s => s.Date >= from.Value);
            if (to.HasValue) salesQuery = salesQuery.Where(s => s.Date <= to.Value);

            var details = salesQuery.SelectMany(s => s.Details.Select(d => new
            {
                d.ProductId,
                NetQty = (d.OriginalQuantity > 0 ? d.OriginalQuantity : d.Quantity) - d.CreditedQuantity,
                Amount = (d.UnitPrice * ((d.OriginalQuantity > 0 ? d.OriginalQuantity : d.Quantity) - d.CreditedQuantity)) - d.Discount
            }))
            .Where(x => x.NetQty > 0);

            var grouped = await details
                .GroupBy(d => d.ProductId)
                .Select(g => new { ProductId = g.Key, Quantity = g.Sum(x => x.NetQty), Amount = g.Sum(x => x.Amount) })
                .OrderByDescending(x => x.Quantity)
                .Take(20)
                .ToListAsync();

            return grouped.Select(x => new
            {
                x.ProductId,
                Quantity = decimal.Round(x.Quantity, 2),
                Amount = decimal.Round(Math.Max(0m, x.Amount), 2)
            }).ToList();
        }

        public async Task<object> GetInventoryStatusAsync()
        {
            var products = _uow.Products.Query().AsNoTracking()
                .Where(p => p.Active && !p.IsDeleted && !p.IsService && p.ProductTypeId != 2);
            var totalValue = decimal.Round(await products.SumAsync(p => (decimal?)(p.Stock * p.Cost)) ?? 0m, 2);
            var count = await products.CountAsync();
            var low = await products
                .Where(p => !p.InvoiceWithoutStock && p.MinimumQuantity > 0 && p.Stock <= p.MinimumQuantity)
                .Select(p => new { p.Id, p.Description, p.Stock, p.MinimumQuantity })
                .ToListAsync();
            return new { TotalValue = totalValue, Count = count, LowStock = low };
        }

        public async Task<object> GetActiveCustomersAsync(DateTime? from, DateTime? to)
        {
            var q = _uow.Sales.Query().AsNoTracking()
                .Where(s => !s.IsDeleted && s.Status != Onion.Domain.SaleStatus.CANCELLED && s.Status != Onion.Domain.SaleStatus.CREDITED);
            if (from.HasValue) q = q.Where(s => s.Date >= from.Value);
            if (to.HasValue) q = q.Where(s => s.Date <= to.Value);
            var grouped = await q.Where(s => s.CustomerId.HasValue)
                .GroupBy(s => s.CustomerId)
                .Select(g => new { CustomerId = g.Key, Total = g.Sum(x => x.Total), Count = g.Count() })
                .OrderByDescending(x => x.Total)
                .Take(50)
                .ToListAsync();
            return grouped.Select(x => new { x.CustomerId, Total = decimal.Round(x.Total, 2), x.Count }).ToList();
        }

        public async Task<object> GetAccountsReceivableSummaryAsync(DateTime? from, DateTime? to)
        {
            var q = _uow.AccountReceivables.Query().AsNoTracking()
                .Where(a => a.Active && !a.IsDeleted && a.Status != Onion.Domain.Finance.ReceivableStatus.Paid && a.TotalAmount > a.PaidAmount);
            if (from.HasValue) q = q.Where(a => a.CreationDate >= from.Value);
            if (to.HasValue) q = q.Where(a => a.CreationDate <= to.Value);

            var now = DateTime.UtcNow;
            var totalPending = decimal.Round(await q.SumAsync(a => (decimal?)(a.TotalAmount - a.PaidAmount)) ?? 0m, 2);
            var overdue = decimal.Round(await q.Where(a => a.DueDate < now).SumAsync(a => (decimal?)(a.TotalAmount - a.PaidAmount)) ?? 0m, 2);
            var byCustomer = await q.GroupBy(a => a.CustomerId)
                .Select(g => new { CustomerId = g.Key, TotalPending = g.Sum(x => x.TotalAmount - x.PaidAmount) })
                .OrderByDescending(x => x.TotalPending)
                .ToListAsync();
            return new
            {
                TotalPending = totalPending,
                Overdue = overdue,
                ByCustomer = byCustomer.Select(x => new { x.CustomerId, TotalPending = decimal.Round(x.TotalPending, 2) }).ToList()
            };
        }
    }
}
