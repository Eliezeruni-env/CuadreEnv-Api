using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Onion.BussinesLogic.Services.Abstract;
using Onion.BussinesLogic.Services.Concrete;
using Onion.Common.Exceptions;
using Onion.Common.Features;
using Onion.Common.Services;
using Onion.DataAccess;
using Onion.DataAccess.Repositories.Concrete;
using Onion.DataAccess.Tenant;
using Onion.Domain;
using Onion.Domain.Finance;
using Onion.Domain.Products;
using Onion.Domain.Warehouses;
using Xunit;

namespace Onion.BusinessLogic.Tests;

public sealed class FinancialAndDateRegressionTests
{
    private static OnionDbContext CreateInMemoryDbContext(string dbName, int companyId = 1)
    {
        var options = new DbContextOptionsBuilder<OnionDbContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var tenantMock = new Mock<ITenantProvider>();
        tenantMock.Setup(t => t.GetCompanyId()).Returns(companyId);

        var currentUserMock = new Mock<ICurrentUserService>();
        currentUserMock.Setup(u => u.IsGlobalAdministrator).Returns(true);
        currentUserMock.Setup(u => u.CompanyId).Returns(companyId);
        currentUserMock.Setup(u => u.UserId).Returns(10);

        return new OnionDbContext(options, tenantProvider: tenantMock.Object, currentUserService: currentUserMock.Object);
    }

    [Fact]
    public async Task SaleService_CreateAsync_PreservesGlobalDiscount_ITBIS_LegalTip_Withholding_And_DeliveryFee()
    {
        using var db = CreateInMemoryDbContext(Guid.NewGuid().ToString(), companyId: 1);
        var uow = new UnitOfWork(db);

        var warehouse = new Warehouse { Id = 1, CompanyId = 1, Name = "Almacén Principal", Code = "ALM-1" };
        var product = new Product { Id = 1, CompanyId = 1, Description = "Artículo Premium", Price = 500m, Cost = 300m, Stock = 20m, ProductTypeId = 1 };
        var inv = new Inventory { Id = 1, CompanyId = 1, WarehouseId = 1, ProductId = 1, Quantity = 20m };
        var register = new CashRegister
        {
            Id = 1,
            CompanyId = 1,
            OpeningAmount = 5000m,
            InitialAmount = 5000m,
            OpenedAt = DateTime.UtcNow.AddHours(-1),
            IsOpen = true,
            Status = CashRegisterStatus.OPEN,
            OpenedByUserId = 10
        };
        var session = new CashSession
        {
            Id = 1,
            CompanyId = 1,
            CashRegisterId = 1,
            CashierUserId = 10,
            OpeningAmount = 5000m,
            OpenedAt = DateTime.UtcNow.AddHours(-1)
        };
        session.ApplyMovement(CashMovementType.CashIn, 5000m);

        await db.Warehouses.AddAsync(warehouse);
        await db.Products.AddAsync(product);
        await db.Inventories.AddAsync(inv);
        await db.CashRegisters.AddAsync(register);
        await db.CashSessions.AddAsync(session);
        await db.SaveChangesAsync();

        var paginationMock = new Mock<IPaginationService>();
        var currentUserMock = new Mock<ICurrentUserService>();
        currentUserMock.Setup(u => u.CompanyId).Returns(1);
        currentUserMock.Setup(u => u.UserId).Returns(10);

        var saleService = new SaleService(
            uow,
            NullLogger<SaleService>.Instance,
            paginationMock.Object,
            fiscalSequenceService: null!,
            currentUserService: currentUserMock.Object);

        // Gross = 2 * 500 = 1000
        // Global Discount = 100 -> Net = 900
        // ITBIS (18%) = 162, LegalTip (10%) = 90, TaxWithheld = 50, DeliveryFee = 150
        // Expected Total = 1000 - 100 + 162 + 90 - 50 + 150 = 1252.00
        var sale = new Sale
        {
            CompanyId = 1,
            OriginChannel = SaleOriginChannel.POS_PRESENCIAL,
            CashRegisterId = 1,
            CashSessionId = 1,
            PaymentType = PaymentType.CASH,
            Discount = 100m,
            Tax = 162m,
            LegalTip = 90m,
            TaxWithheld = 50m,
            IsDelivery = true,
            DeliveryAddress = "Av. 27 de Febrero #45, Santo Domingo",
            DeliveryFee = 150m,
            Details = new List<SaleDetail>
            {
                new SaleDetail { ProductId = 1, Quantity = 2m, UnitPrice = 500m, Discount = 0m, Tax = 0m, WarehouseId = 1 }
            }
        };

        var payments = new List<Payment>
        {
            new Payment { PaymentMethod = PaymentMethod.CASH, Amount = 1252m, AmountReceived = 1300m }
        };

        var created = await saleService.CreateAsync(sale, payments);

        Assert.Equal(1000m, created.SubTotal);
        Assert.Equal(100m, created.Discount);
        Assert.Equal(162m, created.Tax);
        Assert.Equal(90m, created.LegalTip);
        Assert.Equal(50m, created.TaxWithheld);
        Assert.Equal(150m, created.DeliveryFee);
        Assert.Equal(1252m, created.Total);
        Assert.Equal(1252m, created.PaidAmount);
        Assert.Equal(SaleStatus.PAID, created.Status);
    }

