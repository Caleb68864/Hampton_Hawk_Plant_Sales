using FluentAssertions;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.Core.Models;
using HamptonHawksPlantSales.Infrastructure.Services;
using HamptonHawksPlantSales.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace HamptonHawksPlantSales.Tests.WalkUp;

public class RegisterAdjustVoidClosedTests
{
    private static (WalkUpRegisterService Service, HamptonHawksPlantSales.Infrastructure.Data.AppDbContext Db) Setup()
    {
        var db = MockDbContextFactory.Create();
        var protection = new Mock<HamptonHawksPlantSales.Core.Interfaces.IInventoryProtectionService>();
        protection.Setup(p => p.ValidateWalkupLineAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid?>()))
            .ReturnsAsync((true, 99, (string?)null));
        var admin = new Mock<HamptonHawksPlantSales.Core.Interfaces.IAdminService>();
        admin.Setup(a => a.LogActionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new AdminAction { Id = Guid.NewGuid() });
        var service = new WalkUpRegisterService(db, protection.Object, admin.Object,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AdminPin"] = "1234" }).Build());
        return (service, db);
    }

    private static async Task<(Guid PlantId, Guid OrderId, Guid LineId, Guid InventoryId)> SaleAsync(
        WalkUpRegisterService service, HamptonHawksPlantSales.Infrastructure.Data.AppDbContext db)
    {
        var plant = TestDataBuilder.CreatePlant(barcode: "REG-LOCK", sku: "REG-LOCK");
        var inventory = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 5);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inventory);
        await db.SaveChangesAsync();
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "REG-LOCK", ScanId = Guid.NewGuid().ToString() });
        var line = await db.OrderLines.SingleAsync(l => l.OrderId == draft.Id);
        return (plant.Id, draft.Id, line.Id, inventory.Id);
    }

    private static AdjustLineRequest Adjust(Guid plantId, int quantity) => new() { PlantCatalogId = plantId, NewQty = quantity };

    [Fact]
    public async Task Test_01_adjust_on_complete_order_is_refused_without_changes()
    {
        var (service, db) = Setup();
        var sale = await SaleAsync(service, db);
        var order = await db.Orders.SingleAsync(o => o.Id == sale.OrderId);
        order.Status = OrderStatus.Complete;
        await db.SaveChangesAsync();

        var act = () => service.AdjustLineAsync(sale.OrderId, sale.LineId, Adjust(sale.PlantId, 2));
        await act.Should().ThrowAsync<KeyNotFoundException>().WithMessage("Draft order not found.");
        (await db.OrderLines.SingleAsync(l => l.Id == sale.LineId)).QtyFulfilled.Should().Be(1);
        (await db.Inventories.SingleAsync(i => i.Id == sale.InventoryId)).OnHandQty.Should().Be(4);
    }

    [Fact]
    public async Task Test_02_void_on_complete_order_is_refused_without_inventory_change()
    {
        var (service, db) = Setup();
        var sale = await SaleAsync(service, db);
        var order = await db.Orders.SingleAsync(o => o.Id == sale.OrderId);
        order.Status = OrderStatus.Complete;
        await db.SaveChangesAsync();

        var act = () => service.VoidLineAsync(sale.OrderId, sale.LineId, "test");
        await act.Should().ThrowAsync<KeyNotFoundException>().WithMessage("Draft order not found.");
        (await db.Inventories.SingleAsync(i => i.Id == sale.InventoryId)).OnHandQty.Should().Be(4);
    }

    [Fact]
    public async Task Test_03_adjust_on_cancelled_order_is_refused()
    {
        var (service, db) = Setup();
        var sale = await SaleAsync(service, db);
        var order = await db.Orders.SingleAsync(o => o.Id == sale.OrderId);
        order.Status = OrderStatus.Cancelled;
        await db.SaveChangesAsync();

        var act = () => service.AdjustLineAsync(sale.OrderId, sale.LineId, Adjust(sale.PlantId, 2));
        await act.Should().ThrowAsync<KeyNotFoundException>().WithMessage("Draft order not found.");
    }

    [Fact]
    public async Task Test_04_adjust_and_void_on_draft_still_update_quantity_and_inventory()
    {
        var (service, db) = Setup();
        var sale = await SaleAsync(service, db);
        await service.AdjustLineAsync(sale.OrderId, sale.LineId, Adjust(sale.PlantId, 2));
        (await db.OrderLines.SingleAsync(l => l.Id == sale.LineId)).QtyFulfilled.Should().Be(2);
        (await db.Inventories.SingleAsync(i => i.Id == sale.InventoryId)).OnHandQty.Should().Be(3);

        await service.VoidLineAsync(sale.OrderId, sale.LineId, "test void");
        (await db.Inventories.SingleAsync(i => i.Id == sale.InventoryId)).OnHandQty.Should().Be(5);
    }
}
