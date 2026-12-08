using Onion.BussinesLogic.Dtos;
using Onion.BussinesLogic.Services.Abstract;
using Onion.DataAccess;
using Onion.Domain;
using Microsoft.EntityFrameworkCore;

namespace Onion.BussinesLogic.Services.Concrete;

public sealed class MetricsService : IMetricsService
{
    private readonly OnionDbContext _db;

    public MetricsService(OnionDbContext db) => _db = db;

    public async Task<MetricsSummaryDto> GetSummaryAsync(string? period, CancellationToken cancellationToken = default)
    {
        var (from, to, previousFrom) = GetRange(period);
        var sales = _db.Sales.AsNoTracking()
            .Where(s => !s.IsDeleted && s.Status != SaleStatus.CANCELLED && s.Status != SaleStatus.CREDITED && s.Date >= from && s.Date < to);
        var revenue = decimal.Round(await sales.SumAsync(s => (decimal?)s.Total, cancellationToken) ?? 0m, 2);
        var salesCount = await sales.CountAsync(cancellationToken);
        var previousRevenue = decimal.Round(await _db.Sales.AsNoTracking()
            .Where(s => !s.IsDeleted && s.Status != SaleStatus.CANCELLED && s.Status != SaleStatus.CREDITED && s.Date >= previousFrom && s.Date < from)
            .SumAsync(s => (decimal?)s.Total, cancellationToken) ?? 0m, 2);
        var customerCount = await sales.Where(s => s.CustomerId.HasValue)
            .Select(s => s.CustomerId!.Value)
            .Distinct()
            .CountAsync(cancellationToken);

        var payments = _db.Payments.AsNoTracking()
            .Where(p => p.SaleId.HasValue)
            .Join(sales, p => p.SaleId!.Value, s => s.Id, (p, _) => p);
        var paymentTotals = await payments
            .GroupBy(p => p.PaymentMethod)
            .Select(g => new { Method = g.Key, Amount = g.Sum(p => p.Amount) })
            .ToListAsync(cancellationToken);
        var cashIn = decimal.Round(paymentTotals.FirstOrDefault(x => x.Method == PaymentMethod.CASH)?.Amount ?? 0m, 2);
        var cashOut = decimal.Round(await _db.CashMovements.AsNoTracking()
            .Where(m => !m.IsDeleted && m.RecordedAt >= from && m.RecordedAt < to &&
                        (m.Type == Onion.Domain.Finance.CashMovementType.CashOut || m.Type == Onion.Domain.Finance.CashMovementType.Refund))
            .SumAsync(m => (decimal?)m.Amount, cancellationToken) ?? 0m, 2);
        var detailsQuantity = await _db.SaleDetails.AsNoTracking()
            .Join(sales, d => d.SaleId, s => s.Id, (d, _) => (d.OriginalQuantity > 0 ? d.OriginalQuantity : d.Quantity) - d.CreditedQuantity)
            .Where(q => q > 0)
            .SumAsync(cancellationToken);

        var methods = new Dictionary<string, PaymentMethodMetric>(StringComparer.OrdinalIgnoreCase);
        foreach (var method in Enum.GetValues<PaymentMethod>().Distinct())
        {
            var amount = decimal.Round(paymentTotals.FirstOrDefault(x => x.Method == method)?.Amount ?? 0m, 2);
            methods[method.ToString().ToLowerInvariant()] = new PaymentMethodMetric(amount, revenue == 0 ? 0 : Math.Round(amount / revenue * 100m, 2));
        }

        var avgTicket = salesCount == 0 ? 0m : decimal.Round(revenue / salesCount, 2);
        var growthPct = previousRevenue == 0 ? 0m : Math.Round((revenue - previousRevenue) / previousRevenue * 100m, 2);
        return new MetricsSummaryDto(revenue, salesCount, avgTicket, cashIn, cashOut, customerCount, decimal.Round(detailsQuantity, 2), growthPct, methods);
    }

