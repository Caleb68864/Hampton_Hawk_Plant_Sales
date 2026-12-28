using HamptonHawksPlantSales.Core.Validators;
using System.Text.RegularExpressions;
using FluentValidation;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.Core.Interfaces;
using HamptonHawksPlantSales.Core.Models;
using HamptonHawksPlantSales.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace HamptonHawksPlantSales.Infrastructure.Services;

public class OrderService : IOrderService
{
    private readonly AppDbContext _db;
    private readonly IInventoryProtectionService _protection;
    private readonly IAdminService _adminService;
    private readonly IConfiguration _configuration;

    public OrderService(AppDbContext db, IInventoryProtectionService protection, IAdminService adminService, IConfiguration configuration)
    {
        _db = db;
        _protection = protection;
        _adminService = adminService;
        _configuration = configuration;
    }

    public async Task<PagedResult<OrderResponse>> GetAllAsync(
        string? search, OrderStatus? status, bool? isWalkUp, Guid? sellerId, Guid? customerId,
        bool includeDeleted, PaginationParams paging, bool includeDraft = false)
    {
        var query = includeDeleted
            ? _db.Orders.IgnoreQueryFilters().Include(o => o.Customer).Include(o => o.Seller).AsQueryable()
            : _db.Orders.Include(o => o.Customer).Include(o => o.Seller).AsQueryable();

        if (!includeDeleted)
            query = query.Where(o => o.DeletedAt == null);

        // SS-05: exclude Draft orders by default (walk-up cash-register drafts).
        // An explicit status filter or includeDraft=true overrides this.
        if (!includeDraft && !status.HasValue)
            query = query.Where(o => o.Status != OrderStatus.Draft);

        if (status.HasValue)
            query = query.Where(o => o.Status == status.Value);

        if (isWalkUp.HasValue)
            query = query.Where(o => o.IsWalkUp == isWalkUp.Value);

        if (sellerId.HasValue)
            query = query.Where(o => o.SellerId == sellerId.Value);

        if (customerId.HasValue)
            query = query.Where(o => o.CustomerId == customerId.Value);

        if (!string.IsNullOrWhiteSpace(search))
        {
            // The pickup lookup's one search. It matches everything the customer
            // search matches (display name, last name, phone, pickup code; same
            // case-insensitive substring rule) plus the order's own number and
            // barcode, so one request replaces "customers, then each customer's
            // orders". See docs/ROADMAP.md, "Pickup lookup".
            var term = search.Trim().ToLower();
            query = query.Where(o =>
                o.OrderNumber.ToLower().Contains(term) ||
                (o.Barcode != null && o.Barcode.ToLower().Contains(term)) ||
                (o.Customer != null && o.Customer.DisplayName.ToLower().Contains(term)) ||
                (o.Customer != null && o.Customer.LastName != null && o.Customer.LastName.ToLower().Contains(term)) ||
                (o.Customer != null && o.Customer.Phone != null && o.Customer.Phone.Contains(term)) ||
                (o.Customer != null && o.Customer.PickupCode.ToLower().Contains(term)));
        }

        var totalCount = await query.CountAsync();

        var items = await ApplyListSort(query, paging)
            .Skip((paging.Page - 1) * paging.PageSize)
            .Take(paging.PageSize)
            .Select(o => MapToResponse(o, false))
            .ToListAsync();

        return new PagedResult<OrderResponse>
        {
            Items = items,
            TotalCount = totalCount,
            Page = paging.Page,
            PageSize = paging.PageSize
        };
    }

