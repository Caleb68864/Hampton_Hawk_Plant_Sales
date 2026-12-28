using FluentAssertions;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.Core.Interfaces;
using HamptonHawksPlantSales.Core.Models;
using HamptonHawksPlantSales.Infrastructure.Data;
using HamptonHawksPlantSales.Infrastructure.Services;
using HamptonHawksPlantSales.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace HamptonHawksPlantSales.Tests.Services;

public class PickupDuplicatePlantLineTests
{
    private static FulfillmentService Svc(AppDbContext db)
    {
        var admin = new Mock<IAdminService>();
        admin.Setup(a => a.IsSaleClosedAsync()).ReturnsAsync(false);
        admin.Setup(a => a.LogActionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new AdminAction { Id = Guid.NewGuid() });
        return new FulfillmentService(db, admin.Object);
    }

    private static async Task<(Guid Order, Guid A, Guid B, Guid Plant)> SeedAsync(AppDbContext db, (int ord, int ful) a, (int ord, int ful) b, int onHand = 10)
    {
        var plant = TestDataBuilder.CreatePlant(sku: "DUP-1", barcode: "BC-DUP");
        var customer = TestDataBuilder.CreateCustomer();
        var order = TestDataBuilder.CreateOrder(customer.Id, OrderStatus.Open);
        db.PlantCatalogs.Add(plant); db.Customers.Add(customer); db.Orders.Add(order);
        db.Inventories.Add(TestDataBuilder.CreateInventory(plant.Id, onHandQty: onHand));
        var la = TestDataBuilder.CreateOrderLine(order.Id, plant.Id, a.ord, a.ful);
        db.OrderLines.Add(la);
        await db.SaveChangesAsync();
        await Task.Delay(20);
        var lb = TestDataBuilder.CreateOrderLine(order.Id, plant.Id, b.ord, b.ful);
        db.OrderLines.Add(lb);
        await db.SaveChangesAsync();
        return (order.Id, la.Id, lb.Id, plant.Id);
    }

