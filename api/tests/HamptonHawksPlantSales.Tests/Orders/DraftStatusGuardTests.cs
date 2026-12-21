using FluentAssertions;
using FluentValidation;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.Core.Interfaces;
using HamptonHawksPlantSales.Core.Models;
using HamptonHawksPlantSales.Infrastructure.Data;
using HamptonHawksPlantSales.Infrastructure.Services;
using HamptonHawksPlantSales.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace HamptonHawksPlantSales.Tests.Orders;

public class DraftStatusGuardTests
{
    private const string RegisterDraftMessage = "Register drafts are closed or cancelled from the register (Close Sale / Cancel Sale), not here.";

    private static OrderService CreateOrderService(AppDbContext db)
    {
        var admin = new Mock<IAdminService>();
        admin.Setup(a => a.LogActionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new AdminAction { Id = Guid.NewGuid() });
        var protection = new Mock<IInventoryProtectionService>();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        return new OrderService(db, protection.Object, admin.Object, configuration);
    }

    private static FulfillmentService CreateFulfillmentService(AppDbContext db)
    {
        var admin = new Mock<IAdminService>();
        admin.Setup(a => a.LogActionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new AdminAction { Id = Guid.NewGuid() });
        return new FulfillmentService(db, admin.Object);
    }

    private static async Task<(Customer Customer, Order Order)> SeedOrderAsync(AppDbContext db, OrderStatus status, bool isWalkUp)
    {
        var customer = TestDataBuilder.CreateCustomer();
        var order = TestDataBuilder.CreateOrder(customer.Id, status);
        order.IsWalkUp = isWalkUp;
        db.Customers.Add(customer);
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return (customer, order);
    }

    [Fact]
    public async Task Test_01_UpdateAsync_DraftToCancelledIsRefusedWithoutChangingInventory()
    {
        using var db = MockDbContextFactory.Create();
        var (customer, order) = await SeedOrderAsync(db, OrderStatus.Draft, isWalkUp: true);
        var plant = TestDataBuilder.CreatePlant();
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(new Inventory { PlantCatalogId = plant.Id, OnHandQty = 7 });
        db.OrderLines.Add(TestDataBuilder.CreateOrderLine(order.Id, plant.Id, qtyOrdered: 1, qtyFulfilled: 1));
        await db.SaveChangesAsync();
        var service = CreateOrderService(db);

        var act = () => service.UpdateAsync(order.Id, new UpdateOrderRequest { CustomerId = customer.Id, Status = OrderStatus.Cancelled, IsWalkUp = true });

        await act.Should().ThrowAsync<ValidationException>().WithMessage(RegisterDraftMessage);
        (await db.Orders.SingleAsync()).Status.Should().Be(OrderStatus.Draft);
        (await db.Inventories.SingleAsync()).OnHandQty.Should().Be(7);
    }

    [Fact]
    public async Task Test_02_UpdateAsync_DraftToCompleteIsRefused()
    {
        using var db = MockDbContextFactory.Create();
        var (customer, order) = await SeedOrderAsync(db, OrderStatus.Draft, isWalkUp: true);
        var service = CreateOrderService(db);

        var act = () => service.UpdateAsync(order.Id, new UpdateOrderRequest { CustomerId = customer.Id, Status = OrderStatus.Complete, IsWalkUp = true });

        await act.Should().ThrowAsync<ValidationException>().WithMessage(RegisterDraftMessage);
        (await db.Orders.SingleAsync()).Status.Should().Be(OrderStatus.Draft);
    }

