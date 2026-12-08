
using Microsoft.AspNetCore.Mvc;
using Onion.BussinesLogic.Services.Abstract;
using Onion.BussinesLogic.Dtos;
using Onion.Domain;
using Onion.Common.Exceptions;
using Onion.Common.Models;
using Onion.Common.Services;
using Onion.DataAccess.Repositories.Concrete;
using Onion.Domain.Finance;

namespace Onion.Controllers
{
    [Route("[controller]")]
    [Route("account-receivable")]
    [Route("account-receivables")]
    [ApiController]
    public class AccountReceivableController : ControllerBase
    {
        private readonly IAccountReceivableService _service;
        private readonly IGlobalizationService _globalization;
        private readonly IUnitOfWork _uow;
        private readonly ISaleService _saleService;
        private readonly ICurrentUserService _currentUser;

        public AccountReceivableController(IAccountReceivableService service, IGlobalizationService globalization, IUnitOfWork uow, ISaleService saleService, ICurrentUserService currentUser)
        {
            _service = service;
            _globalization = globalization;
            _uow = uow;
            _saleService = saleService;
            _currentUser = currentUser;
        }

        // GET /v1/AccountReceivable
        [HttpGet]
        public async Task<IActionResult> GetAll([FromQuery] int? pageNumber = null, [FromQuery] int? pageSize = null, [FromQuery] string? search = null, [FromQuery] string? status = null)
        {
            var list = (await _uow.AccountReceivables.FindAsync(a => a.Active && !a.IsDeleted)).ToList();

            // Filter by status if provided
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (Enum.TryParse<ReceivableStatus>(status, true, out var st))
                    list = list.Where(a => a.Status == st).ToList();
            }

            // Search by customer name, identification or sale id
            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search.Trim().ToLowerInvariant();
                // load customers to filter
                var customers = (await _uow.Customers.ListAsync()).ToList();
                list = list.Where(a =>
                    (a.SaleId.HasValue && a.SaleId.Value.ToString() == s) ||
                    (a.CustomerId.HasValue && (customers.FirstOrDefault(c => c.Id == a.CustomerId.Value)?.Name ?? string.Empty).ToLowerInvariant().Contains(s))
                ).ToList();
            }

            var total = list.Count;
            if (pageNumber.HasValue)
            {
                var pn = Math.Max(1, pageNumber.Value);
                var ps = pageSize.HasValue ? Math.Clamp(pageSize.Value, 1, 100) : 20;
                var items = list.Skip((pn - 1) * ps).Take(ps).Select(a => new
                {
                    id = a.Id,
                    companyId = a.CompanyId,
                    customerId = a.CustomerId,
                    saleId = a.SaleId,
                    totalAmount = a.TotalAmount,
                    paidAmount = a.PaidAmount,
                    pendingAmount = a.Balance,
                    status = a.Status.ToString(),
                    dueDate = a.DueDate
                }).ToList();
                return Ok(ApiResponse<object>.Ok(new { items, pageNumber = pn, pageSize = ps, total }));
            }

            var all = list.Select(a => new
            {
                id = a.Id,
                companyId = a.CompanyId,
                customerId = a.CustomerId,
                saleId = a.SaleId,
                totalAmount = a.TotalAmount,
                paidAmount = a.PaidAmount,
                pendingAmount = a.Balance,
                status = a.Status.ToString(),
                dueDate = a.DueDate
            }).ToList();