    /// <summary>
    /// Applies the whitelisted list sort. Unknown or missing keys fall back to newest-first,
    /// and every sort is tie-broken on CreatedAt/Id so paging stays stable.
    /// </summary>
    private static IOrderedQueryable<Order> ApplyListSort(IQueryable<Order> query, PaginationParams paging)
    {
        var desc = paging.SortDescending;
        var key = (paging.SortBy ?? string.Empty).Trim().ToLowerInvariant();

        IOrderedQueryable<Order> ordered = key switch
        {
            "ordernumber" => desc ? query.OrderByDescending(o => o.OrderNumber) : query.OrderBy(o => o.OrderNumber),
            "customerdisplayname" or "customer" => desc
                ? query.OrderByDescending(o => o.Customer != null ? o.Customer.DisplayName : string.Empty)
                : query.OrderBy(o => o.Customer != null ? o.Customer.DisplayName : string.Empty),
            "sellerdisplayname" or "seller" => desc
                ? query.OrderByDescending(o => o.Seller != null ? o.Seller.DisplayName : string.Empty)
                : query.OrderBy(o => o.Seller != null ? o.Seller.DisplayName : string.Empty),
            "status" => desc ? query.OrderByDescending(o => o.Status) : query.OrderBy(o => o.Status),
            "iswalkup" or "type" => desc ? query.OrderByDescending(o => o.IsWalkUp) : query.OrderBy(o => o.IsWalkUp),
            "createdat" or "date" => desc ? query.OrderByDescending(o => o.CreatedAt) : query.OrderBy(o => o.CreatedAt),
            _ => query.OrderByDescending(o => o.CreatedAt),
        };

        return ordered.ThenByDescending(o => o.CreatedAt).ThenBy(o => o.Id);
    }

    public async Task<OrderResponse?> GetByIdAsync(Guid id)
    {
        var order = await _db.Orders
            .Include(o => o.Customer)
            .Include(o => o.Seller)
            .Include(o => o.OrderLines.Where(l => l.DeletedAt == null))
                .ThenInclude(l => l.PlantCatalog)
            .FirstOrDefaultAsync(o => o.Id == id && o.DeletedAt == null);

        return order == null ? null : MapToResponse(order, true);
    }

    public async Task<OrderResponse> CreateAsync(CreateOrderRequest request)
    {
        // Close Sale ends new walk-up sales on this route family too.
        if (request.IsWalkUp && await _adminService.IsSaleClosedAsync())
            throw new ValidationException("Sales are closed. An admin can reopen them from Settings.");

        var orderNumber = string.IsNullOrWhiteSpace(request.OrderNumber)
            ? await GenerateOrderNumber()
            : request.OrderNumber.Trim();

        // OrderNumber carries an unfiltered unique index; a caller-supplied duplicate
        // would otherwise surface as a raw DbUpdateException / HTTP 500.
        if (!string.IsNullOrWhiteSpace(request.OrderNumber)
            && await _db.Orders.IgnoreQueryFilters().AnyAsync(o => o.OrderNumber == orderNumber))
        {
            throw new ValidationException($"Order number '{orderNumber}' already exists.");
        }

        var order = new Order
        {
            CustomerId = request.CustomerId,
            SellerId = request.SellerId,
            OrderNumber = orderNumber,
            Barcode = BuildOrderBarcode(orderNumber),
            IsWalkUp = request.IsWalkUp
        };

        var lines = request.Lines ?? new List<CreateOrderLineRequest>();
        foreach (var line in lines)
        {
            order.OrderLines.Add(new OrderLine
            {
                PlantCatalogId = line.PlantCatalogId,
                QtyOrdered = line.QtyOrdered,
                Notes = line.Notes
            });
        }

        // Walk-up lines are subject to the availability invariant on every route,
        // including create-with-lines. Same lock/validate/retry scope as AddLineAsync
        // so two stations cannot both claim the last unit.
        var needsWalkUpLock = request.IsWalkUp && lines.Count > 0;
        if (!needsWalkUpLock)
        {
            _db.Orders.Add(order);
            await _db.SaveChangesAsync();
            return (await GetByIdAsync(order.Id))!;
        }

        var requestedByPlant = lines
            .GroupBy(l => l.PlantCatalogId)
            .Select(g => new { PlantCatalogId = g.Key, Qty = g.Sum(l => l.QtyOrdered) })
            .OrderBy(x => x.PlantCatalogId) // fixed lock order across callers
            .ToList();

        await WalkUpRowLocks.ExecuteWithRetryAsync(_db, async () =>
        {
            var transaction = await WalkUpRowLocks.BeginAsync(_db);
            try
            {
                foreach (var item in requestedByPlant)
                {
                    await WalkUpRowLocks.AcquireAsync(_db, item.PlantCatalogId, order.Id);
                    var (allowed, _, errorMessage) = await _protection.ValidateWalkupLineAsync(item.PlantCatalogId, item.Qty);
                    if (!allowed)
                        throw new ValidationException(errorMessage!);
                }

                _db.Orders.Add(order);
                await _db.SaveChangesAsync();
                if (transaction != null) await transaction.CommitAsync();
                return true;
            }
            catch
            {
                await WalkUpRowLocks.RollbackQuietlyAsync(transaction);
                throw;
            }
            finally
            {
                if (transaction != null) await transaction.DisposeAsync();
            }
        });

        return (await GetByIdAsync(order.Id))!;
    }