    [Fact]
    public async Task Test_03_BulkSetStatus_SkipsDraftAndCancelsNormalOrder()
    {
        using var db = MockDbContextFactory.Create();
        var (customer, draft) = await SeedOrderAsync(db, OrderStatus.Draft, isWalkUp: true);
        var normal = TestDataBuilder.CreateOrder(customer.Id, OrderStatus.Open);
        db.Orders.Add(normal);
        await db.SaveChangesAsync();
        var service = CreateOrderService(db);

        var result = await service.BulkSetStatusAsync(new BulkSetOrderStatusRequest
        {
            OrderIds = new List<Guid> { draft.Id, normal.Id }, TargetStatus = OrderStatus.Cancelled
        }, "test");

        (await db.Orders.SingleAsync(o => o.Id == draft.Id)).Status.Should().Be(OrderStatus.Draft);
        (await db.Orders.SingleAsync(o => o.Id == normal.Id)).Status.Should().Be(OrderStatus.Cancelled);
        result.Outcomes.Single(o => o.OrderId == draft.Id).Outcome.Should().Be("Skipped");
        result.Outcomes.Single(o => o.OrderId == draft.Id).Reason.Should().Be(RegisterDraftMessage);
        result.Outcomes.Single(o => o.OrderId == normal.Id).Outcome.Should().Be("StatusChanged");
    }

    [Fact]
    public async Task Test_04_ForceComplete_DraftIsRefused()
    {
        using var db = MockDbContextFactory.Create();
        var (_, order) = await SeedOrderAsync(db, OrderStatus.Draft, isWalkUp: true);
        var service = CreateFulfillmentService(db);

        var act = () => service.ForceCompleteOrderAsync(order.Id, "test", "tester");

        await act.Should().ThrowAsync<ValidationException>().WithMessage(RegisterDraftMessage);
        (await db.Orders.SingleAsync()).Status.Should().Be(OrderStatus.Draft);
    }

    [Fact]
    public async Task Test_05_UpdateAsync_DraftWithUnchangedStatusSucceeds()
    {
        using var db = MockDbContextFactory.Create();
        var (customer, order) = await SeedOrderAsync(db, OrderStatus.Draft, isWalkUp: true);
        var service = CreateOrderService(db);

        await service.UpdateAsync(order.Id, new UpdateOrderRequest { CustomerId = customer.Id, Status = OrderStatus.Draft, IsWalkUp = true, HasIssue = true });

        var updated = await db.Orders.SingleAsync();
        updated.Status.Should().Be(OrderStatus.Draft);
        updated.HasIssue.Should().BeTrue();
    }

    [Fact]
    public async Task Test_06_UpdateAsync_NonWalkUpOpenToCancelledSucceeds()
    {
        using var db = MockDbContextFactory.Create();
        var (customer, order) = await SeedOrderAsync(db, OrderStatus.Open, isWalkUp: false);
        var service = CreateOrderService(db);

        await service.UpdateAsync(order.Id, new UpdateOrderRequest { CustomerId = customer.Id, Status = OrderStatus.Cancelled, IsWalkUp = false });

        (await db.Orders.SingleAsync()).Status.Should().Be(OrderStatus.Cancelled);
    }

    [Fact]
    public async Task Test_ClearingIsWalkUpOnADraftIsRefused()
    {
        using var db = MockDbContextFactory.Create();
        var (customer, order) = await SeedOrderAsync(db, OrderStatus.Draft, isWalkUp: true);
        var service = CreateOrderService(db);

        var act = () => service.UpdateAsync(order.Id, new UpdateOrderRequest { CustomerId = customer.Id, Status = OrderStatus.Draft, IsWalkUp = false });

        await act.Should().ThrowAsync<ValidationException>();
        (await db.Orders.SingleAsync()).IsWalkUp.Should().BeTrue();
    }

    [Fact]
    public async Task Test_BulkComplete_SkipsRegisterDraft()
    {
        using var db = MockDbContextFactory.Create();
        var (_, order) = await SeedOrderAsync(db, OrderStatus.Draft, isWalkUp: true);
        var service = CreateOrderService(db);

        await service.BulkCompleteAsync(new BulkCompleteOrdersRequest { OrderIds = new List<Guid> { order.Id } }, "test");

        (await db.Orders.SingleAsync()).Status.Should().Be(OrderStatus.Draft);
    }
}
