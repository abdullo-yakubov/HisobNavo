using HisobNavo.Api.Hosting;
using HisobNavo.Application.Inventory;
using HisobNavo.Application.Purchasing;
using HisobNavo.Application.Sales;
using HisobNavo.Contracts;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Inventory;

namespace HisobNavo.Api.Endpoints;

public sealed record SaleQuery(DateOnly? From, DateOnly? To, Guid? CustomerId, Guid? CreatedBy, Guid? ShiftId, string? Search, int? Page, int? PageSize);

public static class CommerceEndpoints
{
    public static RouteGroupBuilder MapSales(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/sales").WithTags("Sales");
        g.MapGet("/", async ([AsParameters] SaleQuery q, SalesService s, CancellationToken ct) =>
            TypedResults.Ok(await s.ListAsync(new SaleFilter(q.From, q.To, q.CustomerId, q.CreatedBy, q.ShiftId, q.Search, q.Page ?? 1, q.PageSize ?? 50), ct)));
        g.MapGet("/{id:guid}", async (Guid id, SalesService s, CancellationToken ct) => TypedResults.Ok(await s.GetAsync(id, ct)));
        g.MapGet("/{id:guid}/receipt", async (Guid id, SalesService s, CancellationToken ct) => TypedResults.Ok(await s.ReceiptAsync(id, ct)));
        g.MapPost("/", async (CreateSaleRequest r, HttpRequest http, SalesService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.CreateAsync(r, http.IdempotencyKey(), ct), x => $"/api/v1/sales/{x.Id}"));
        g.MapGet("/{id:guid}/returns", async (Guid id, SalesService s, CancellationToken ct) => TypedResults.Ok(await s.ReturnsAsync(id, ct)));
        g.MapPost("/{id:guid}/returns", async (Guid id, CreateReturnRequest r, HttpRequest http, SalesService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.ReturnAsync(id, r, http.IdempotencyKey(), ct), x => $"/api/v1/sales/{x.SaleId}/returns"));

        var sh = api.MapGroup("/shifts").WithTags("Shifts");
        sh.MapGet("/", async (Guid? userId, int? page, int? pageSize, ShiftService s, CancellationToken ct) =>
            TypedResults.Ok(await s.ListAsync(userId, page ?? 1, pageSize ?? 50, ct)));
        sh.MapGet("/current", async (ShiftService s, CancellationToken ct) =>
            await s.CurrentAsync(ct) is { } shift ? Results.Ok(shift) : Results.NoContent());
        sh.MapGet("/{id:guid}", async (Guid id, ShiftService s, CancellationToken ct) => TypedResults.Ok(await s.GetAsync(id, ct)));
        sh.MapPost("/", async (OpenShiftRequest r, ShiftService s, CancellationToken ct) => TypedResults.Ok(await s.OpenAsync(r, ct)));
        sh.MapPost("/{id:guid}/close", async (Guid id, CloseShiftRequest r, ShiftService s, CancellationToken ct) => TypedResults.Ok(await s.CloseAsync(id, r, ct)));
        return api;
    }