    [Fact]
    public async Task CashSessionService_CloseAsync_AllowsOpenCreditSales_CancelledSales_And_ZeroSplitDestination()
    {
        using var db = CreateInMemoryDbContext(Guid.NewGuid().ToString(), companyId: 1);
        var alertsMock = new Mock<ISecurityAlertPublisher>();
        var service = new CashSessionService(db, NullLogger<CashSessionService>.Instance, alertsMock.Object);

        var register = new CashRegister
        {
            Id = 54,
            CompanyId = 1,
            OpeningAmount = 5000m,
            InitialAmount = 5000m,
            OpenedAt = DateTime.UtcNow.AddHours(-2),
            IsOpen = true,
            Status = CashRegisterStatus.OPEN,
            OpenedByUserId = 10
        };
        var session = new CashSession
        {
            Id = 100,
            CompanyId = 1,
            CashRegisterId = 54,
            CashierUserId = 10,
            OpeningAmount = 5000m,
            OpenedAt = DateTime.UtcNow.AddHours(-2)
        };
        session.ApplyMovement(CashMovementType.CashIn, 5000m);

        // Credit sale in PENDING state must NOT block cash register close
        var creditSale = new Sale
        {
            Id = 1,
            CompanyId = 1,
            CashSessionId = 100,
            PaymentType = PaymentType.CREDIT,
            OriginChannel = SaleOriginChannel.CREDITO,
            Status = SaleStatus.PENDING,
            Total = 3000m,
            Date = DateTime.UtcNow
        };
        // Cancelled POS sale must NOT block cash register close
        var cancelledPosSale = new Sale
        {
            Id = 2,
            CompanyId = 1,
            CashSessionId = 100,
            PaymentType = PaymentType.CASH,
            OriginChannel = SaleOriginChannel.POS_PRESENCIAL,
            Status = SaleStatus.CANCELLED,
            Total = 1500m,
            Date = DateTime.UtcNow
        };

        await db.CashRegisters.AddAsync(register);
        await db.CashSessions.AddAsync(session);
        await db.Sales.AddRangeAsync(creditSale, cancelledPosSale);
        await db.SaveChangesAsync();

        // RetainedFloat = 0 and CashToDeposit = 0 when user just inputs ActualAmount must NOT throw INVALID_CASH_DESTINATION
        var closed = await service.CloseAsync(1, 100, new CloseCashSessionRequest
        {
            ActualAmount = 5000m,
            RetainedFloat = 0m,
            CashToDeposit = 0m,
            ForceCancelPendingSales = false
        }, userId: 10);

        Assert.Equal(CashSessionStatus.Closed, closed.Status);
        Assert.Equal(0m, closed.Difference);
    }