    public async Task<OrderResponse> UpdateAsync(Guid id, UpdateOrderRequest request)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.DeletedAt == null)
            ?? throw new KeyNotFoundException("Order not found.");

        // Draft belongs to the register: it hides an order from every list and
        // report. Nothing else may put an order into it.
        if (request.Status == OrderStatus.Draft && order.Status != OrderStatus.Draft)
            throw new ValidationException("Draft is only for open register sales; choose another status.");

        if (order.IsWalkUp && order.Status == OrderStatus.Draft && request.Status != order.Status)
            throw new ValidationException("Register drafts are closed or cancelled from the register (Close Sale / Cancel Sale), not here.");

        // Clearing IsWalkUp on a draft would hide it from every register-only guard.
        if (order.IsWalkUp && order.Status == OrderStatus.Draft && !request.IsWalkUp)
            throw new ValidationException("A register draft cannot be converted to a regular order; close or cancel it from the register.");

        if (!order.IsWalkUp && request.IsWalkUp && await _adminService.IsSaleClosedAsync())
            throw new ValidationException("Sales are closed. An admin can reopen them from Settings.");

        order.CustomerId = request.CustomerId;
        order.SellerId = request.SellerId;
        order.Status = request.Status;
        order.IsWalkUp = request.IsWalkUp;
        order.HasIssue = request.HasIssue;

        await _db.SaveChangesAsync();

        return (await GetByIdAsync(order.Id))!;
    }

    public async Task<bool> DeleteAsync(Guid id)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.DeletedAt == null);
        if (order == null) return false;

        // An open register sale took its units off the shelf at scan time. Deleting
        // it here restored nothing, so those units vanished; Cancel Sale restores them.
        if (order.IsWalkUp && order.Status == OrderStatus.Draft
            && await _db.OrderLines.AnyAsync(l => l.OrderId == id && l.DeletedAt == null && l.QtyFulfilled > 0))
        {
            throw new ValidationException(
                "This is an open register sale holding stock. Cancel it from the register (Cancel Sale) so its plants go back into inventory.");
        }

        order.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync();
        return true;
    }

    public async Task<OrderLineResponse> AddLineAsync(Guid orderId, CreateOrderLineRequest request, string? adminPin = null, string? adminReason = null)
    {
        LineQuantity.EnsureValid(request.QtyOrdered);
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == orderId && o.DeletedAt == null)
            ?? throw new KeyNotFoundException("Order not found.");

        bool isOverride = false;

        // Only walk-up orders are subject to the availability invariant, so only they
        // need the lock scope; preorder lines keep the cheaper unlocked insert.
        var needsWalkUpLock = order.IsWalkUp;
        if (needsWalkUpLock)
            isOverride = TryAdminOverride(adminPin, adminReason);

        // Serializable conflicts are expected when two stations touch the same plant,
        // so retry rather than surfacing the raw abort to the volunteer.
        var line = await WalkUpRowLocks.ExecuteWithRetryAsync(_db, async () =>
        {
            var transaction = needsWalkUpLock ? await WalkUpRowLocks.BeginAsync(_db) : null;

            try
            {
                if (needsWalkUpLock)
                {
                    await WalkUpRowLocks.AcquireAsync(_db, request.PlantCatalogId, orderId);

                    if (!isOverride)
                    {
                        var (allowed, available, errorMessage) = await _protection.ValidateWalkupLineAsync(request.PlantCatalogId, request.QtyOrdered);
                        if (!allowed)
                            throw new ValidationException(errorMessage!);
                    }
                }

                var newLine = new OrderLine
                {
                    OrderId = orderId,
                    PlantCatalogId = request.PlantCatalogId,
                    QtyOrdered = request.QtyOrdered,
                    Notes = request.Notes
                };

                _db.OrderLines.Add(newLine);

                if (isOverride)
                {
                    var tracked = await _db.Orders.FirstAsync(o => o.Id == orderId);
                    tracked.HasIssue = true;
                }

                await _db.SaveChangesAsync();

                if (transaction != null) await transaction.CommitAsync();

                return newLine;
            }
            catch
            {
                await WalkUpRowLocks.RollbackQuietlyAsync(transaction);
                throw;
            }
            finally
            {
                if (transaction != null) await transaction.DisposeAsync();
            }
        });

        if (isOverride)
        {
            await _adminService.LogActionAsync(
                "WalkUpOverride",
                "OrderLine",
                line.Id,
                adminReason!,
                $"Added walk-up line via orders endpoint exceeding available inventory for plant {request.PlantCatalogId}, qty={request.QtyOrdered}");
        }

        var saved = await _db.OrderLines
            .Include(l => l.PlantCatalog)
            .FirstAsync(l => l.Id == line.Id);

        return MapLineToResponse(saved);
    }

    private bool TryAdminOverride(string? pin, string? reason)
    {
        var expectedPin = Environment.GetEnvironmentVariable("APP_ADMIN_PIN")
            ?? _configuration["AdminPin"]
            ?? string.Empty;
        return AdminPinGuard.TryOverride(pin, reason, expectedPin);
    }

    public async Task<OrderLineResponse> UpdateLineAsync(Guid orderId, Guid lineId, UpdateOrderLineRequest request)
    {
        var order = await _db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId && o.DeletedAt == null)
            ?? throw new KeyNotFoundException("Order not found.");

        if (request.QtyOrdered.HasValue)
            LineQuantity.EnsureValid(request.QtyOrdered.Value);

        // Every line edit runs under the plant and line locks a scan takes. Walk-up
        // lines also validate availability there (otherwise this route bypasses the
        // invariant). Preorder lines used to be edited unlocked: the "not below
        // fulfilled" check read a QtyFulfilled a concurrent scan then raised, and the
        // save hit the fulfilled <= ordered check constraint as a 500.
        return await WalkUpRowLocks.ExecuteWithRetryAsync(_db, async () =>
        {
            var target = await _db.OrderLines
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == lineId && l.OrderId == orderId && l.DeletedAt == null)
                ?? throw new KeyNotFoundException("Order line not found.");

            var newPlantCatalogId = request.PlantCatalogId ?? target.PlantCatalogId;
            var transaction = await WalkUpRowLocks.BeginAsync(_db);

            try
            {
                // Moving a line touches two plants: lock both, in canonical order.
                await WalkUpRowLocks.AcquireAsync(_db, new[] { target.PlantCatalogId, newPlantCatalogId }, orderId);

                var line = await _db.OrderLines
                    .Include(l => l.PlantCatalog)
                    .FirstOrDefaultAsync(l => l.Id == lineId && l.OrderId == orderId && l.DeletedAt == null)
                    ?? throw new KeyNotFoundException("Order line not found.");

                var newQtyOrdered = request.QtyOrdered ?? line.QtyOrdered;
                ValidateLineChange(line, newQtyOrdered, newPlantCatalogId);

                // Only the units being added are new demand. When the plant stays the
                // same the line's existing remainder is already in the commitments sum,
                // so validate the increment; when it moves, the whole quantity is new
                // demand on the new plant.
                var plantChanged = newPlantCatalogId != line.PlantCatalogId;
                var addedDemand = plantChanged ? newQtyOrdered : newQtyOrdered - line.QtyOrdered;
                if (order.IsWalkUp && addedDemand > 0)
                {
                    var (allowed, _, errorMessage) = await _protection.ValidateWalkupLineAsync(newPlantCatalogId, addedDemand);
                    if (!allowed)
                        throw new ValidationException(errorMessage!);
                }

                line.PlantCatalogId = newPlantCatalogId;
                line.QtyOrdered = newQtyOrdered;
                line.Notes = request.Notes;

                await _db.SaveChangesAsync();
                if (transaction != null) await transaction.CommitAsync();

                if (plantChanged)
                    await _db.Entry(line).Reference(l => l.PlantCatalog).LoadAsync();

                return MapLineToResponse(line);
            }
            catch
            {
                await WalkUpRowLocks.RollbackQuietlyAsync(transaction);
                throw;
            }
            finally
            {
                if (transaction != null) await transaction.DisposeAsync();
            }
        });
    }

    private static void ValidateLineChange(OrderLine line, int newQtyOrdered, Guid newPlantCatalogId)
    {
        if (newQtyOrdered < line.QtyFulfilled)
            throw new ValidationException($"Cannot reduce QtyOrdered below QtyFulfilled ({line.QtyFulfilled}).");

        if (line.QtyFulfilled > 0 && newPlantCatalogId != line.PlantCatalogId)
            throw new ValidationException("Cannot change plant on a line that has been partially fulfilled.");
    }

    public async Task<bool> DeleteLineAsync(Guid orderId, Guid lineId)
    {
        // Under the plant and line locks a scan takes: unlocked, the "nothing
        // fulfilled" check could pass just before a scan fulfilled the line, and the
        // delete then hid the line holding that stock (Undo could not find it).
        return await WalkUpRowLocks.ExecuteWithRetryAsync(_db, async () =>
        {
            var target = await _db.OrderLines
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == lineId && l.OrderId == orderId && l.DeletedAt == null);
            if (target == null) return false;

            var transaction = await WalkUpRowLocks.BeginAsync(_db);
            try
            {
                await WalkUpRowLocks.AcquireAsync(_db, target.PlantCatalogId, orderId);

                var line = await _db.OrderLines
                    .FirstOrDefaultAsync(l => l.Id == lineId && l.OrderId == orderId && l.DeletedAt == null);
                if (line == null)
                {
                    await WalkUpRowLocks.RollbackQuietlyAsync(transaction);
                    return false;
                }

                if (line.QtyFulfilled > 0)
                    throw new ValidationException("Cannot delete an order line that has been partially fulfilled.");

                line.DeletedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync();
                if (transaction != null) await transaction.CommitAsync();
                return true;
            }
            catch
            {
                await WalkUpRowLocks.RollbackQuietlyAsync(transaction);
                throw;
            }
            finally
            {
                if (transaction != null) await transaction.DisposeAsync();
            }
        });
    }

    private async Task<string> GenerateOrderNumber()
    {
        // Plain integer sequence. Look at max numeric OrderNumber in use and increment.
        var existing = await _db.Orders
            .IgnoreQueryFilters()
            .Select(o => o.OrderNumber)
            .ToListAsync();
        var maxInt = existing
            .Select(n => int.TryParse(n, out var i) ? i : 0)
            .DefaultIfEmpty(0)
            .Max();
        return (maxInt + 1).ToString();
    }

    public static string BuildOrderBarcode(string orderNumber)
    {
        var digits = Regex.Replace(orderNumber ?? string.Empty, "\\D", string.Empty);
        if (digits.Length == 0)
        {
            // Fallback: hash-based numeric so arbitrary test/imported numbers still produce a stable 10-digit tail.
            var hash = (uint)(orderNumber ?? string.Empty).GetHashCode();
            digits = hash.ToString();
        }
        if (digits.Length > 10) digits = digits[^10..];
        return "OR" + digits.PadLeft(10, '0');
    }

    public async Task<int> RegenerateAllBarcodesAsync()
    {
        var orders = await _db.Orders.IgnoreQueryFilters().ToListAsync();
        var updated = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in orders)
        {
            var candidate = BuildOrderBarcode(o.OrderNumber);
            var finalBarcode = candidate;
            var suffix = 2;
            while (!seen.Add(finalBarcode))
            {
                finalBarcode = candidate + "-" + suffix++;
            }
            if (o.Barcode != finalBarcode)
            {
                o.Barcode = finalBarcode;
                updated++;
            }
        }
        await _db.SaveChangesAsync();
        return updated;
    }

    public async Task<int> DeleteAllOrdersAsync()
    {
        // Hard delete all orders and their dependents. Used only from the admin danger-zone action.
        // Every table with a FK to Orders must be cleared first: FulfillmentEvents, OrderLines,
        // WalkUpRegisterScans and ScanSessionMembers (Restrict FKs -- once any scan session or
        // register sale has run, leaving one out aborts the whole wipe with a 23503).
        using var tx = await _db.Database.BeginTransactionAsync();
        await _db.Database.ExecuteSqlRawAsync("DELETE FROM \"ScanSessionMembers\"");
        await _db.Database.ExecuteSqlRawAsync("DELETE FROM \"FulfillmentEvents\"");
        await _db.Database.ExecuteSqlRawAsync("DELETE FROM \"WalkUpRegisterScans\"");
        await _db.Database.ExecuteSqlRawAsync("DELETE FROM \"OrderLines\"");
        var count = await _db.Database.ExecuteSqlRawAsync("DELETE FROM \"Orders\"");
        await tx.CommitAsync();
        return count;
    }

    private static OrderResponse MapToResponse(Order o, bool includeLines) => new()
    {
        Id = o.Id,
        CustomerId = o.CustomerId,
        SellerId = o.SellerId,
        OrderNumber = o.OrderNumber,
        Barcode = o.Barcode,
        Status = o.Status,
        IsWalkUp = o.IsWalkUp,
        HasIssue = o.HasIssue,
        PaymentMethod = o.PaymentMethod,
        AmountTendered = o.AmountTendered,
        Customer = o.Customer == null ? null : new CustomerResponse
        {
            Id = o.Customer.Id,
            FirstName = o.Customer.FirstName,
            LastName = o.Customer.LastName,
            DisplayName = o.Customer.DisplayName,
            Phone = o.Customer.Phone,
            Email = o.Customer.Email,
            PickupCode = o.Customer.PickupCode,
            PicklistBarcode = o.Customer.PicklistBarcode,
            Notes = o.Customer.Notes,
            CreatedAt = o.Customer.CreatedAt,
            UpdatedAt = o.Customer.UpdatedAt,
            DeletedAt = o.Customer.DeletedAt
        },
        Seller = o.Seller == null ? null : new SellerResponse
        {
            Id = o.Seller.Id,
            FirstName = o.Seller.FirstName,
            LastName = o.Seller.LastName,
            DisplayName = o.Seller.DisplayName,
            Grade = o.Seller.Grade,
            Teacher = o.Seller.Teacher,
            PicklistBarcode = o.Seller.PicklistBarcode,
            CreatedAt = o.Seller.CreatedAt,
            UpdatedAt = o.Seller.UpdatedAt,
            DeletedAt = o.Seller.DeletedAt
        },
        Lines = includeLines
            ? o.OrderLines.Select(MapLineToResponse).ToList()
            : new List<OrderLineResponse>(),
        CreatedAt = o.CreatedAt,
        UpdatedAt = o.UpdatedAt,
        DeletedAt = o.DeletedAt
    };

    private static OrderLineResponse MapLineToResponse(OrderLine l) => new()
    {
        Id = l.Id,
        OrderId = l.OrderId,
        PlantCatalogId = l.PlantCatalogId,
        PlantName = l.PlantCatalog?.Name ?? string.Empty,
        PlantSku = l.PlantCatalog?.Sku ?? string.Empty,
        QtyOrdered = l.QtyOrdered,
        QtyFulfilled = l.QtyFulfilled,
        Notes = l.Notes,
        LastScanIdempotencyKey = l.LastScanIdempotencyKey,
        UnitPrice = l.UnitPrice,
        CreatedAt = l.CreatedAt,
        UpdatedAt = l.UpdatedAt
    };

    public async Task<BulkOperationResult> BulkCompleteAsync(BulkCompleteOrdersRequest request, string? adminReason = null)
    {
        var outcomes = new List<BulkOrderOutcome>();
        var isRelational = _db.Database.IsRelational();
        var transaction = isRelational ? await _db.Database.BeginTransactionAsync() : null;

        try
        {
            // Lock every selected order up front in ascending id (WalkUpRowLocks), not in
            // request order: two bulk requests naming the same orders in different
            // orders would otherwise deadlock.
            await WalkUpRowLocks.LockOrdersAsync(_db, request.OrderIds);

            foreach (var orderId in request.OrderIds)
            {
                Order? order;

                order = await _db.Orders
                    .Include(o => o.OrderLines.Where(l => l.DeletedAt == null))
                    .FirstOrDefaultAsync(o => o.Id == orderId && o.DeletedAt == null);

                if (order == null)
                {
                    outcomes.Add(new BulkOrderOutcome
                    {
                        OrderId = orderId,
                        Outcome = "Skipped",
                        Reason = "Order not found"
                    });
                    continue;
                }

                if (order.IsWalkUp && order.Status == OrderStatus.Draft)
                {
                    outcomes.Add(new BulkOrderOutcome
                    {
                        OrderId = orderId,
                        Outcome = "Skipped",
                        Reason = "Register drafts are closed or cancelled from the register (Close Sale / Cancel Sale), not here."
                    });
                    continue;
                }

                // Check eligibility: all lines must be fully fulfilled
                var allFulfilled = order.OrderLines.All(l => l.QtyFulfilled >= l.QtyOrdered);

                if (!allFulfilled)
                {
                    outcomes.Add(new BulkOrderOutcome
                    {
                        OrderId = orderId,
                        Outcome = "Skipped",
                        Reason = "unfulfilled lines"
                    });
                    continue;
                }

                // Complete the order
                order.Status = OrderStatus.Complete;

                outcomes.Add(new BulkOrderOutcome
                {
                    OrderId = orderId,
                    Outcome = "Completed"
                });

                // Log admin action
                await _adminService.LogActionAsync(
                    "BulkComplete",
                    "Order",
                    orderId,
                    adminReason ?? "Bulk operation",
                    $"Bulk-completed via /api/orders/bulk-complete; selected={request.OrderIds.Count}");
            }

            await _db.SaveChangesAsync();
            if (transaction != null) await transaction.CommitAsync();
        }
        catch
        {
            await WalkUpRowLocks.RollbackQuietlyAsync(transaction);
            throw;
        }

        return new BulkOperationResult { Outcomes = outcomes };
    }

    public async Task<BulkOperationResult> BulkSetStatusAsync(BulkSetOrderStatusRequest request, string? adminReason = null)
    {
        if (request.TargetStatus == OrderStatus.Draft)
            throw new ValidationException("Draft is only for open register sales; choose another status.");

        var outcomes = new List<BulkOrderOutcome>();
        var isRelational = _db.Database.IsRelational();
        var transaction = isRelational ? await _db.Database.BeginTransactionAsync() : null;

        try
        {
            // Lock every selected order up front in ascending id (WalkUpRowLocks), not in
            // request order: two bulk requests naming the same orders in different
            // orders would otherwise deadlock.
            await WalkUpRowLocks.LockOrdersAsync(_db, request.OrderIds);

            foreach (var orderId in request.OrderIds)
            {
                var order = await _db.Orders
                    .FirstOrDefaultAsync(o => o.Id == orderId && o.DeletedAt == null);

                if (order == null)
                {
                    outcomes.Add(new BulkOrderOutcome
                    {
                        OrderId = orderId,
                        Outcome = "Skipped",
                        Reason = "Order not found"
                    });
                    continue;
                }

                if (order.IsWalkUp && order.Status == OrderStatus.Draft && request.TargetStatus != order.Status)
                {
                    outcomes.Add(new BulkOrderOutcome
                    {
                        OrderId = orderId,
                        Outcome = "Skipped",
                        Reason = "Register drafts are closed or cancelled from the register (Close Sale / Cancel Sale), not here."
                    });
                    continue;
                }

                // Set status
                order.Status = request.TargetStatus;

                outcomes.Add(new BulkOrderOutcome
                {
                    OrderId = orderId,
                    Outcome = "StatusChanged"
                });

                // Log admin action
                await _adminService.LogActionAsync(
                    "BulkSetStatus",
                    "Order",
                    orderId,
                    adminReason ?? "Bulk operation",
                    $"Bulk status change to {request.TargetStatus} via /api/orders/bulk-status; selected={request.OrderIds.Count}");
            }

            await _db.SaveChangesAsync();
            if (transaction != null) await transaction.CommitAsync();
        }
        catch
        {
            await WalkUpRowLocks.RollbackQuietlyAsync(transaction);
            throw;
        }

        return new BulkOperationResult { Outcomes = outcomes };
    }
}
