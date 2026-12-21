using FluentAssertions;
using FluentValidation;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Interfaces;
using HamptonHawksPlantSales.Core.Models;
using HamptonHawksPlantSales.Infrastructure.Data;
using HamptonHawksPlantSales.Infrastructure.Services;
using HamptonHawksPlantSales.Tests.Helpers;
using Microsoft.Extensions.Configuration;
using Moq;

namespace HamptonHawksPlantSales.Tests.WalkUp;

public class WalkUpLineEditAvailabilityTests
{
    private static async Task<(WalkUpService Svc, Guid PlantId, Guid OrderId, List<Guid> LineIds)> SetupAsync(
        AppDbContext db, int onHand, params int[] lineQtys)
    {
        var plant = TestDataBuilder.CreatePlant();
        var customer = TestDataBuilder.CreateCustomer();
        var order = TestDataBuilder.CreateOrder(customer.Id, isWalkUp: true);
        db.PlantCatalogs.Add(plant);
        db.Customers.Add(customer);
        db.Orders.Add(order);
        db.Inventories.Add(TestDataBuilder.CreateInventory(plant.Id, onHandQty: onHand));
        var ids = new List<Guid>();
        foreach (var q in lineQtys)
        {
            var l = TestDataBuilder.CreateOrderLine(order.Id, plant.Id, qtyOrdered: q);
            db.OrderLines.Add(l);
            ids.Add(l.Id);
        }
        await db.SaveChangesAsync();

        var admin = new Mock<IAdminService>();
        admin.Setup(a => a.IsSaleClosedAsync()).ReturnsAsync(false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AdminPin"] = "1234" }).Build();
        return (new WalkUpService(db, new InventoryProtectionService(db), admin.Object, config), plant.Id, order.Id, ids);
    }

    private static UpdateWalkUpLineRequest Req(Guid plantId, int qty) => new() { PlantCatalogId = plantId, QtyOrdered = qty };

    [Fact]
    public async Task Test_01_raising_a_line_counts_the_orders_other_lines()
    {
        using var db = MockDbContextFactory.Create();
        var (svc, plant, order, lines) = await SetupAsync(db, 5, 3, 2);
        var act = () => svc.UpdateWalkUpLineAsync(order, lines[0], Req(plant, 5));
        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task Test_02_raising_by_the_remaining_availability_works_and_one_more_is_refused()
    {
        using var db = MockDbContextFactory.Create();
        var (svc, plant, order, lines) = await SetupAsync(db, 6, 5);
        var ok = await svc.UpdateWalkUpLineAsync(order, lines[0], Req(plant, 6));
        ok.QtyOrdered.Should().Be(6);
        var act = () => svc.UpdateWalkUpLineAsync(order, lines[0], Req(plant, 7));
        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task Test_03_lowering_a_line_always_succeeds()
    {
        using var db = MockDbContextFactory.Create();
        var (svc, plant, order, lines) = await SetupAsync(db, 1, 5);
        var r = await svc.UpdateWalkUpLineAsync(order, lines[0], Req(plant, 2));
        r.QtyOrdered.Should().Be(2);
    }
}