    [Fact]
    public async Task CashSessionService_CloseAsync_BlocksPendingPosSale_Until_ForceCancelPendingSales()
    {
        using var db = CreateInMemoryDbContext(Guid.NewGuid().ToString(), companyId: 1);
        var alertsMock = new Mock<ISecurityAlertPublisher>();
        var service = new CashSessionService(db, NullLogger<CashSessionService>.Instance, alertsMock.Object);

        var register = new CashRegister
        {
            Id = 55,
            CompanyId = 1,
            OpeningAmount = 2000m,
            InitialAmount = 2000m,
            OpenedAt = DateTime.UtcNow.AddHours(-1),
            IsOpen = true,
            Status = CashRegisterStatus.OPEN,
            OpenedByUserId = 10
        };
        var session = new CashSession
        {
            Id = 101,
            CompanyId = 1,
            CashRegisterId = 55,
            CashierUserId = 10,
            OpeningAmount = 2000m,
            OpenedAt = DateTime.UtcNow.AddHours(-1)
        };
        session.ApplyMovement(CashMovementType.CashIn, 2000m);

        var pendingPosSale = new Sale
        {
            Id = 10,
            CompanyId = 1,
            CashSessionId = 101,
            PaymentType = PaymentType.CASH,
            OriginChannel = SaleOriginChannel.POS_PRESENCIAL,
            Status = SaleStatus.PENDING,
            Total = 850m,
            Date = DateTime.UtcNow
        };

        await db.CashRegisters.AddAsync(register);
        await db.CashSessions.AddAsync(session);
        await db.Sales.AddAsync(pendingPosSale);
        await db.SaveChangesAsync();

        // 1. Without ForceCancelPendingSales -> must block with OPEN_CASH_OPERATIONS
        var ex = await Assert.ThrowsAsync<CashSessionException>(() =>
            service.CloseAsync(1, 101, new CloseCashSessionRequest
            {
                ActualAmount = 2000m,
                ForceCancelPendingSales = false
            }, userId: 10));
        Assert.Equal("OPEN_CASH_OPERATIONS", ex.Code);

        // 2. With ForceCancelPendingSales = true -> must cancel pending POS sale and close cleanly
        var closed = await service.CloseAsync(1, 101, new CloseCashSessionRequest
        {
            ActualAmount = 2000m,
            ForceCancelPendingSales = true
        }, userId: 10);

        Assert.Equal(CashSessionStatus.Closed, closed.Status);
        var updatedSale = await db.Sales.FindAsync(10);
        Assert.NotNull(updatedSale);
        Assert.Equal(SaleStatus.CANCELLED, updatedSale!.Status);
    }

    [Fact]
    public async Task DateFilters_IncludeDominicanNightTimeSales_And_ReportsExcludeCancelled()
    {
        using var db = CreateInMemoryDbContext(Guid.NewGuid().ToString(), companyId: 1);
        var uow = new UnitOfWork(db);

        // Sale 1: Dec 8 11:00 AM RD (15:00 UTC)
        var daySale = new Sale
        {
            Id = 1,
            CompanyId = 1,
            Date = new DateTime(2026, 12, 8, 15, 0, 0, DateTimeKind.Utc),
            Total = 1000m,
            Status = SaleStatus.PAID
        };
        // Sale 2: Dec 8 10:30 PM RD -> Dec 9 02:30 UTC (Dominican night-time!)
        var nightSaleRD = new Sale
        {
            Id = 2,
            CompanyId = 1,
            Date = new DateTime(2026, 12, 9, 2, 30, 0, DateTimeKind.Utc),
            Total = 2500m,
            Status = SaleStatus.PAID
        };
        // Sale 3: Dec 8 CANCELLED (must be excluded from sales reports)
        var cancelledSale = new Sale
        {
            Id = 3,
            CompanyId = 1,
            Date = new DateTime(2026, 12, 8, 18, 0, 0, DateTimeKind.Utc),
            Total = 9999m,
            Status = SaleStatus.CANCELLED
        };
        // Sale 4: Dec 9 01:00 AM RD -> Dec 9 05:00 UTC (next RD calendar day, must NOT match Dec 8)
        var nextDaySaleRD = new Sale
        {
            Id = 4,
            CompanyId = 1,
            Date = new DateTime(2026, 12, 9, 5, 0, 0, DateTimeKind.Utc),
            Total = 4000m,
            Status = SaleStatus.PAID
        };

        await db.Sales.AddRangeAsync(daySale, nightSaleRD, cancelledSale, nextDaySaleRD);
        await db.SaveChangesAsync();

        var saleService = new SaleService(uow, NullLogger<SaleService>.Instance, new Mock<IPaginationService>().Object);
        var filtered = (await saleService.GetFilteredAsync(
            originChannel: null,
            startDate: new DateTime(2026, 12, 8),
            endDate: new DateTime(2026, 12, 8),
            customerId: null,
            pageNumber: 1,
            pageSize: 50)).ToList();

        Assert.Contains(filtered, s => s.Id == 1);
        Assert.Contains(filtered, s => s.Id == 2); // RD 22:30 included!
        Assert.DoesNotContain(filtered, s => s.Id == 4); // RD 01:00 next day excluded!

        var reportService = new ReportService(uow);
        var periodResult = await reportService.GetSalesByPeriodAsync(
            new DateTime(2026, 12, 8),
            new DateTime(2026, 12, 8),
            "month");

        var rows = ((IEnumerable<object>)periodResult).ToList();
        Assert.Single(rows);
        var totalProp = rows[0].GetType().GetProperty("Total")!.GetValue(rows[0]);
        var countProp = rows[0].GetType().GetProperty("Count")!.GetValue(rows[0]);
        Assert.Equal(3500m, (decimal)totalProp!);
        Assert.Equal(2, (int)countProp!);
    }