    public static RouteGroupBuilder MapInventory(this RouteGroupBuilder api)
    {
        var c = api.MapGroup("/catalog").WithTags("Catalog");
        c.MapGet("/categories", async (CatalogService s, CancellationToken ct) => TypedResults.Ok(await s.CategoriesAsync(ct)));
        c.MapPost("/categories", async (SaveCategoryRequest r, CatalogService s, CancellationToken ct) => TypedResults.Ok(await s.SaveCategoryAsync(null, r, ct)));
        c.MapPut("/categories/{id:guid}", async (Guid id, SaveCategoryRequest r, CatalogService s, CancellationToken ct) => TypedResults.Ok(await s.SaveCategoryAsync(id, r, ct)));
        c.MapGet("/products", async (string? search, Guid? categoryId, bool? active, bool? lowOnly, int? page, int? pageSize, CatalogService s, CancellationToken ct) =>
            TypedResults.Ok(await s.ListAsync(search, categoryId, active, lowOnly ?? false, page ?? 1, pageSize ?? 50, ct)));
        c.MapGet("/products/{id:guid}", async (Guid id, CatalogService s, CancellationToken ct) => TypedResults.Ok(await s.GetAsync(id, ct)));
        c.MapGet("/products/by-barcode/{code}", async (string code, CatalogService s, CancellationToken ct) => TypedResults.Ok(await s.ByBarcodeAsync(code, ct)));
        c.MapPost("/products", async (SaveProductRequest r, CatalogService s, CancellationToken ct) =>
        {
            var p = await s.CreateAsync(r, ct);
            return TypedResults.Created($"/api/v1/catalog/products/{p.Id}", p);
        });
        c.MapPut("/products/{id:guid}", async (Guid id, SaveProductRequest r, CatalogService s, CancellationToken ct) => TypedResults.Ok(await s.UpdateAsync(id, r, ct)));
        c.MapGet("/products/{id:guid}/photo", async (Guid id, HttpContext http, CatalogService s, CancellationToken ct) =>
        {
            var photo = await s.PhotoAsync(id, ct);
            // Tenant data: private cache only; nosniff so the declared (sniffed-on-upload) type is authoritative.
            http.Response.Headers.CacheControl = "private, max-age=300";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return TypedResults.File(photo.Data, photo.ContentType, lastModified: photo.UpdatedAt);
        });
        c.MapPost("/products/{id:guid}/photo", async (Guid id, IFormFile file, CatalogService s, CancellationToken ct) =>
        {
            if (file.Length is 0 or > ProductPhoto.MaxBytes)
            {
                throw new DomainException(ErrorCodes.PhotoInvalid);
            }

            using var buffer = new MemoryStream((int)file.Length);
            await using (var stream = file.OpenReadStream())
            {
                await stream.CopyToAsync(buffer, ct);
            }

            return TypedResults.Ok(await s.SavePhotoAsync(id, buffer.ToArray(), ct));
        }).DisableAntiforgery();
        c.MapDelete("/products/{id:guid}/photo", async (Guid id, CatalogService s, CancellationToken ct) =>
        {
            await s.DeletePhotoAsync(id, ct);
            return TypedResults.NoContent();
        });
        c.MapGet("/products/{id:guid}/price-history", async (Guid id, CatalogService s, CancellationToken ct) => TypedResults.Ok(await s.PriceHistoryAsync(id, ct)));

        var i = api.MapGroup("/inventory").WithTags("Inventory");
        i.MapGet("/stock", async (Guid? warehouseId, string? search, bool? lowOnly, int? page, int? pageSize, InventoryService s, CancellationToken ct) =>
            TypedResults.Ok(await s.StockAsync(warehouseId, search, lowOnly ?? false, page ?? 1, pageSize ?? 50, ct)));
        i.MapGet("/expiring", async (int? days, InventoryService s, CancellationToken ct) => TypedResults.Ok(await s.ExpiringAsync(days ?? 30, ct)));
        i.MapGet("/movements", async (Guid? productId, Guid? warehouseId, int? page, int? pageSize, InventoryService s, CancellationToken ct) =>
            TypedResults.Ok(await s.MovementsAsync(productId, warehouseId, page ?? 1, pageSize ?? 50, ct)));
        i.MapGet("/receipts", async (Guid? supplierId, int? page, int? pageSize, InventoryService s, CancellationToken ct) =>
            TypedResults.Ok(await s.ReceiptsAsync(supplierId, page ?? 1, pageSize ?? 50, ct)));
        i.MapPost("/receipts", async (CreateGoodsReceiptRequest r, HttpRequest http, InventoryService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.ReceiveAsync(r, http.IdempotencyKey(), ct), x => $"/api/v1/inventory/receipts/{x.Id}"));
        i.MapGet("/documents", async (string? kind, int? page, int? pageSize, InventoryService s, CancellationToken ct) =>
            TypedResults.Ok(await s.DocumentsAsync(kind, page ?? 1, pageSize ?? 50, ct)));
        i.MapPost("/documents", async (CreateStockDocumentRequest r, HttpRequest http, InventoryService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.DocumentAsync(r, http.IdempotencyKey(), ct), x => $"/api/v1/inventory/documents/{x.Id}"));
        i.MapGet("/transfers", async (string? status, int? page, int? pageSize, InventoryService s, CancellationToken ct) =>
            TypedResults.Ok(await s.TransfersAsync(status, page ?? 1, pageSize ?? 50, ct)));
        i.MapPost("/transfers", async (CreateTransferRequest r, HttpRequest http, InventoryService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.SendTransferAsync(r, http.IdempotencyKey(), ct), x => $"/api/v1/inventory/transfers/{x.Id}"));
        i.MapPost("/transfers/{id:guid}/receive", async (Guid id, InventoryService s, CancellationToken ct) => TypedResults.Ok(await s.ReceiveTransferAsync(id, ct)));
        return api;
    }