    [Fact]
    public async Task Test_01_scan_fills_the_second_line_when_the_first_is_full()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (2, 2), (1, 0));
        var r = await Svc(db).ScanAsync(s.Order, "BC-DUP");
        r.Result.Should().Be(FulfillmentResult.Accepted);
        (await db.OrderLines.FindAsync(s.B))!.QtyFulfilled.Should().Be(1);
        (await db.OrderLines.FindAsync(s.A))!.QtyFulfilled.Should().Be(2);
    }

    [Fact]
    public async Task Test_02_both_full_is_already_fulfilled()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (2, 2), (1, 1));
        var r = await Svc(db).ScanAsync(s.Order, "BC-DUP");
        r.Result.Should().Be(FulfillmentResult.AlreadyFulfilled);
    }

    [Fact]
    public async Task Test_03_successive_scans_fill_older_then_newer()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (1, 0), (1, 0));
        var svc = Svc(db);
        await svc.ScanAsync(s.Order, "BC-DUP");
        (await db.OrderLines.FindAsync(s.A))!.QtyFulfilled.Should().Be(1);
        (await db.OrderLines.FindAsync(s.B))!.QtyFulfilled.Should().Be(0);
        await svc.ScanAsync(s.Order, "BC-DUP");
        (await db.OrderLines.FindAsync(s.B))!.QtyFulfilled.Should().Be(1);
    }

    [Fact]
    public async Task Test_04_undo_reverses_the_line_that_has_fulfilled_units()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (1, 0), (1, 1), onHand: 5);
        db.FulfillmentEvents.Add(new FulfillmentEvent
        {
            OrderId = s.Order, PlantCatalogId = s.Plant, Barcode = "BC-DUP",
            Result = FulfillmentResult.Accepted, Quantity = 1, Message = "seed"
        });
        await db.SaveChangesAsync();

        await Svc(db).UndoLastScanAsync(s.Order, "test", "tester");

        (await db.OrderLines.FindAsync(s.B))!.QtyFulfilled.Should().Be(0);
        (await db.Inventories.SingleAsync()).OnHandQty.Should().Be(6);
    }

    [Fact]
    public async Task Test_05_undo_with_no_fulfilled_line_refuses_and_keeps_the_event()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (1, 0), (1, 0), onHand: 5);
        db.FulfillmentEvents.Add(new FulfillmentEvent
        {
            OrderId = s.Order, PlantCatalogId = s.Plant, Barcode = "BC-DUP",
            Result = FulfillmentResult.Accepted, Quantity = 1, Message = "seed"
        });
        await db.SaveChangesAsync();

        var act = () => Svc(db).UndoLastScanAsync(s.Order, "test", "tester");
        await act.Should().ThrowAsync<KeyNotFoundException>();
        (await db.FulfillmentEvents.CountAsync(e => e.Result == FulfillmentResult.Accepted && e.DeletedAt == null)).Should().Be(1);
        (await db.Inventories.SingleAsync()).OnHandQty.Should().Be(5);
    }

    [Fact]
    public async Task Test_06_undo_reverses_the_line_the_scan_filled_not_the_newest_line()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (1, 0), (1, 0), onHand: 5);
        var svc = Svc(db);
        await svc.ScanAsync(s.Order, "BC-DUP");            // fills A
        await svc.ScanAsync(s.Order, "BC-DUP");            // fills B
        var a = await db.OrderLines.FindAsync(s.A);
        a!.QtyOrdered = 2;                                  // the desk raises A afterwards
        await db.SaveChangesAsync();
        await Task.Delay(20);
        await svc.ScanAsync(s.Order, "BC-DUP");            // fills A again (oldest with room)
        (await db.OrderLines.FindAsync(s.A))!.QtyFulfilled.Should().Be(2);

        await svc.UndoLastScanAsync(s.Order, "test", "tester");

        (await db.OrderLines.FindAsync(s.A))!.QtyFulfilled.Should().Be(1, "the last scan filled A");
        (await db.OrderLines.FindAsync(s.B))!.QtyFulfilled.Should().Be(1, "B was not the line scanned last");
    }

    [Fact]
    public async Task Test_07_undo_of_a_manual_fulfil_reverses_the_line_that_was_fulfilled()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (1, 0), (1, 1), onHand: 5);
        await Svc(db).ManualFulfillAsync(s.Order, new HamptonHawksPlantSales.Core.DTOs.ManualFulfillRequest
        {
            OrderLineId = s.A, Reason = "label missing", OperatorName = "tester"
        });
        (await db.OrderLines.FindAsync(s.A))!.QtyFulfilled.Should().Be(1);

        await Svc(db).UndoLastScanAsync(s.Order, "test", "tester");

        (await db.OrderLines.FindAsync(s.A))!.QtyFulfilled.Should().Be(0);
        (await db.OrderLines.FindAsync(s.B))!.QtyFulfilled.Should().Be(1);
    }

    [Fact]
    public async Task Test_08_accepted_scans_record_the_line_they_filled()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (1, 1), (1, 0), onHand: 5);
        await Svc(db).ScanAsync(s.Order, "BC-DUP");
        (await db.FulfillmentEvents.SingleAsync(e => e.Result == FulfillmentResult.Accepted)).OrderLineId.Should().Be(s.B);
    }

    [Fact]
    public async Task Test_10_a_request_id_already_used_by_a_scan_is_refused_not_a_500()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (1, 0), (1, 0), onHand: 5);
        var svc = Svc(db);
        await svc.ScanAsync(s.Order, "BC-DUP", 1, "shared-id");

        var act = () => svc.UndoLastScanAsync(s.Order, "test", "tester", "shared-id");

        await act.Should().ThrowAsync<FluentValidation.ValidationException>().WithMessage("*request id*");
        (await db.OrderLines.FindAsync(s.A))!.QtyFulfilled.Should().Be(1);
    }

    [Fact]
    public async Task Test_09_a_resent_undo_with_the_same_request_id_reverses_only_once()
    {
        using var db = MockDbContextFactory.Create();
        var s = await SeedAsync(db, (1, 0), (1, 0), onHand: 5);
        var svc = Svc(db);
        await svc.ScanAsync(s.Order, "BC-DUP");   // A
        await svc.ScanAsync(s.Order, "BC-DUP");   // B

        var first = await svc.UndoLastScanAsync(s.Order, "test", "tester", "undo-1");
        var resend = await svc.UndoLastScanAsync(s.Order, "test", "tester", "undo-1");

        first.Result.Should().Be(FulfillmentResult.Accepted);
        resend.Result.Should().Be(FulfillmentResult.Accepted);
        (await db.OrderLines.FindAsync(s.B))!.QtyFulfilled.Should().Be(0);
        (await db.OrderLines.FindAsync(s.A))!.QtyFulfilled.Should().Be(1, "the resend must not reverse the earlier scan too");
        (await db.Inventories.SingleAsync()).OnHandQty.Should().Be(4);

        // A new request id is a new undo.
        await svc.UndoLastScanAsync(s.Order, "test", "tester", "undo-2");
        (await db.OrderLines.FindAsync(s.A))!.QtyFulfilled.Should().Be(0);
    }
}