    [Fact]
    public async Task CreditNoteService_GetAllAndGetById_ReturnsPersistedCompanyScopedNotes()
    {
        var dbName = Guid.NewGuid().ToString();
        using var db = CreateInMemoryDbContext(dbName, companyId: 1);

        var customer = new Customer { Id = 5, CompanyId = 1, Name = "Cliente Caribe SRL" };
        var sale = new Sale { Id = 20, CompanyId = 1, CustomerId = 5, InvoiceFolio = "B0100000020", Total = 1000m, Status = SaleStatus.PAID };
        var cnCompany1 = new CreditNote
        {
            Id = 1,
            CompanyId = 1,
            SaleId = 20,
            CustomerId = 5,
            Number = "B0400000001",
            TotalAmount = 500m,
            Reason = "Devolución parcial",
            Date = DateTime.UtcNow,
            IsDeleted = false
        };
        var cnDeleted = new CreditNote
        {
            Id = 2,
            CompanyId = 1,
            SaleId = 20,
            CustomerId = 5,
            Number = "B0400000002",
            TotalAmount = 200m,
            Reason = "Borrada",
            Date = DateTime.UtcNow,
            IsDeleted = true
        };

        await db.Customers.AddAsync(customer);
        await db.Sales.AddAsync(sale);
        await db.CreditNotes.AddRangeAsync(cnCompany1, cnDeleted);
        await db.SaveChangesAsync();

        // Seed company 2 record using company 2 tenant context against the same InMemory database
        using (var dbCompany2 = CreateInMemoryDbContext(dbName, companyId: 2))
        {
            await dbCompany2.CreditNotes.AddAsync(new CreditNote
            {
                Id = 3,
                CompanyId = 2,
                SaleId = 99,
                CustomerId = 99,
                Number = "B0400000099",
                TotalAmount = 750m,
                Reason = "Otra empresa",
                Date = DateTime.UtcNow,
                IsDeleted = false
            });
            await dbCompany2.SaveChangesAsync();
        }

        var repo = new GenericRepository<CreditNote>(db);
        var currentUserMock = new Mock<ICurrentUserService>();
        currentUserMock.Setup(u => u.CompanyId).Returns(1);
        currentUserMock.Setup(u => u.UserId).Returns(10);
        currentUserMock.Setup(u => u.IsAuthenticated).Returns(true);
        var membershipMock = new Mock<ITenantMembershipValidator>();
        membershipMock.Setup(m => m.HasActiveAccessAsync(10, 1, default)).ReturnsAsync(true);

        var service = new CreditNoteService(repo, db, currentUserMock.Object, membershipMock.Object);

        var allCompany1 = (await service.GetAllAsync(companyId: 1)).ToList();
        Assert.Single(allCompany1);
        Assert.Equal("B0400000001", allCompany1[0].Number);
        Assert.Equal("Cliente Caribe SRL", allCompany1[0].CustomerName);
        Assert.Equal("B0100000020", allCompany1[0].InvoiceNumber);

        var crossTenant = await service.GetByIdAsync(companyId: 1, id: 3);
        Assert.Null(crossTenant);
    }

