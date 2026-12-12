using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Onion.BussinesLogic.Dtos;
using Onion.BussinesLogic.Services.Abstract;
using Onion.Common.Exceptions;
using Onion.DataAccess;
using Onion.DataAccess.Models;

namespace Onion.Controllers
{
    [Route("[controller]")]
    [Route("products")]
    [Route("v1/[controller]")]
    [ApiController]
    [Microsoft.AspNetCore.Authorization.Authorize]
    public class ProductController : ControllerBase
    {
        private readonly IProductService _productService;
        private readonly OnionDbContext _db;
        private readonly ILogger<ProductController> _logger;

        public ProductController(IProductService productService, OnionDbContext db, ILogger<ProductController> logger)
            : base()
        {
            _productService = productService;
            _db = db;
            _logger = logger;
        }

        [HttpGet("catalogs/preloaded")]
        public async Task<IActionResult> GetPreloadedCatalogs(CancellationToken cancellationToken)
        {
            var products = await _db.Products
                .AsNoTracking()
                .Where(product => product.Active && !product.IsDeleted)
                .Join(
                    _db.Categories.AsNoTracking(),
                    product => product.CategoryId,
                    category => category.Id,
                    (product, category) => new
                    {
                        CategoryId = category.Id,
                        CategoryName = category.Description,
                        Product = new PreloadedProductDto(
                            product.Description,
                            product.Barcode,
                            product.Reference,
                            category.Description,
                            product.Cost,
                            product.Price,
                            product.Stock,
                            product.MinimumQuantity)
                    })
                .ToListAsync(cancellationToken);

            var catalogs = products
                .GroupBy(item => new { item.CategoryId, item.CategoryName })
                .OrderBy(group => group.Key.CategoryName)
                .Select(group => new PreloadedCatalogDto(
                    group.Key.CategoryName,
                    group.Select(item => item.Product).ToList()))
                .ToList();

            return Ok(Onion.Common.Models.ApiResponse<object>.Ok(catalogs));
        }

        [HttpGet("lookup/{barcode}")]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public async Task<IActionResult> LookupByBarcode(string barcode, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(barcode))
                return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail("Barcode is required."));

            var result = await _productService.LookupByBarcodeAsync(barcode, cancellationToken);
            if (result is null)
                return NotFound(Onion.Common.Models.ApiResponse<object>.Fail("Product was not found."));

            return Ok(Onion.Common.Models.ApiResponse<ProductLookupDto>.Ok(result));
        }

        [HttpGet("services")]
        public async Task<IActionResult> GetServices()
        {
            var services = await _productService.GetByTypeAsync(2);
            return Ok(Onion.Common.Models.ApiResponse<object>.Ok(services));
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> Get(int id)
        {
            _logger.LogInformation("Get Product By Id: {Id}", id);

            var product = await _productService.GetAsync(id);

            if (product is null)
                return NotFound(Onion.Common.Models.ApiResponse<object>.Fail("El producto no existe."));

            return Ok(Onion.Common.Models.ApiResponse<object>.Ok(product));
        }

        [HttpGet("search")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("SearchPolicy")]
        public async Task<IActionResult> Search([FromQuery] string description)
        {
            _logger.LogInformation("Search Products by Description: {Description}", description);

            var products = await _productService.SearchByDescriptionAsync(description);

            return Ok(Onion.Common.Models.ApiResponse<object>.Ok(products));
        }

        [HttpGet]
        [HttpGet("paged")]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("SearchPolicy")]
        public async Task<IActionResult> GetPaged(
            [FromQuery] FilterPayload filterPayload,
            CancellationToken ct = default)
        {
            _logger.LogInformation("Get Paged Products");

            filterPayload ??= new FilterPayload();
            filterPayload.PageNumber = Math.Max(1, filterPayload.PageNumber);
            filterPayload.PageSize = Math.Clamp(filterPayload.PageSize, 1, 100);

            var result = await _productService.GetPagedListAsync(filterPayload, ct);

            return Ok(Onion.Common.Models.ApiResponse<object>.Ok(result));
        }

        [HttpPost]
        public async Task<IActionResult> Post([FromBody] ProductDto productDto)
        {
            _logger.LogInformation("Create Product");
            try
            {
                await _productService.AddAsync(productDto);
                return Created(string.Empty, Onion.Common.Models.ApiResponse<object>.Ok(productDto, "Product created"));
            }
            catch (CustomException ex)
            {
                return MapCustomExceptionToActionResult(ex);
            }
        }

        [HttpPut]
        public async Task<IActionResult> Put([FromBody] ProductDto productDto)
        {
            _logger.LogInformation("Update Product");
            try
            {
                await _productService.UpdateAsync(productDto);
                return Ok(Onion.Common.Models.ApiResponse<object>.Ok(null, "Product updated"));
            }
            catch (CustomException ex)
            {
                return MapCustomExceptionToActionResult(ex);
            }
        }

        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int id)
        {
            _logger.LogInformation("Delete Product");
            try
            {
                await _productService.DeleteAsync(id);
                return Ok(Onion.Common.Models.ApiResponse<object>.Ok(null, "Product deleted"));
            }
            catch (CustomException ex)
            {
                return MapCustomExceptionToActionResult(ex);
            }
        }

        private IActionResult MapCustomExceptionToActionResult(CustomException ex)
        {
            var code = ex.Error?.Code ?? string.Empty;
            var message = ex.Error?.Message ?? ex.Message;
            // Log the mapped error to help debugging from server side
            _logger?.LogWarning("Product operation failed: {Code} - {Message}", code, message);

            switch (code)
            {
                case "DUPLICATE_BARCODE":
                case "DUPLICATE_NAME":
                    return Conflict(Onion.Common.Models.ApiResponse<object>.Fail(message));
                case "NOT_FOUND":
                    return NotFound(Onion.Common.Models.ApiResponse<object>.Fail(message));
                case "PLAN_LIMIT":
                    return StatusCode(403, Onion.Common.Models.ApiResponse<object>.Fail(message));
                case "DB_ERROR":
                    return StatusCode(500, Onion.Common.Models.ApiResponse<object>.Fail(message));
                case "INVALID_NAME":
                case "INVALID_COST":
                case "INVALID_STOCK":
                case "COMPANY_REQUIRED":
                case "FK_NOT_FOUND":
                default:
                    return BadRequest(Onion.Common.Models.ApiResponse<object>.Fail(message));
            }
        }
    }
}