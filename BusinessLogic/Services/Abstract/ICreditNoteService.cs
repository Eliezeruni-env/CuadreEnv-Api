using System.Collections.Generic;
using System.Threading.Tasks;
using Onion.BussinesLogic.Dtos;

namespace Onion.BussinesLogic.Services.Abstract
{
    public interface ICreditNoteService
    {
        Task<IReadOnlyList<CreditNoteDto>> GetAllAsync(int companyId);
        Task<CreditNoteDto?> GetByIdAsync(int companyId, int id);
        Task<CreditNoteDto> CreateAsync(int companyId, CreateCreditNoteRequest request);
    }
}