    [Fact]
    public async Task SaleService_CreateAsync_NonFiscalMode_SkipsFiscalSequenceAndFiscalDocument()
    {
        using var db = CreateInMemoryDbContext(Guid.NewGuid().ToString(), companyId: 1);
        var uow = new UnitOfWork(db);

        var warehouse = new Warehouse { Id = 1, CompanyId = 1, Name = "Almacén Principal", Code = "ALM-1" };
        var product = new Product { Id = 1, CompanyId = 1, Description = "Artículo Directo", Price = 400m, Cost = 200m, Stock = 15m, ProductTypeId = 1 };
        var inv = new Inventory { Id = 1, CompanyId = 1, WarehouseId = 1, ProductId = 1, Quantity = 15m };

        await db.Warehouses.AddAsync(warehouse);
        await db.Products.AddAsync(product);
        await db.Inventories.AddAsync(inv);
        await db.SaveChangesAsync();

        var fiscalSeqMock = new Mock<IFiscalSequenceService>();
        var currentUserMock = new Mock<ICurrentUserService>();
        currentUserMock.Setup(u => u.CompanyId).Returns(1);
        currentUserMock.Setup(u => u.UserId).Returns(10);

        var saleService = new SaleService(
            uow,
            NullLogger<SaleService>.Instance,
            new Mock<IPaginationService>().Object,
            fiscalSequenceService: fiscalSeqMock.Object,
            currentUserService: currentUserMock.Object);

        var sale = new Sale
        {
            CompanyId = 1,
            OriginChannel = SaleOriginChannel.ADMINISTRATIVO,
            VoucherType = Onion.Domain.Invoices.VoucherType.NONE,
            PaymentType = PaymentType.CASH,
            Details = new List<SaleDetail>
            {
                new SaleDetail { ProductId = 1, Quantity = 2m, UnitPrice = 400m, WarehouseId = 1 }
            }
        };

        var created = await saleService.CreateAsync(sale, new List<Payment>
        {
            new Payment { PaymentMethod = PaymentMethod.CASH, Amount = 800m, AmountReceived = 800m }
        });

        Assert.Equal(Onion.Domain.Invoices.VoucherType.NONE, created.VoucherType);
        Assert.StartsWith("NV-", created.InvoiceFolio);
        Assert.Equal("NonFiscal", created.FiscalStatus);
        Assert.Equal(800m, created.Total);
        fiscalSeqMock.Verify(f => f.NextFiscalNumberAsync(It.IsAny<int>(), It.IsAny<Onion.Domain.Invoices.VoucherType>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(await db.FiscalDocuments.ToListAsync());

        // Now convert the non-fiscal sale into a fiscal B01 e-CF / NCF invoice
        fiscalSeqMock
            .Setup(f => f.NextFiscalNumberAsync(1, Onion.Domain.Invoices.VoucherType.B01, It.IsAny<CancellationToken>()))
            .ReturnsAsync("B0100000042");

        var fiscalized = await saleService.FiscalizeAsync(
            created.Id,
            Onion.Domain.Invoices.VoucherType.B01,
            fiscalRnc: "131234567",
            fiscalBusinessName: "Empresa Caribe SRL");

        Assert.Equal(Onion.Domain.Invoices.VoucherType.B01, fiscalized.VoucherType);
        Assert.Equal("B0100000042", fiscalized.InvoiceFolio);
        Assert.Equal("131234567", fiscalized.FiscalRnc);
        Assert.Equal("Processing", fiscalized.FiscalStatus);
        Assert.Single(await db.FiscalDocuments.ToListAsync());
    }
}
