using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Onion.BussinesLogic.Services.Abstract;
using Onion.DataAccess.Repositories.Concrete;
using Onion.Domain;
using Onion.Domain.Finance;
using Microsoft.EntityFrameworkCore;
using Onion.DataAccess;

namespace Onion.BussinesLogic.Services.Concrete
{
    public class CashMovementService : ICashMovementService
    {
        private readonly IUnitOfWork _uow;
        private readonly Onion.BussinesLogic.Services.Abstract.IPaginationService _paginationService;
        private readonly OnionDbContext _db;

        public CashMovementService(IUnitOfWork uow, Onion.BussinesLogic.Services.Abstract.IPaginationService paginationService, OnionDbContext db)
        {
            _uow = uow;
            _paginationService = paginationService;
            _db = db;
        }

        public async Task<IEnumerable<CashMovement>> GetAllAsync()
        {
            return (await _uow.CashMovements.ListAsync())
                .OrderByDescending(x => x.RecordedAt)
                .ThenByDescending(x => x.Id);
        }

        public async Task<Onion.Common.Models.Pagination.PagedList<CashMovement>> GetPagedAsync(int pageNumber, int pageSize)
        {
            var pn = System.Math.Max(1, pageNumber);
            var ps = System.Math.Clamp(pageSize, 1, 100);
            return await _uow.CashMovements.GetPagedAsync(pn, ps);
        }

        public async Task<CashMovement> AddAsync(CashMovement movement)
        {
            if (movement == null) throw new ArgumentNullException(nameof(movement));
            if (string.IsNullOrWhiteSpace(movement.Reason))
                movement.Reason = !string.IsNullOrWhiteSpace(movement.Description) ? movement.Description : "Movimiento de caja";
            if (movement.Amount <= 0m)
                throw new ArgumentException("Cash movement amount must be greater than zero.", nameof(movement));
            movement.Reason = movement.Reason.Trim();
            movement.RecordedAt = DateTime.UtcNow;

            await using var transaction = await _uow.BeginTransactionAsync();
            try
            {
                CashSession? session = null;
                if (movement.CashSessionId.HasValue && movement.CashSessionId.Value > 0)
                {
                    session = await _db.CashSessions
                        .Where(x => x.Id == movement.CashSessionId.Value && x.Status == CashSessionStatus.Open &&
                                    (movement.CompanyId <= 0 || x.CompanyId == movement.CompanyId))
                        .FirstOrDefaultAsync();
                }

                if (session is null && movement.CashRegisterId > 0)
                {
                    session = await _db.CashSessions
                        .Where(x => x.CashRegisterId == movement.CashRegisterId && x.Status == CashSessionStatus.Open &&
                                    (movement.CompanyId <= 0 || x.CompanyId == movement.CompanyId))
                        .OrderByDescending(x => x.OpenedAt)
                        .FirstOrDefaultAsync();
                }

                if (session is null && movement.CompanyId > 0)
                {
                    session = await _db.CashSessions
                        .Where(x => x.CompanyId == movement.CompanyId && x.Status == CashSessionStatus.Open)
                        .OrderByDescending(x => x.OpenedAt)
                        .FirstOrDefaultAsync();
                }

                if (session is null)
                    throw new InvalidOperationException("No hay una sesión de caja abierta para registrar este movimiento.");

                movement.CashSessionId = session.Id;
                movement.CashRegisterId = session.CashRegisterId;
                if (movement.CompanyId <= 0)
                    movement.CompanyId = session.CompanyId;

                if (movement.Type is not (CashMovementType.CashIn or CashMovementType.CashOut))
                    throw new ArgumentException("Manual movements must be cash in or cash out.", nameof(movement.Type));
                session.ApplyMovement(movement.Type, movement.Amount);
                await _uow.CashMovements.AddAsync(movement);
                await _uow.SaveChangesAsync();
                await transaction.CommitAsync();
                return movement;
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }
    }
}
