using Microsoft.EntityFrameworkCore;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System.Text.Json;
using System.ComponentModel.DataAnnotations.Schema;
using Onion.Domain;
using Onion.Domain.Products;
using Onion.Domain.Users;
using Onion.Domain.Authorization;
using Onion.DataAccess.Clerk;

namespace Onion.DataAccess
{
    public interface ITenantProvider
    {
        int? GetCompanyId();
    }

    public class OnionDbContext : DbContext
    {
        private readonly ITenantProvider? _tenantProvider;
        private readonly Onion.Common.Services.ICurrentUserService? _currentUserService;
        private readonly IOrganizationTenantProvider? _organizationTenantProvider;
        // Expose tenant id as a property so EF Core query filters can reference the DbContext instance
        // This property will be evaluated at query time via the DbContext instance (avoids capturing a single value at model build time)
        // Prefer ICurrentUserService (reads claims) and fall back to ITenantProvider for design-time scenarios.
        // Also check the static AmbientTenantProvider.CurrentCompanyId as a final fallback for background jobs
        // where the ITenantProvider (e.g., JwtTenantProvider) is not applicable.
        public int? TenantCompanyId
        {
            get
            {
                if (Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId.HasValue &&
                    Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId.Value > 0)
                {
                    return Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId.Value;
                }

                var userCompany = _currentUserService?.CompanyId;
                if (userCompany.HasValue) return userCompany;

                if (_tenantProvider is Onion.DataAccess.Tenant.AmbientTenantProvider ambient)
                {
                    var amb = ambient.GetCompanyId();
                    if (amb.HasValue) return amb;
                }

                var tp = _tenantProvider?.GetCompanyId();
                if (tp.HasValue) return tp;

                // Last resort: static ambient override set by background jobs
                return Onion.DataAccess.Tenant.AmbientTenantProvider.CurrentCompanyId;
            }
        }

        public bool IsGlobalTenantAccess => _currentUserService?.IsGlobalAdministrator == true && (!TenantCompanyId.HasValue || TenantCompanyId.Value <= 0);
        // Projects currently reuse the legacy OrganizationId column. Local JWTs
        // scope it using CompanyId without requiring Clerk organization claims.
        public string TenantOrganizationIdForQuery => TenantCompanyId?.ToString() ?? "__no_company__";

        [NotMapped]
        // Keep the comparison type stable for query filters. Several tenant-owned
        // entities expose CompanyId as int, and comparing that value to int? causes
        // EF expression construction to fail before the query reaches the database.
        // The global-access branch already bypasses the tenant predicate.
        public int TenantCompanyIdForQuery => IsGlobalTenantAccess ? -1 : TenantCompanyId ?? -1;

