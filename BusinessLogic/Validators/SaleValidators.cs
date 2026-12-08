using FluentValidation;
using Onion.BussinesLogic.Dtos;

namespace Onion.BussinesLogic.Validators
{
    public class SaleDetailDtoValidator : AbstractValidator<SaleDetailDto>
    {
        public SaleDetailDtoValidator()
        {
            RuleFor(x => x.ProductId).GreaterThan(0);
            RuleFor(x => x.Quantity).GreaterThan(0);
            RuleFor(x => x.UnitPrice).GreaterThanOrEqualTo(0);
        }
    }

    public class SaleRequestDtoValidator : AbstractValidator<SaleRequestDto>
    {
        public SaleRequestDtoValidator()
        {
            RuleFor(x => x.Details).NotEmpty().WithMessage("Sale must contain at least one item.");
            RuleForEach(x => x.Details).SetValidator(new SaleDetailDtoValidator());
            RuleFor(x => x.Total).GreaterThanOrEqualTo(0);
            RuleFor(x => x.PaidAmount).GreaterThanOrEqualTo(0);
            RuleFor(x => x.DeliveryFee).GreaterThanOrEqualTo(0).WithMessage("El costo de envío no puede ser negativo.");
            When(x => x.IsDelivery, () =>
            {
                RuleFor(x => x.DeliveryAddress)
                    .NotEmpty().WithMessage("La dirección de envío es obligatoria cuando la venta es a domicilio.")
                    .MaximumLength(500).WithMessage("La dirección de envío no puede exceder 500 caracteres.");
            });
        }
    }
}