            return Ok(ApiResponse<object>.Ok(all));
        }

        [HttpGet("due-soon")]
        public async Task<IActionResult> GetDueSoon([FromQuery] int days = 7)
        {
            var items = await _service.GetDueSoonAsync(days);
            return Ok(items);
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> GetById(int id)
        {
            var ar = await _uow.AccountReceivables.GetByIdAsync(id);
            if (ar == null)
            {
                int? targetSaleId = id;
            ar = (await _uow.AccountReceivables.FindAsync(a => a.SaleId == targetSaleId)).FirstOrDefault();
            }
            if (ar == null) return NotFound(ApiResponse<object>.Fail("AccountReceivable not found"));

            // Load customer
            Onion.Domain.Customer? customer = null;
            if (ar.CustomerId.HasValue)
                customer = await _uow.Customers.GetByIdAsync(ar.CustomerId.Value);

            // Load payments for related sale
            var payments = new System.Collections.Generic.List<object>();
            if (ar.SaleId.HasValue)
            {
                int? targetPaySaleId = ar.SaleId;
                var payList = (await _uow.Payments.FindAsync(p => p.SaleId == targetPaySaleId)).ToList();
                payments = payList.Select(p => new { id = p.Id, amount = p.Amount, date = p.CreationDate, method = p.PaymentMethod.ToString(), reference = p.Reference }).ToList<object>();
            }

            var dto = new
            {
                id = ar.Id,
                companyId = ar.CompanyId,
                customer = customer == null ? null : new { id = customer.Id, name = customer.Name, email = customer.Email, phone = customer.Phone },
                saleId = ar.SaleId,
                totalAmount = ar.TotalAmount,
                paidAmount = ar.PaidAmount,
                pendingAmount = ar.Balance,
                status = ar.Status.ToString(),
                dueDate = ar.DueDate,
                payments = payments
            };

            return Ok(Onion.Common.Models.ApiResponse<object>.Ok(dto));
        }

        // POST /v1/AccountReceivable
        [HttpPost]
        public async Task<IActionResult> CreateReceivable([FromBody] CreateReceivableRequest req)
        {
            if (req == null) return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("Body required"));
            var companyId = ResolveCompanyId(req.CompanyId);

            // If client provided sale details in the receivable creation, create the sale first
            int? createdSaleId = req.SaleId;
            if ((createdSaleId == null || createdSaleId == 0) && req.Details != null && req.Details.Any())
            {
                var sale = new Sale
                {
                    CompanyId = companyId,
                    CustomerId = req.CustomerId,
                    Total = req.TotalAmount,
                    PaidAmount = req.PaidAmount,
                    DueDate = req.DueDate,
                    PaymentType = req.PaidAmount >= req.TotalAmount ? PaymentType.CASH : PaymentType.CREDIT,
                    Details = req.Details.Select(d => new SaleDetail { ProductId = d.ProductId, Quantity = d.Quantity, UnitPrice = d.UnitPrice }).ToList()
                };

                var createdSale = await _saleService.CreateAsync(sale);
                createdSaleId = createdSale.Id;

                // If there is an initial payment, record it using sale payment flow (this will also create a cash movement if cashRegisterId provided)
                if (req.PaidAmount > 0 && req.Payment != null)
                {
                    var pay = new Payment { CompanyId = companyId, Amount = req.PaidAmount, CreateBy = req.Payment.Reference };
                    await _saleService.AddPaymentAsync(createdSale.Id, pay, req.Payment.Method, req.Payment.CashRegisterId);
                }
            }

            var ar = new Onion.Domain.Finance.AccountReceivable
            {
                CompanyId = companyId,
                CustomerId = req.CustomerId,
                SaleId = createdSaleId,
                TotalAmount = req.TotalAmount,
                PaidAmount = req.PaidAmount,
                DueDate = req.DueDate ?? DateTime.UtcNow.AddDays(30),
                Status = req.PaidAmount >= req.TotalAmount ? ReceivableStatus.Paid : ReceivableStatus.Open
            };

            Onion.Domain.Finance.PaymentPlan? plan = null;
            if (req.Plan != null)
            {
                // Parse frequency string to enum, default to Monthly
                var freq = PaymentFrequency.Monthly;
                if (!string.IsNullOrWhiteSpace(req.Plan.Frequency))
                {
                    Enum.TryParse<PaymentFrequency>(req.Plan.Frequency, true, out freq);
                }

                plan = new PaymentPlan
                {
                    InstallmentAmount = req.Plan.InstallmentAmount,
                    TotalInstallments = req.Plan.TotalInstallments,
                    Frequency = freq,
                    StartDate = req.Plan.StartsAt ?? DateTime.UtcNow
                };
            }

            var created = await _service.CreateWithPlanAsync(ar, plan);

            return CreatedAtAction(nameof(GetById), new { id = created.Id }, ApiResponse<object>.Ok(created, "Account receivable created"));
        }

        [HttpGet("{id}/installments")]
        public async Task<IActionResult> GetInstallments(int id)
        {
            // find payment plan for this receivable
            var plans = (await _uow.PaymentPlans.FindAsync(p => p.AccountReceivableId == id)).ToList();
            if (!plans.Any()) return Ok(ApiResponse<object>.Ok(new List<object>()));
            var plan = plans.First();
            var installments = await _service.GetInstallmentsAsync(plan.Id);
            return Ok(ApiResponse<object>.Ok(installments));
        }

        [HttpPost("{id}/installments/{installmentId}/pay")]
        public async Task<IActionResult> PayInstallment(int id, int installmentId, [FromBody] PaymentRequest req)
        {
            if (req.Amount <= 0) return BadRequest(ApiResponse<object>.Fail("Amount must be greater than zero"));
            var receivable = await _uow.AccountReceivables.GetByIdAsync(id);
            if (receivable is null) return NotFound(ApiResponse<object>.Fail("Account receivable not found"));
            var plan = (await _uow.PaymentPlans.FindAsync(p => p.AccountReceivableId == receivable.Id)).FirstOrDefault();
            var installment = plan is null
                ? null
                : (await _service.GetInstallmentsAsync(plan.Id)).FirstOrDefault(i => i.Id == installmentId);
            if (installment is null) return NotFound(ApiResponse<object>.Fail("Installment does not belong to the account receivable"));

            await using var transaction = await _uow.BeginTransactionAsync();
            await _service.PayInstallmentAsync(installmentId, req.Amount);

            // Optionally record CashMovement if method is cash (supports both Method and PaymentMethod, and ES/EN labels)
            var rawInstallmentMethod = !string.IsNullOrWhiteSpace(req.Method) ? req.Method : req.PaymentMethod;
            var isCashInstallment = !string.IsNullOrWhiteSpace(rawInstallmentMethod) &&
                (rawInstallmentMethod.Equals("CASH", StringComparison.OrdinalIgnoreCase) ||
                 rawInstallmentMethod.Contains("EFECTIVO", StringComparison.OrdinalIgnoreCase));
            if (isCashInstallment && req.Amount > 0)
            {
                int? cashRegisterId = req.CashRegisterId;
                CashSession? session = null;
                CashRegister? register = null;

                if (cashRegisterId is > 0)
                {
                    register = await _uow.CashRegisters.GetByIdAsync(cashRegisterId.Value);
                    if (register != null && register.CompanyId == receivable.CompanyId && register.IsOpen)
                    {
                        session = (await _uow.CashSessions.FindAsync(s => s.CashRegisterId == register.Id && s.Status == CashSessionStatus.Open)).FirstOrDefault();
                    }
                }

                if (session == null)
                {
                    var openSessions = await _uow.CashSessions.FindAsync(s => s.CompanyId == receivable.CompanyId && s.Status == CashSessionStatus.Open);
                    session = openSessions.OrderByDescending(s => s.OpenedAt).FirstOrDefault();
                    if (session != null)
                    {
                        register = await _uow.CashRegisters.GetByIdAsync(session.CashRegisterId);
                    }
                }

                if (session != null && register != null)
                {
                    var cm = new Onion.Domain.CashMovement
                    {
                        CompanyId = receivable.CompanyId,
                        CashRegisterId = register.Id,
                        CashSessionId = session.Id,
                        Type = CashMovementType.ReceivablePayment,
                        Amount = req.Amount,
                        Reason = $"Pago de cuota {installmentId}",
                        Description = $"Installment payment {installmentId}",
                        CreateBy = _currentUser.UserId?.ToString() ?? "system"
                    };
                    await _uow.CashMovements.AddAsync(cm);
                    await _uow.SaveChangesAsync();
                }
                else
                {
                    throw new CustomException(new Error { Code = "CASH_SESSION_REQUIRED", Message = "No hay un turno de caja abierto para registrar este cobro en efectivo. Por favor abra la caja.", Language = "ES" });
                }
            }

            await transaction.CommitAsync();
            return NoContent();
        }

        [HttpPost("{id}/payments")]
        public async Task<IActionResult> RegisterPayment(int id, [FromBody] PaymentRequest req)
        {
            // Validate amount
            if (req.Amount <= 0) return BadRequest(ApiResponse<object>.Fail("Amount must be greater than zero"));

            // Fetch receivable to determine linked sale (support by Id or SaleId)
            var ar = await _uow.AccountReceivables.GetByIdAsync(id);
            if (ar == null)
            {
                int? targetSaleId2 = id;
                ar = (await _uow.AccountReceivables.FindAsync(a => a.SaleId == targetSaleId2)).FirstOrDefault();
            }
            if (ar == null)
            {
                var sale = await _uow.Sales.GetByIdAsync(id);
                if (sale != null)
                {
                    ar = new Onion.Domain.Finance.AccountReceivable
                    {
                        CompanyId = sale.CompanyId,
                        CustomerId = sale.CustomerId,
                        SaleId = sale.Id,
                        TotalAmount = sale.Total,
                        PaidAmount = sale.PaidAmount,
                        DueDate = sale.DueDate ?? sale.Date.AddDays(30),
                        Status = sale.PaidAmount >= sale.Total ? ReceivableStatus.Paid : ReceivableStatus.Open
                    };
                    await _uow.AccountReceivables.AddAsync(ar);
                    await _uow.SaveChangesAsync();
                }
                else
                {
                    throw new CustomException(new Error { Code = "NOT_FOUND", Message = "AccountReceivable not found", Language = "EN" });
                }
            }

            await using var transaction = await _uow.BeginTransactionAsync();

            var rawPayMethod = !string.IsNullOrWhiteSpace(req.Method) ? req.Method : req.PaymentMethod;
            // Register payment record if there is an associated sale
            if (ar.SaleId.HasValue)
            {
                var method = Onion.Domain.PaymentMethod.OTHER;
                if (!string.IsNullOrWhiteSpace(rawPayMethod))
                {
                    if (Enum.TryParse<Onion.Domain.PaymentMethod>(rawPayMethod, true, out var parsedMethod))
                        method = parsedMethod;
                    else if (rawPayMethod.Contains("CASH", StringComparison.OrdinalIgnoreCase) || rawPayMethod.Contains("Efectivo", StringComparison.OrdinalIgnoreCase))
                        method = Onion.Domain.PaymentMethod.CASH;
                    else if (rawPayMethod.Contains("TRANS", StringComparison.OrdinalIgnoreCase))
                        method = Onion.Domain.PaymentMethod.TRANSFER;
                    else if (rawPayMethod.Contains("CARD", StringComparison.OrdinalIgnoreCase) || rawPayMethod.Contains("Tarj", StringComparison.OrdinalIgnoreCase))
                        method = Onion.Domain.PaymentMethod.CARD;
                }

                var payment = new Onion.Domain.Payment
                {
                    SaleId = ar.SaleId.Value,
                    CompanyId = ar.CompanyId,
                    Amount = req.Amount,
                    PaymentMethod = method,
                    Reference = req.Reference
                };
                await _uow.Payments.AddAsync(payment);
            }

            // Update account receivable totals and linked sale
            await _service.RegisterPaymentAsync(ar.Id, req.Amount);

            // Record cash movement for cash payments only when a valid open session exists.
            var isCashReceivablePay = !string.IsNullOrWhiteSpace(rawPayMethod) &&
                (rawPayMethod.Equals("CASH", StringComparison.OrdinalIgnoreCase) ||
                 rawPayMethod.Contains("EFECTIVO", StringComparison.OrdinalIgnoreCase));
            if (isCashReceivablePay)
            {
                int? cashRegisterId = req.CashRegisterId;
                CashSession? session = null;
                CashRegister? register = null;

                if (cashRegisterId is > 0)
                {
                    register = await _uow.CashRegisters.GetByIdAsync(cashRegisterId.Value);
                    if (register != null && register.CompanyId == ar.CompanyId && register.IsOpen)
                    {
                        session = (await _uow.CashSessions.FindAsync(s => s.CashRegisterId == register.Id && s.Status == CashSessionStatus.Open)).FirstOrDefault();
                    }
                }

                if (session == null)
                {
                    var openSessions = await _uow.CashSessions.FindAsync(s => s.CompanyId == ar.CompanyId && s.Status == CashSessionStatus.Open);
                    session = openSessions.OrderByDescending(s => s.OpenedAt).FirstOrDefault();
                    if (session != null)
                    {
                        register = await _uow.CashRegisters.GetByIdAsync(session.CashRegisterId);
                    }
                }

                if (session != null && register != null)
                {
                    var cm = new Onion.Domain.CashMovement
                    {
                        CashRegisterId = register.Id,
                        CashSessionId = session.Id,
                        Amount = req.Amount,
                        Description = $"Cobro Deuda AR #{ar.Id}",
                        Reason = $"Cobro Deuda AR #{ar.Id}",
                        Type = Onion.Domain.Finance.CashMovementType.ReceivablePayment,
                        CompanyId = ar.CompanyId,
                        CreateBy = _currentUser.UserId?.ToString() ?? "system"
                    };
                    await _uow.CashMovements.AddAsync(cm);
                    await _uow.SaveChangesAsync();
                }
                else
                {
                    throw new CustomException(new Error { Code = "CASH_SESSION_REQUIRED", Message = "No hay un turno de caja abierto para registrar este cobro en efectivo. Por favor abra la caja.", Language = "ES" });
                }
            }

            await transaction.CommitAsync();
            return NoContent();
        }

        [HttpPost("{id:int}/reopen")]
        public async Task<IActionResult> Reopen(int id, [FromBody] ReopenReceivableRequest? req)
        {
            var ar = await _uow.AccountReceivables.GetByIdAsync(id);
            if (ar == null)
            {
                int? targetSaleId = id;
                ar = (await _uow.AccountReceivables.FindAsync(a => a.SaleId == targetSaleId)).FirstOrDefault();
            }
            if (ar == null) return NotFound(ApiResponse<object>.Fail("Cuenta por cobrar no encontrada."));

            ar.Status = ReceivableStatus.Open;
            ar.SettledDate = null;
            ar.ModifiedBy = _currentUser.UserId?.ToString() ?? "System";
            await _uow.SaveChangesAsync();

            return Ok(ApiResponse<object>.Ok(new
            {
                id = ar.Id,
                status = ar.Status.ToString(),
                pendingAmount = ar.Balance,
                reason = req?.Reason
            }, "Cuenta por cobrar reactivada correctamente."));
        }

        public record ReopenReceivableRequest(string? Reason = null);

        private int ResolveCompanyId(int requestedCompanyId)
        {
            if (_currentUser.IsGlobalAdministrator && requestedCompanyId > 0)
                return requestedCompanyId;
            if (_currentUser.CompanyId is not > 0)
                throw new TenantRequiredException();
            if (requestedCompanyId > 0 && requestedCompanyId != _currentUser.CompanyId.Value)
                throw new CustomException(new Error { Code = "FORBIDDEN", Message = "The requested company does not match the authenticated tenant.", Language = "EN" });
            return _currentUser.CompanyId.Value;
        }
    }

    public record PaymentRequest(decimal Amount, string? Method = null, string? PaymentMethod = null, string? Reference = null, string? Notes = null, DateTime? Date = null, int? CashRegisterId = null);

    public record CreateReceivableRequest(int CompanyId, int? CustomerId, int? SaleId, decimal TotalAmount, decimal PaidAmount = 0m, DateTime? DueDate = null, PaymentPlanRequest? Plan = null,
        System.Collections.Generic.IEnumerable<Onion.BussinesLogic.Dtos.SaleDetailDto>? Details = null, PaymentRequest? Payment = null);

    public record PaymentPlanRequest(decimal InstallmentAmount, int TotalInstallments, string Frequency, DateTime? StartsAt = null);
}