    public async Task<IReadOnlyList<SalesEvolutionPoint>> GetSalesEvolutionAsync(string? period, CancellationToken cancellationToken = default)
    {
        var (from, to, _) = GetRange(period);
        var monthly = string.Equals(period, "1A", StringComparison.OrdinalIgnoreCase) || string.Equals(period, "year", StringComparison.OrdinalIgnoreCase);
        var sales = _db.Sales.AsNoTracking()
            .Where(s => !s.IsDeleted && s.Status != SaleStatus.CANCELLED && s.Status != SaleStatus.CREDITED && s.Date >= from && s.Date < to);
        if (monthly)
        {
            var groupedByMonth = await sales
                .GroupBy(s => new { s.Date.Year, Month = s.Date.Month })
                .Select(g => new { g.Key.Year, g.Key.Month, Revenue = g.Sum(s => s.Total), Count = g.Count() })
                .OrderBy(x => x.Year).ThenBy(x => x.Month)
                .ToListAsync(cancellationToken);
            return groupedByMonth.Select(x => new SalesEvolutionPoint(
                $"{x.Year:D4}-{x.Month:D2}", decimal.Round(x.Revenue, 2), x.Count)).ToList();
        }

        var groupedByDay = await sales
            .GroupBy(s => new { s.Date.Year, Day = s.Date.DayOfYear })
            .Select(g => new { g.Key.Year, g.Key.Day, Revenue = g.Sum(s => s.Total), Count = g.Count() })
            .OrderBy(x => x.Year).ThenBy(x => x.Day)
            .ToListAsync(cancellationToken);
        return groupedByDay.Select(x => new SalesEvolutionPoint(
            new DateTime(x.Year, 1, 1).AddDays(x.Day - 1).ToString("yyyy-MM-dd"),
            decimal.Round(x.Revenue, 2), x.Count)).ToList();
    }

    public async Task<IReadOnlyList<TopProductMetric>> GetTopProductsAsync(int limit, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        var rows = await (from detail in _db.SaleDetails.AsNoTracking()
                          join sale in _db.Sales.AsNoTracking().Where(s => !s.IsDeleted && s.Status != SaleStatus.CANCELLED && s.Status != SaleStatus.CREDITED) on detail.SaleId equals sale.Id
                          join product in _db.Products.AsNoTracking() on detail.ProductId equals product.Id
                          let netQty = (detail.OriginalQuantity > 0 ? detail.OriginalQuantity : detail.Quantity) - detail.CreditedQuantity
                          where netQty > 0
                          group new { detail, product, netQty } by new { product.Id, product.Description } into g
                          select new
                          {
                              g.Key.Id,
                              Name = g.Key.Description,
                              Units = g.Sum(x => x.netQty),
                              Revenue = g.Sum(x => (x.netQty * x.detail.UnitPrice) - x.detail.Discount)
                          })
            .OrderByDescending(x => x.Units).Take(limit).ToListAsync(cancellationToken);
        var total = rows.Sum(x => x.Units);
        return rows.Select(x => new TopProductMetric(
            x.Id,
            x.Name,
            decimal.Round(x.Units, 2),
            decimal.Round(Math.Max(0m, x.Revenue), 2),
            total == 0 ? 0 : Math.Round(x.Units / total * 100m, 2))).ToList();
    }

    private static (DateTime From, DateTime To, DateTime PreviousFrom) GetRange(string? period)
    {
        var to = DateTime.UtcNow;
        var span = period?.ToLowerInvariant() switch
        {
            "month" => TimeSpan.FromDays(30),
            "30d" => TimeSpan.FromDays(30),
            "90d" => TimeSpan.FromDays(90),
            "1a" or "year" => TimeSpan.FromDays(365),
            _ => TimeSpan.FromDays(7)
        };
        var from = to.Subtract(span);
        return (from, to, from.Subtract(span));
    }
}