    public static RouteGroupBuilder MapSuppliers(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/suppliers").WithTags("Suppliers");
        g.MapGet("/", async (string? search, bool? archived, int? page, int? pageSize, SupplierService s, CancellationToken ct) =>
            TypedResults.Ok(await s.ListAsync(search, archived ?? false, page ?? 1, pageSize ?? 50, ct)));
        g.MapGet("/{id:guid}", async (Guid id, SupplierService s, CancellationToken ct) => TypedResults.Ok(await s.GetAsync(id, ct)));
        g.MapPost("/", async (SaveSupplierRequest r, SupplierService s, CancellationToken ct) =>
        {
            var x = await s.CreateAsync(r, ct);
            return TypedResults.Created($"/api/v1/suppliers/{x.Id}", x);
        });
        g.MapPut("/{id:guid}", async (Guid id, SaveSupplierRequest r, SupplierService s, CancellationToken ct) => TypedResults.Ok(await s.UpdateAsync(id, r, ct)));
        g.MapPost("/{id:guid}/archive", async (Guid id, SupplierService s, CancellationToken ct) => { await s.ArchiveAsync(id, ct); return TypedResults.NoContent(); });
        g.MapPost("/{id:guid}/payments", async (Guid id, SupplierPaymentRequest r, HttpRequest http, SupplierService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.PayAsync(id, r, http.IdempotencyKey(), ct), x => $"/api/v1/operations/{x.Id}"));
        g.MapGet("/{id:guid}/history", async (Guid id, int? page, int? pageSize, SupplierService s, CancellationToken ct) =>
            TypedResults.Ok(await s.HistoryAsync(id, page ?? 1, pageSize ?? 50, ct)));

        var po = api.MapGroup("/purchase-orders").WithTags("Purchase orders");
        po.MapGet("/", async (Guid? supplierId, string? status, int? page, int? pageSize, SupplierService s, CancellationToken ct) =>
            TypedResults.Ok(await s.OrdersAsync(supplierId, status, page ?? 1, pageSize ?? 50, ct)));
        po.MapGet("/{id:guid}", async (Guid id, SupplierService s, CancellationToken ct) => TypedResults.Ok(await s.OrderAsync(id, ct)));
        po.MapPost("/", async (SavePurchaseOrderRequest r, SupplierService s, CancellationToken ct) =>
        {
            var x = await s.CreateOrderAsync(r, createdByAssistant: false, ct);
            return TypedResults.Created($"/api/v1/purchase-orders/{x.Id}", x);
        });
        po.MapPut("/{id:guid}", async (Guid id, SavePurchaseOrderRequest r, SupplierService s, CancellationToken ct) => TypedResults.Ok(await s.UpdateOrderAsync(id, r, ct)));
        po.MapPost("/{id:guid}/confirm", async (Guid id, SupplierService s, CancellationToken ct) => TypedResults.Ok(await s.ConfirmOrderAsync(id, ct)));
        po.MapPost("/{id:guid}/cancel", async (Guid id, SupplierService s, CancellationToken ct) => TypedResults.Ok(await s.CancelOrderAsync(id, ct)));
        return api;
    }
}