        public OnionDbContext(DbContextOptions<OnionDbContext> options, ITenantProvider? tenantProvider = null, Onion.Common.Services.ICurrentUserService? currentUserService = null, IOrganizationTenantProvider? organizationTenantProvider = null)
            : base(options)
        {
            _tenantProvider = tenantProvider;
            _currentUserService = currentUserService;
            _organizationTenantProvider = organizationTenantProvider;
        }

        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            ValidateTenantWriteScope();
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }

        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        private void ValidateTenantWriteScope()
        {
            if (IsGlobalTenantAccess)
                return;

            var tenantCompanyId = TenantCompanyId;
            foreach (var entry in ChangeTracker.Entries())
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                    continue;

                var companyProperty = entry.Metadata.FindProperty("CompanyId");
                if (companyProperty is null || companyProperty.PropertyInfo is null)
                    continue;

                if (entry.Entity is Onion.Domain.Audit.AuditLog)
                    continue;

                var rawCompanyId = entry.Property("CompanyId").CurrentValue;
                var entityCompanyId = rawCompanyId is int value ? value : 0;

                if (tenantCompanyId is not > 0)
                    throw new InvalidOperationException("A tenant company context is required for tenant-owned writes.");

                if (entry.Entity is Onion.Domain.Users.RefreshToken)
                    continue;

                if (entityCompanyId != tenantCompanyId.Value)
                    throw new InvalidOperationException("The entity does not belong to the current tenant company.");
            }
        }



        public DbSet<Company> Companies { get; set; } = null!;
        public DbSet<Category> Categories { get; set; } = null!;
        public DbSet<Product> Products { get; set; } = null!;
        public DbSet<Onion.Domain.Products.ProductType> ProductTypes { get; set; } = null!;
        public DbSet<Customer> Customers { get; set; } = null!;
        public DbSet<Supplier> Suppliers { get; set; } = null!;
        public DbSet<Purchase> Purchases { get; set; } = null!;
        public DbSet<PurchaseDetail> PurchaseDetails { get; set; } = null!;
        public DbSet<Sale> Sales { get; set; } = null!;
        public DbSet<SaleDetail> SaleDetails { get; set; } = null!;
        public DbSet<Payment> Payments { get; set; } = null!;
        public DbSet<Return> Returns { get; set; } = null!;
        public DbSet<ReturnDetail> ReturnDetails { get; set; } = null!;
        public DbSet<CashRegister> CashRegisters { get; set; } = null!;
        public DbSet<CashMovement> CashMovements { get; set; } = null!;
        public DbSet<CashRegisterPause> CashRegisterPauses { get; set; } = null!;
        public DbSet<User> Users { get; set; } = null!;
        public DbSet<UserCompany> UserCompanies { get; set; } = null!;
        public DbSet<Onion.Domain.Users.RefreshToken> RefreshTokens { get; set; } = null!;
        public DbSet<Onion.Domain.Invitations.Invitation> Invitations { get; set; } = null!;
        public DbSet<CompanySettings> CompanySettings { get; set; } = null!;
        public DbSet<Onion.Domain.Warehouses.Warehouse> Warehouses { get; set; } = null!;
        public DbSet<Onion.Domain.Warehouses.Inventory> Inventories { get; set; } = null!;
        public DbSet<Onion.Domain.Warehouses.Movement> Movements { get; set; } = null!;
        public DbSet<Onion.Domain.Warehouses.MovementDetail> MovementDetails { get; set; } = null!;
        public DbSet<Onion.Domain.Inventory.InventoryMovement> InventoryMovements { get; set; } = null!;
        public DbSet<Onion.Domain.Invoices.InvoiceSequence> InvoiceSequences { get; set; } = null!;
        public DbSet<Onion.Domain.Invoices.FiscalSequence> FiscalSequences { get; set; } = null!;
        public DbSet<Onion.Domain.Invoices.FiscalDocument> FiscalDocuments { get; set; } = null!;
        public DbSet<Onion.Domain.Invoices.FiscalSubmissionAudit> FiscalSubmissionAudits { get; set; } = null!;
        public DbSet<Onion.Domain.Audit.AuditLog> AuditLogs { get; set; } = null!;
        // Purchase receipts and manage requests
        public DbSet<Onion.Domain.Purchases.PurchaseOrderReceipt> PurchaseOrderReceipts { get; set; } = null!;
        public DbSet<Onion.Domain.Purchases.PurchaseOrderReceiptDetail> PurchaseOrderReceiptDetails { get; set; } = null!;
        public DbSet<Onion.Domain.ManageRequests.ManageRequest> ManageRequests { get; set; } = null!;
        public DbSet<Onion.Domain.ManageRequests.ManageRequestTimeline> ManageRequestTimelines { get; set; } = null!;
        public DbSet<Onion.Domain.Finance.AccountReceivable> AccountReceivables { get; set; } = null!;
        public DbSet<Onion.Domain.Finance.AccountPayable> AccountPayables { get; set; } = null!;
        public DbSet<Onion.Domain.Finance.PaymentPlan> PaymentPlans { get; set; } = null!;
        public DbSet<Onion.Domain.Finance.Installment> Installments { get; set; } = null!;
        public DbSet<Onion.Domain.Finance.CashSession> CashSessions { get; set; } = null!;
        public DbSet<Onion.Domain.Finance.Taxpayer> Taxpayers { get; set; } = null!;
        public DbSet<Onion.Domain.Billing.SubscriptionPlan> SubscriptionPlans { get; set; } = null!;
        public DbSet<Onion.Domain.Billing.CompanySubscription> CompanySubscriptions { get; set; } = null!;
        public DbSet<Onion.Domain.Requests.ProcessedRequest> ProcessedRequests { get; set; } = null!;
        // Credits module
        public DbSet<Onion.Domain.Credits.Credit> Credits { get; set; } = null!;
        public DbSet<Onion.Domain.Credits.CreditPayment> CreditPayments { get; set; } = null!;
        public DbSet<Onion.Domain.Credits.CreditStatusHistory> CreditStatusHistory { get; set; } = null!;
        // Appointments module
        public DbSet<Onion.Domain.Appointments.Appointment> Appointments { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.AppointmentService> AppointmentServices { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.AppointmentProfessional> AppointmentProfessionals { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.AppointmentProfessionalService> AppointmentProfessionalServices { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.AppointmentEmployeeAvailability> AppointmentEmployeeAvailabilities { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.AppointmentAvailabilityException> AppointmentAvailabilityExceptions { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.AppointmentSettings> AppointmentSettings { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.BookingPageSettings> BookingPageSettings { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.AppointmentStatusHistory> AppointmentStatusHistories { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.AppointmentRescheduleRequest> AppointmentRescheduleRequests { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.AppointmentNotification> AppointmentNotifications { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.Resource> Resources { get; set; } = null!;
        public DbSet<Onion.Domain.Appointments.Availability> Availabilities { get; set; } = null!;
        // Credit notes
        public DbSet<Onion.Domain.CreditNote> CreditNotes { get; set; } = null!;
        public DbSet<Onion.Domain.CreditNoteDetail> CreditNoteDetails { get; set; } = null!;
        public DbSet<Role> Roles { get; set; } = null!;
        public DbSet<Permission> Permissions { get; set; } = null!;
        public DbSet<Onion.Domain.DataExchange.ImportBatch> ImportBatches { get; set; } = null!;
        public DbSet<Onion.Domain.DataExchange.DataExchangeLog> DataExchangeLogs { get; set; } = null!;
        public DbSet<RolePermission> RolePermissions { get; set; } = null!;
        public DbSet<UserRole> UserRoles { get; set; } = null!;
        public DbSet<DeletionApprovalRequest> DeletionApprovalRequests { get; set; } = null!;
        public DbSet<ClerkUser> ClerkUsers { get; set; } = null!;
        public DbSet<ClerkOrganization> ClerkOrganizations { get; set; } = null!;
        public DbSet<ClerkOrganizationMember> ClerkOrganizationMembers { get; set; } = null!;
        public DbSet<Proyecto> Proyectos { get; set; } = null!;
        public DbSet<Onion.Domain.Quotations.Quotation> Quotations { get; set; } = null!;
        public DbSet<Onion.Domain.Quotations.QuotationDetail> QuotationDetails { get; set; } = null!;
        public DbSet<Onion.Domain.Distribution.DistributionRoute> DistributionRoutes { get; set; } = null!;
        public DbSet<Onion.Domain.Distribution.DistributionRouteItem> DistributionRouteItems { get; set; } = null!;
        public DbSet<Onion.Domain.Audit.FraudGuardianIncident> FraudGuardianIncidents { get; set; } = null!;
        public DbSet<Onion.Domain.Finance.BankReconciliationRecord> BankReconciliationRecords { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<Product>(entity =>
            {
                entity.Property(e => e.Barcode)
                    .IsRequired(false)
                    .HasDefaultValue(string.Empty);
                entity.Property(e => e.Brand)
                    .HasMaxLength(100)
                    .IsRequired(false);
                entity.Property(e => e.ImageUrl)
                    .HasMaxLength(500)
                    .IsRequired(false);
                entity.Property(e => e.ShortDescription)
                    .IsRequired(false)
                    .HasDefaultValue(string.Empty);
                entity.Property(e => e.Reference)
                    .IsRequired(false)
                    .HasDefaultValue(string.Empty);
            });

            modelBuilder.Entity<ClerkUser>(entity =>
            {
                entity.HasKey(e => e.ClerkUserId);
                entity.Property(e => e.ClerkUserId).HasMaxLength(64);
                entity.Property(e => e.Email).HasMaxLength(320);
                entity.Property(e => e.FirstName).HasMaxLength(150);
                entity.Property(e => e.LastName).HasMaxLength(150);
                entity.Property(e => e.ImageUrl).HasMaxLength(2048);
            });

            modelBuilder.Entity<UserCompany>(entity =>
            {
                entity.ToTable("UserCompanies");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Role).HasMaxLength(50).IsRequired();
                entity.HasIndex(e => new { e.UserId, e.CompanyId }).IsUnique();
                entity.HasIndex(e => new { e.UserId, e.IsDefault });
                entity.HasQueryFilter(e => !e.IsDeleted && e.Active &&
                    (this.IsGlobalTenantAccess || e.CompanyId == this.TenantCompanyIdForQuery));
            });

            modelBuilder.Entity<Onion.Domain.Requests.ProcessedRequest>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.IdempotencyKey).HasMaxLength(100).IsRequired();
                entity.Property(e => e.RequestPath).HasMaxLength(512).IsRequired();
                entity.Property(e => e.ResponseJson).IsRequired();
                entity.HasIndex(e => new { e.CompanyId, e.IdempotencyKey, e.RequestPath }).IsUnique();
                entity.HasIndex(e => e.ExpiresAtUtc);
                entity.HasQueryFilter(e => this.IsGlobalTenantAccess || e.CompanyId == this.TenantCompanyIdForQuery);
            });

            modelBuilder.Entity<Onion.Domain.Invoices.FiscalSequence>(entity =>
            {
                entity.Property(e => e.Prefix).HasMaxLength(3).IsRequired();
                entity.Property(e => e.RowVersion).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();
                entity.HasIndex(e => new { e.CompanyId, e.VoucherType }).IsUnique();
                entity.HasIndex(e => new { e.CompanyId, e.IsActive, e.ExpirationDate });
                entity.HasQueryFilter(e => this.IsGlobalTenantAccess || e.CompanyId == this.TenantCompanyIdForQuery);
            });

            modelBuilder.Entity<Onion.Domain.Finance.CashSession>(entity =>
            {
                entity.Property(e => e.OpeningAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.CurrentBalance).HasColumnType("decimal(18,2)");
                entity.Property(e => e.ExpectedCash).HasColumnType("decimal(18,2)");
                entity.Property(e => e.TotalIn).HasColumnType("decimal(18,2)").HasDefaultValue(0m);
                entity.Property(e => e.TotalOut).HasColumnType("decimal(18,2)").HasDefaultValue(0m);
                entity.Property(e => e.DeclaredCash).HasColumnType("decimal(18,2)");
                entity.Property(e => e.DeclaredCards).HasColumnType("decimal(18,2)");
                entity.Property(e => e.DeclaredTransfers).HasColumnType("decimal(18,2)");
                entity.Property(e => e.Difference).HasColumnType("decimal(18,2)");
                entity.Property(e => e.RowVersion).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();
                entity.HasIndex(e => new { e.CompanyId, e.CashierUserId })
                    .IsUnique()
                    .HasFilter(@"""Status"" = 1");
                entity.HasIndex(e => new { e.CompanyId, e.CashRegisterId })
                    .IsUnique()
                    .HasFilter(@"""Status"" = 1");
                entity.HasQueryFilter(e => this.IsGlobalTenantAccess || e.CompanyId == this.TenantCompanyIdForQuery);
            });
            // CashSession model configuration located above. Additional CashSession-related configuration
            // can be inserted here if needed (kept as a no-op placeholder for tooling that expects an insertion point).

            modelBuilder.Entity<Onion.Domain.Finance.Taxpayer>(entity =>
            {
                entity.Property(e => e.RncOrCedula).HasMaxLength(20).IsRequired();
                entity.Property(e => e.BusinessName).HasMaxLength(250).IsRequired();
                entity.Property(e => e.CommercialName).HasMaxLength(250);
                entity.Property(e => e.Category).HasMaxLength(150);
                entity.HasIndex(e => e.RncOrCedula).IsUnique();
            });

            modelBuilder.Entity<ClerkOrganization>(entity =>
            {
                entity.HasKey(e => e.ClerkOrganizationId);
                entity.Property(e => e.ClerkOrganizationId).HasMaxLength(64);
                entity.Property(e => e.Name).HasMaxLength(250).IsRequired();
                entity.Property(e => e.Slug).HasMaxLength(250);
            });

            modelBuilder.Entity<ClerkOrganizationMember>(entity =>
            {
                entity.HasKey(e => new { e.ClerkUserId, e.ClerkOrganizationId });
                entity.Property(e => e.ClerkUserId).HasMaxLength(64);
                entity.Property(e => e.ClerkOrganizationId).HasMaxLength(64);
                entity.Property(e => e.Role).HasMaxLength(100).IsRequired();
                entity.HasOne(e => e.User).WithMany(e => e.OrganizationMemberships)
                    .HasForeignKey(e => e.ClerkUserId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(e => e.Organization).WithMany(e => e.Members)
                    .HasForeignKey(e => e.ClerkOrganizationId).OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(e => e.ClerkOrganizationId);
            });

            modelBuilder.Entity<Proyecto>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.OrganizationId).HasMaxLength(64).IsRequired();
                entity.Property(e => e.Nombre).HasMaxLength(200).IsRequired();
                entity.Property(e => e.Descripcion).HasMaxLength(2000);
                entity.HasIndex(e => e.OrganizationId);
                entity.HasOne(e => e.Organization).WithMany(e => e.Proyectos)
                    .HasForeignKey(e => e.OrganizationId).OnDelete(DeleteBehavior.Restrict);
                 entity.HasQueryFilter(e => IsGlobalTenantAccess || e.OrganizationId == TenantOrganizationIdForQuery);
            });

            modelBuilder.Entity<Company>()
                .HasOne(c => c.Settings)
                .WithOne(s => s.Company)
                .HasForeignKey<CompanySettings>(s => s.CompanyId);
            modelBuilder.Entity<Company>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || !e.IsDeleted);

            modelBuilder.Entity<Product>(entity =>
            {
                entity.Property(e => e.RowVersion).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();
                entity.HasIndex(e => new { e.CompanyId, e.Stock, e.MinimumQuantity });
                entity.HasIndex(e => new { e.CompanyId, e.IsDeleted, e.Active, e.Barcode })
                    .HasDatabaseName("idx_products_company_code");
                entity.HasIndex(e => e.Description)
                    .HasMethod("gin")
                    .HasOperators("gin_trgm_ops");
            });

            modelBuilder.Entity<CashRegister>(entity =>
            {
                entity.ToTable(tb => tb.HasTrigger("TR_CashRegisters_ImmutableAfterClose"));
                entity.Property(e => e.OpeningAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.InitialAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.ExpectedAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.PhysicalCountAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.DifferenceAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.PhysicalCountBreakdownJson).HasColumnType("text");
                entity.Property(e => e.RowVersion).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();
                entity.HasIndex(e => new { e.CompanyId, e.Status });
                entity.HasIndex(e => new { e.CompanyId, e.OpenedByUserId })
                    .IsUnique()
                    .HasFilter(@"""Status"" IN (0, 1)");
            });

            modelBuilder.Entity<CashMovement>(entity =>
            {
                entity.ToTable(tb => tb.HasTrigger("TR_CashMovements_AppendOnly"));
                entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.Reason).HasMaxLength(500).IsRequired();
                entity.Property(e => e.RecordedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(e => e.RowVersion).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();
                entity.HasIndex(e => new { e.CompanyId, e.CashRegisterId, e.RecordedAt });
                entity.HasIndex(e => new { e.CompanyId, e.CashSessionId, e.RecordedAt });
            });

            modelBuilder.Entity<Onion.Domain.Invoices.InvoiceSequence>(entity =>
            {
                entity.HasIndex(e => new { e.CompanyId }).IsUnique();
                entity.Property(e => e.RowVersion).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();
            });

            modelBuilder.Entity<Sale>(entity =>
            {
                entity.HasIndex(e => new { e.CompanyId, e.Date })
                    .HasDatabaseName("idx_sales_company_date")
                    .IsDescending(false, true);
                entity.HasIndex(e => new { e.CompanyId, e.IdempotencyKey, e.IsDeleted })
                    .IsUnique()
                    .HasFilter(@"""IdempotencyKey"" IS NOT NULL AND ""IsDeleted"" = false");
                entity.Property(e => e.TaxRate).HasColumnType("decimal(18,2)");
                entity.Property(e => e.SubTotal).HasColumnType("decimal(18,2)");
                entity.Property(e => e.Discount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.Tax).HasColumnType("decimal(18,2)");
                entity.Property(e => e.TaxWithheld).HasColumnType("decimal(18,2)");
                entity.Property(e => e.LegalTip).HasColumnType("decimal(18,2)");
                entity.Property(e => e.RowVersion).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();
            });

            modelBuilder.Entity<SaleDetail>(entity =>
            {
                entity.HasIndex(e => new { e.SaleId, e.ProductId })
                    .HasDatabaseName("idx_saledetails_sale_product");
                entity.Property(e => e.Discount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.Tax).HasColumnType("decimal(18,2)");
            });

            modelBuilder.Entity<Payment>(entity =>
            {
                entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.AmountReceived).HasColumnType("decimal(18,2)");
                entity.Property(e => e.ChangeAmount).HasColumnType("decimal(18,2)");
                entity.HasIndex(e => new { e.CompanyId, e.CashSessionId });
            });

            modelBuilder.Entity<Onion.Domain.Finance.AccountReceivable>(entity =>
            {
                entity.HasIndex(e => new { e.CompanyId, e.SaleId })
                    .IsUnique()
                    .HasFilter(@"""SaleId"" IS NOT NULL AND ""IsDeleted"" = false");
                entity.Property(e => e.TotalAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.PaidAmount).HasColumnType("decimal(18,2)");
            });

            modelBuilder.Entity<Onion.Domain.Finance.CashSession>(entity =>
            {
                entity.Property(e => e.ExpectedCash).HasColumnType("decimal(18,2)");
                entity.Property(e => e.DeclaredCash).HasColumnType("decimal(18,2)");
                entity.Property(e => e.ExpectedAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.ActualAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.DeclaredCards).HasColumnType("decimal(18,2)");
                entity.Property(e => e.DeclaredTransfers).HasColumnType("decimal(18,2)");
                entity.Property(e => e.ClosingDenominationsJson).HasColumnType("text");
                entity.Property(e => e.DenominationsJson).HasColumnType("text");
                entity.Property(e => e.ClosingNotes).HasColumnType("text");
                entity.Property(e => e.CardBatchNumber).HasMaxLength(100);
                entity.Property(e => e.RetainedFloat).HasColumnType("decimal(18,2)");
                entity.Property(e => e.CashToDeposit).HasColumnType("decimal(18,2)");
                entity.Property(e => e.DepositDestination).HasMaxLength(250);
            });

            modelBuilder.Entity<CompanySettings>(entity =>
            {
                entity.Property(e => e.CashToleranceAmount).HasColumnType("decimal(18,2)");
            });

            modelBuilder.Entity<Onion.Domain.Invoices.FiscalDocument>(entity =>
            {
                entity.Property(e => e.DocumentKey).HasMaxLength(200).IsRequired();
                entity.Property(e => e.Ncf).HasMaxLength(30);
                entity.Property(e => e.EcfTrackId).HasMaxLength(200);
                entity.HasIndex(e => new { e.CompanyId, e.DocumentKey }).IsUnique();
                entity.HasIndex(e => new { e.CompanyId, e.Status, e.NextAttemptAt });
            });
            modelBuilder.Entity<Onion.Domain.Invoices.FiscalSubmissionAudit>(entity =>
            {
                entity.Property(e => e.EventType).HasMaxLength(50).IsRequired();
                entity.Property(e => e.PayloadHash).HasMaxLength(128);
                entity.HasIndex(e => new { e.CompanyId, e.FiscalDocumentId, e.OccurredAt });
            });


            // Use the DbContext property 'TenantCompanyId' so the filter reads tenant from the provider at query time.
            // Use null-check comparison to avoid accessing .Value in EF translation; compare nullable CompanyId to TenantCompanyId directly
             modelBuilder.Entity<Category>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Product>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Onion.Domain.Products.ProductType>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery || EF.Property<int>(e, "CompanyId") == 0);
             modelBuilder.Entity<Onion.Domain.CreditNote>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

             modelBuilder.Entity<Customer>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Supplier>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Purchase>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Sale>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Onion.Domain.Quotations.Quotation>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Return>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<CashRegister>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<CashMovement>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<CashRegisterPause>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Payment>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Onion.Domain.Invoices.FiscalDocument>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
             modelBuilder.Entity<Onion.Domain.Invoices.FiscalSubmissionAudit>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
            // Option A: User is scoped by tenant when tenant context is present, but accessible during global auth/login when TenantCompanyId is null.
            modelBuilder.Entity<User>().HasQueryFilter(e => !e.IsDeleted && (this.IsGlobalTenantAccess || !this.TenantCompanyId.HasValue || e.CompanyId == (int?)this.TenantCompanyIdForQuery));
            modelBuilder.Entity<Onion.Domain.Audit.AuditLog>().HasQueryFilter(e => this.IsGlobalTenantAccess || e.CompanyId == (int?)this.TenantCompanyIdForQuery);
             modelBuilder.Entity<CompanySettings>().HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Role>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
                entity.HasIndex(e => new { e.CompanyId, e.Name }).IsUnique();
                entity.HasQueryFilter(e => this.IsGlobalTenantAccess || e.CompanyId == this.TenantCompanyIdForQuery);
            });

            modelBuilder.Entity<Permission>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Module).HasMaxLength(100).IsRequired();
                entity.Property(e => e.Action).HasMaxLength(100).IsRequired();
                entity.HasIndex(e => new { e.Module, e.Action }).IsUnique();
            });

            modelBuilder.Entity<RolePermission>(entity =>
            {
                entity.HasKey(e => new { e.RoleId, e.PermissionId });
                entity.Property(e => e.CreateBy).HasMaxLength(450).IsRequired();
                entity.Property(e => e.ModifiedBy).HasMaxLength(450).IsRequired();
                entity.HasOne(e => e.Role).WithMany(e => e.RolePermissions).HasForeignKey(e => e.RoleId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(e => e.Permission).WithMany(e => e.RolePermissions).HasForeignKey(e => e.PermissionId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<UserRole>(entity =>
            {
                entity.HasKey(e => new { e.UserId, e.RoleId });
                entity.Property(e => e.CreateBy).HasMaxLength(450).IsRequired();
                entity.Property(e => e.ModifiedBy).HasMaxLength(450).IsRequired();
                entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(e => e.Role).WithMany(e => e.UserRoles).HasForeignKey(e => e.RoleId).OnDelete(DeleteBehavior.Cascade);
                entity.HasQueryFilter(e => this.IsGlobalTenantAccess || e.CompanyId == this.TenantCompanyIdForQuery);
                entity.HasIndex(e => new { e.CompanyId, e.UserId });
                entity.HasIndex(e => new { e.CompanyId, e.RoleId });
            });

            modelBuilder.Entity<DeletionApprovalRequest>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.EntityType).HasMaxLength(200).IsRequired();
                entity.Property(e => e.Status).HasMaxLength(30).IsRequired();
                entity.HasIndex(e => new { e.CompanyId, e.Status });
                entity.HasQueryFilter(e => this.IsGlobalTenantAccess || e.CompanyId == this.TenantCompanyIdForQuery);
            });

            // Ensure tenant query filters are applied for warehouse-related and invitation entities
            modelBuilder.Entity<Onion.Domain.Warehouses.Warehouse>()
                .HasIndex(e => new { e.CompanyId, e.Code })
                .IsUnique();

            modelBuilder.Entity<Onion.Domain.Warehouses.Inventory>()
                .HasIndex(e => new { e.CompanyId, e.ProductId, e.WarehouseId })
                .IsUnique();

            modelBuilder.Entity<Onion.Domain.Warehouses.Warehouse>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Warehouses.Inventory>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Warehouses.Movement>(entity =>
            {
                entity.HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);
                entity.Property(e => e.MovementNumber).HasMaxLength(100).IsRequired(false);
                entity.HasIndex(e => new { e.CompanyId, e.MovementNumber })
                    .HasFilter(@"""MovementNumber"" IS NOT NULL AND ""MovementNumber"" <> '' AND ""IsDeleted"" = false");
                entity.HasIndex(e => new { e.CompanyId, e.CreationDate });
            });

            modelBuilder.Entity<Onion.Domain.Warehouses.MovementDetail>()
                .HasOne(e => e.Movement)
                .WithMany(e => e.Details)
                .HasForeignKey(e => e.MovementId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<Onion.Domain.Inventory.InventoryMovement>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Invoices.InvoiceSequence>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Finance.AccountReceivable>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Finance.AccountPayable>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Billing.CompanySubscription>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            // Credits tenant filters
            modelBuilder.Entity<Onion.Domain.Credits.Credit>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Credits.CreditPayment>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Credits.CreditStatusHistory>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            // Configure relationships and indexes for Credits module
            modelBuilder.Entity<Onion.Domain.Credits.Credit>(eb =>
            {
                eb.HasMany(e => e.Payments)
                  .WithOne(p => p.Credit)
                  .HasForeignKey(p => p.CreditId)
                  .OnDelete(DeleteBehavior.Restrict);

                eb.HasMany(e => e.StatusHistory)
                  .WithOne(h => h.Credit)
                  .HasForeignKey(h => h.CreditId)
                  .OnDelete(DeleteBehavior.Restrict);

                eb.HasIndex("CompanyId");
            });

            modelBuilder.Entity<Onion.Domain.Credits.CreditPayment>(eb =>
            {
                eb.HasIndex(p => p.CreditId);
                eb.HasIndex("CompanyId");
            });

            modelBuilder.Entity<Onion.Domain.Credits.CreditStatusHistory>(eb =>
            {
                eb.HasIndex(h => h.CreditId);
                eb.HasIndex("CompanyId");
            });

            // Appointment module tenant filters
            modelBuilder.Entity<Onion.Domain.Appointments.Appointment>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentService>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentProfessional>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentProfessionalService>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentEmployeeAvailability>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentAvailabilityException>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentSettings>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.BookingPageSettings>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentStatusHistory>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentRescheduleRequest>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentNotification>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.Resource>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Appointments.Availability>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            // AppointmentService configuration
            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentService>(eb =>
            {
                eb.HasOne(s => s.Product)
                  .WithMany()
                  .HasForeignKey(s => s.ProductId)
                  .OnDelete(DeleteBehavior.Restrict);

                eb.HasIndex(s => new { s.CompanyId, s.ProductId }).IsUnique();
                eb.HasIndex("CompanyId");
            });

            // AppointmentProfessional configuration
            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentProfessional>(eb =>
            {
                eb.HasOne(p => p.User)
                  .WithMany()
                  .HasForeignKey(p => p.UserId)
                  .IsRequired(false)
                  .OnDelete(DeleteBehavior.Restrict);

                eb.HasIndex("CompanyId");
            });

            // AppointmentProfessionalService configuration
            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentProfessionalService>(eb =>
            {
                eb.HasOne(ps => ps.Professional)
                  .WithMany(p => p.ProfessionalServices)
                  .HasForeignKey(ps => ps.ProfessionalId)
                  .OnDelete(DeleteBehavior.Cascade);

                eb.HasOne(ps => ps.AppointmentService)
                  .WithMany(s => s.ProfessionalServices)
                  .HasForeignKey(ps => ps.AppointmentServiceId)
                  .OnDelete(DeleteBehavior.Cascade);

                eb.HasIndex(ps => new { ps.CompanyId, ps.ProfessionalId, ps.AppointmentServiceId }).IsUnique();
                eb.HasIndex("CompanyId");
            });

            // AppointmentEmployeeAvailability configuration
            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentEmployeeAvailability>(eb =>
            {
                eb.HasOne(a => a.Professional)
                  .WithMany(p => p.Availabilities)
                  .HasForeignKey(a => a.ProfessionalId)
                  .OnDelete(DeleteBehavior.Cascade);

                eb.HasIndex(a => new { a.CompanyId, a.ProfessionalId, a.DayOfWeek });
                eb.HasIndex("CompanyId");
            });

            // AppointmentAvailabilityException configuration
            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentAvailabilityException>(eb =>
            {
                eb.HasOne(ex => ex.Professional)
                  .WithMany(p => p.Exceptions)
                  .HasForeignKey(ex => ex.ProfessionalId)
                  .OnDelete(DeleteBehavior.Cascade);

                eb.HasIndex(ex => new { ex.CompanyId, ex.ProfessionalId, ex.Date });
                eb.HasIndex("CompanyId");
            });

            // AppointmentSettings configuration
            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentSettings>(eb =>
            {
                eb.HasIndex(s => s.CompanyId).IsUnique();
            });

            // BookingPageSettings configuration
            modelBuilder.Entity<Onion.Domain.Appointments.BookingPageSettings>(eb =>
            {
                eb.HasIndex(b => b.Slug).IsUnique();
                eb.HasIndex(b => b.CompanyId).IsUnique();
            });

            // Appointment configuration
            modelBuilder.Entity<Onion.Domain.Appointments.Appointment>(eb =>
            {
                eb.HasOne(a => a.Customer)
                  .WithMany()
                  .HasForeignKey(a => a.CustomerId)
                  .IsRequired(false)
                  .OnDelete(DeleteBehavior.Restrict);

                eb.HasOne(a => a.AppointmentService)
                  .WithMany()
                  .HasForeignKey(a => a.AppointmentServiceId)
                  .IsRequired(false)
                  .OnDelete(DeleteBehavior.Restrict);

                eb.HasOne(a => a.Professional)
                  .WithMany()
                  .HasForeignKey(a => a.ProfessionalId)
                  .IsRequired(false)
                  .OnDelete(DeleteBehavior.Restrict);

                eb.HasOne(a => a.Sale)
                  .WithMany()
                  .HasForeignKey(a => a.SaleId)
                  .IsRequired(false)
                  .OnDelete(DeleteBehavior.Restrict);

                // Optional relationship to legacy Resource
                eb.HasOne<Onion.Domain.Appointments.Resource>()
                  .WithMany()
                  .HasForeignKey("ResourceId")
                  .IsRequired(false)
                  .OnDelete(DeleteBehavior.Restrict);

                // Unique 1-to-1 invoicing constraint: An appointment can only be linked to at most one sale, and a sale to at most one appointment
                eb.HasIndex(a => a.SaleId)
                  .IsUnique()
                  .HasFilter("\"SaleId\" IS NOT NULL");

                eb.HasIndex(a => new { a.CompanyId, a.BookingCode })
                  .IsUnique()
                  .HasFilter("\"BookingCode\" IS NOT NULL");

                eb.HasIndex(a => new { a.CompanyId, a.ProfessionalId, a.StartAt, a.EndAt });
                eb.HasIndex("CompanyId");
                eb.HasIndex(a => a.ManagementTokenHash);
            });

            // AppointmentStatusHistory configuration
            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentStatusHistory>(eb =>
            {
                eb.HasOne(h => h.Appointment)
                  .WithMany(a => a.StatusHistories)
                  .HasForeignKey(h => h.AppointmentId)
                  .OnDelete(DeleteBehavior.Cascade);

                eb.HasIndex(h => h.AppointmentId);
                eb.HasIndex("CompanyId");
            });

            // AppointmentRescheduleRequest configuration
            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentRescheduleRequest>(eb =>
            {
                eb.HasOne(r => r.Appointment)
                  .WithMany(a => a.RescheduleRequests)
                  .HasForeignKey(r => r.AppointmentId)
                  .OnDelete(DeleteBehavior.Cascade);

                eb.HasIndex(r => r.AppointmentId);
                eb.HasIndex("CompanyId");
            });

            // AppointmentNotification configuration
            modelBuilder.Entity<Onion.Domain.Appointments.AppointmentNotification>(eb =>
            {
                eb.HasOne(n => n.Appointment)
                  .WithMany(a => a.Notifications)
                  .HasForeignKey(n => n.AppointmentId)
                  .OnDelete(DeleteBehavior.Cascade);

                eb.HasIndex(n => n.AppointmentId);
                eb.HasIndex("CompanyId");
            });

            // Resource-Availability relationship (legacy compatibility)
            modelBuilder.Entity<Onion.Domain.Appointments.Resource>(eb =>
            {
                eb.HasMany(r => r.Availabilities)
                  .WithOne(a => a.Resource)
                  .HasForeignKey(a => a.ResourceId)
                  .OnDelete(DeleteBehavior.Restrict);

                eb.HasIndex("CompanyId");
            });

            modelBuilder.Entity<Onion.Domain.Appointments.Availability>(eb =>
            {
                eb.HasIndex(a => a.ResourceId);
                eb.HasIndex("CompanyId");
            });

            // Invitation entity exists under Domain.Invitations and must be tenant-scoped
            modelBuilder.Entity<Onion.Domain.Invitations.Invitation>()
                .HasQueryFilter(e => EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            // Enforce strict global tenant isolation on all remaining tenant-owned entities
            modelBuilder.Entity<Onion.Domain.Purchases.PurchaseOrderReceipt>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.ManageRequests.ManageRequest>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.DataExchange.ImportBatch>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.DataExchange.DataExchangeLog>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Distribution.DistributionRoute>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Audit.FraudGuardianIncident>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            modelBuilder.Entity<Onion.Domain.Finance.BankReconciliationRecord>()
                .HasQueryFilter(e => this.IsGlobalTenantAccess || EF.Property<int>(e, "CompanyId") == this.TenantCompanyIdForQuery);

            // AccountReceivable relationships
            modelBuilder.Entity<Onion.Domain.Finance.PaymentPlan>()
                .HasMany(p => p.Installments)
                .WithOne()
                .HasForeignKey("PaymentPlanId")
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<Onion.Domain.Finance.Installment>()
                .Property(i => i.Status)
                .HasConversion<int>();

            modelBuilder.Entity<Onion.Domain.Users.RefreshToken>()
                .HasIndex(rt => new { rt.UserId, rt.CompanyId, rt.TokenHash })
                .IsUnique();

            modelBuilder.Entity<Onion.Domain.Users.RefreshToken>()
                .HasOne(rt => rt.User)
                .WithMany()
                .HasForeignKey(rt => rt.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        }

        
        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            base.ConfigureConventions(configurationBuilder);

            configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
            configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
        }

        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            ValidateTenantWriteScope();
            var now = DateTime.UtcNow;
            var auditEntries = ChangeTracker.Entries()
                .Where(e => e.Entity is Onion.Common.Models.IAuditableEntity && e.Entity is not Onion.Domain.Audit.AuditLog &&
                    (e.State == EntityState.Added || e.State == EntityState.Modified || e.State == EntityState.Deleted))
                .ToList();
            var currentUser = _currentUserService;
            var actor = currentUser?.UserId?.ToString()
                ?? currentUser?.UserEmail
                ?? "system";
            var pendingAuditLogs = new List<(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry Entry, Onion.Domain.Audit.AuditLog AuditLog)>();

            foreach (var entry in auditEntries)
            {
                var entity = (Onion.Common.Models.IAuditableEntity)entry.Entity;
                var changes = new Dictionary<string, object?>();
                foreach (var property in entry.Properties)
                {
                    if (entry.State == EntityState.Added &&
                        property.Metadata.Name == "Id" &&
                        property.CurrentValue is int id &&
                        id <= 0)
                        continue;

                    if (entry.State == EntityState.Added)
                        changes[property.Metadata.Name] = new { Old = (object?)null, New = property.CurrentValue };
                    else if (entry.State == EntityState.Deleted)
                        changes[property.Metadata.Name] = new { Old = property.OriginalValue, New = (object?)null };
                    else if (!Equals(property.OriginalValue, property.CurrentValue))
                        changes[property.Metadata.Name] = new { Old = property.OriginalValue, New = property.CurrentValue };
                }

                if (entry.State == EntityState.Added)
                {
                    entity.CreationDate = now;
                    if (string.IsNullOrWhiteSpace(entity.CreateBy))
                        entity.CreateBy = actor;
                    entity.ModifiedBy = actor;
                    // Set CompanyId only from the effective tenant source. Never accept a
                    // client-supplied CompanyId that belongs to another tenant.
                    var tenantId = this.TenantCompanyId;
                    var prop = entry.Properties.FirstOrDefault(p => string.Equals(p.Metadata.Name, "CompanyId", StringComparison.OrdinalIgnoreCase));

                    var isUserEntity = entry.Entity is User;
                    var isRefreshToken = entry.Entity is Onion.Domain.Users.RefreshToken;

                    if (prop != null && tenantId.HasValue && tenantId.Value > 0)
                    {
                        if (!isRefreshToken)
                        {
                            if (prop.CurrentValue is int requestedCompanyId && requestedCompanyId > 0 && requestedCompanyId != tenantId.Value)
                                throw new InvalidOperationException($"Tenant isolation violation: entity {entry.Metadata.ClrType.Name} belongs to company {requestedCompanyId}, current company is {tenantId.Value}.");

                            if (prop.CurrentValue == null || (prop.CurrentValue is int currentCompanyId && currentCompanyId == 0))
                                prop.CurrentValue = tenantId.Value;
                        }
                    }
                    else if (prop != null)
                    {
                        // If entity already has a valid CompanyId assigned, accept it
                        if (prop.CurrentValue is int validCompanyId && validCompanyId > 0)
                        {
                            // Already has valid tenant assigned by application service
                        }
                        else
                        {
                            // Tenant-owned users and entities require an active tenant context.
                            var userCompanyId = isUserEntity ? (entry.Entity as User)?.CompanyId : null;
                            if ((!isRefreshToken || userCompanyId is > 0) &&
                                !IsGlobalTenantAccess)
                                throw new InvalidOperationException($"Tenant context is required to insert tenant-owned entity {entry.Metadata.ClrType.Name}.");
                        }
                    }
                }

                var companyProperty = entry.Properties.FirstOrDefault(p => string.Equals(p.Metadata.Name, "CompanyId", StringComparison.OrdinalIgnoreCase));
                var isUser = entry.Entity is User;
                var isToken = entry.Entity is Onion.Domain.Users.RefreshToken;
                if (companyProperty != null && !IsGlobalTenantAccess)
                {
                    var tenantId = this.TenantCompanyId;
                    var currentCompanyId = companyProperty.CurrentValue is int current ? current : 0;
                    var originalCompanyId = companyProperty.OriginalValue is int original ? original : currentCompanyId;

                    if (!tenantId.HasValue || tenantId.Value <= 0)
                    {
                        // A valid CompanyId already assigned by an authenticated service is sufficient
                        // when the request tenant provider is unavailable. Never accept a missing or
                        // zero tenant for tenant-owned entities.
                        if (!isUser && !isToken && currentCompanyId <= 0 && originalCompanyId <= 0)
                            throw new InvalidOperationException($"Tenant context is required for entity {entry.Metadata.ClrType.Name}.");
                    }
                    else if ((currentCompanyId > 0 && currentCompanyId != tenantId.Value) ||
                             (originalCompanyId > 0 && originalCompanyId != tenantId.Value))
                    {
                        if (!isUser && !isToken)
                            throw new InvalidOperationException($"Tenant isolation violation: entity {entry.Metadata.ClrType.Name} does not belong to the current company.");
                    }
                }
                if (entry.State != EntityState.Added)
                {
                    entity.ModificationDate = now;
                    entity.ModifiedBy = actor;
                }

                var entityName = entry.Metadata.ClrType.Name;
                var auditCompanyId = companyProperty?.CurrentValue is int currentAuditCompanyId && currentAuditCompanyId > 0
                    ? currentAuditCompanyId
                    : companyProperty?.OriginalValue is int originalAuditCompanyId && originalAuditCompanyId > 0
                        ? originalAuditCompanyId
                        : (int?)null;

                var auditLog = new Onion.Domain.Audit.AuditLog
                {
                    CompanyId = auditCompanyId,
                    UserId = currentUser?.UserId,
                    UserEmail = currentUser?.UserEmail,
                    UserRole = currentUser?.UserRole,
                    IpAddress = currentUser?.IpAddress,
                    UserAgent = currentUser?.UserAgent,
                    Action = entry.State == EntityState.Added ? "Insert" : entry.State == EntityState.Deleted ? "Delete" : "Update",
                    Entity = entityName,
                    EntityName = entityName,
                    EntityId = entry.Properties.FirstOrDefault(p => p.Metadata.Name == "Id")?.CurrentValue as int?,
                    PerformedBy = currentUser?.UserId?.ToString() ?? "system",
                    Timestamp = now,
                    AuditPayload = JsonSerializer.Serialize(changes),
                    Details = JsonSerializer.Serialize(changes)
                };
                AuditLogs.Add(auditLog);
                pendingAuditLogs.Add((entry, auditLog));
            }

            ValidateTenantWriteScope();
            var savedCount = await base.SaveChangesAsync(cancellationToken);
            var auditLogsNeedingEntityIds = 0;
            foreach (var (entry, auditLog) in pendingAuditLogs)
            {
                if (auditLog.EntityId is > 0) continue;

                var idValue = entry.Properties.FirstOrDefault(p => p.Metadata.Name == "Id")?.CurrentValue;
                if (idValue is int entityId && entityId > 0)
                {
                    auditLog.EntityId = entityId;
                    auditLogsNeedingEntityIds++;
                }
            }

            if (auditLogsNeedingEntityIds > 0)
                savedCount += await base.SaveChangesAsync(cancellationToken);

            return savedCount;
        }

    

    public sealed class UtcDateTimeConverter : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>
    {
        public UtcDateTimeConverter() : base(
            v => v.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : v.ToUniversalTime(),
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
        { }
    }

    public sealed class NullableUtcDateTimeConverter : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>
    {
        public NullableUtcDateTimeConverter() : base(
            v => !v.HasValue ? v : (v.Value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v.Value.ToUniversalTime()),
            v => !v.HasValue ? v : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc))
        { }
    }

    }
}
